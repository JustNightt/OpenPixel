using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    /// <summary>
    /// One published Windows build: its tag, release notes and the installer asset.
    /// </summary>
    public sealed class ReleaseInfo
    {
        public string Tag { get; init; } = "";
        public string Notes { get; init; } = "";
        public DateTimeOffset PublishedAt { get; init; }
        public string DownloadUrl { get; init; } = "";
        public string AssetName { get; init; } = "";
        public bool IsZip { get; init; }
        public long SizeBytes { get; init; }
    }

    /// <summary>
    /// Zero-dependency GitHub Releases updater for Windows (OpenPixel.exe).
    /// Reads the published release list, downloads one Windows asset, and swaps it
    /// in on restart. Nothing is installed unless the user pressed a button or
    /// turned on "Auto-update latest features".
    /// </summary>
    public static class AutoUpdater
    {
        // Set at build time (OpenPixel.csproj UpdateRepository), so a fork build
        // updates from its own releases instead of being replaced by upstream's.
        public const string Repository = OpenPixel.Core.AppVersion.UpdateRepository;
        // Generated from version.txt by OpenPixel.csproj. AssemblyInfo, the tray,
        // the Settings About pane and the Android build all use this same number.
        public const string CurrentVersion = OpenPixel.Core.AppVersion.Value;

        private const string ReleasesApi =
            $"https://api.github.com/repos/{Repository}/releases?per_page=50";

        private static readonly HttpClient Http = CreateHttpClient(TimeSpan.FromSeconds(45));
        private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromMinutes(15));

        private static int _refreshRunning = 0;
        private static int _installRunning = 0;
        private static int _busy = 0;
        private static int _progress = 0;
        private static long _releasesFetchedMs = 0;
        private static int _releasesRevision = 0;
        private static volatile string _status = "";
        private static volatile string _lastError = "";
        private static volatile string _latestTag = "";
        private static volatile bool _wakeRequested = false;
        private static readonly object ReleasesLock = new();
        private static readonly List<ReleaseInfo> _releases = new();

        private static volatile string _stagedTag = "";
        private static volatile string _stagedPath = "";
        private static volatile bool _stagedIsZip = false;

        /// <summary>Called to close OpenPixel so the installer can replace the EXE.</summary>
        public static Action RequestExit { get; set; }

        /// <summary>True while a version is downloading or being prepared.</summary>
        public static bool IsBusy => Volatile.Read(ref _busy) != 0;

        /// <summary>Plain-language task status for the Settings pane.</summary>
        public static string StatusText => _status ?? "";

        /// <summary>Why the last release-list read failed, or empty when it worked.</summary>
        public static string LastError => _lastError ?? "";

        /// <summary>Download progress, 0 to 100.</summary>
        public static int ProgressPercent => Volatile.Read(ref _progress);

        /// <summary>The newest published release tag, or empty when the list is not loaded.</summary>
        public static string LatestTag => _latestTag ?? "";

        /// <summary>True once at least one release check has finished (found releases or not).</summary>
        public static bool ReleasesChecked => Volatile.Read(ref _releasesFetchedMs) != 0;

        /// <summary>Bumps whenever the release list changes, so a window can repaint once.</summary>
        public static int ReleasesRevision => Volatile.Read(ref _releasesRevision);

        /// <summary>Snapshot of the published releases, newest first.</summary>
        public static IReadOnlyList<ReleaseInfo> Releases
        {
            get
            {
                lock (ReleasesLock) return _releases.ToArray();
            }
        }

        // The apply script writes this marker only after the new files are copied.
        // The restarted app reads it once and shows "Update installed".
        private static string UpdateMarkerPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "last_update.txt");

        private static string UpdateAttemptPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "last_attempt.txt");

        private static string UpdatesRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "updates");

        private static bool RecentlyAttemptedSameTag(string tag)
        {
            try
            {
                if (!File.Exists(UpdateAttemptPath)) return false;
                string[] parts = (File.ReadAllText(UpdateAttemptPath) ?? "").Trim().Split('|');
                if (parts.Length >= 2 &&
                    string.Equals(parts[0], tag, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(parts[1], out long atUtcMs))
                {
                    long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (nowUtcMs - atUtcMs < 15 * 60 * 1000) return true;
                }
            }
            catch { }
            return false;
        }

        private static void RecordUpdateAttempt(string tag)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UpdateAttemptPath));
                File.WriteAllText(UpdateAttemptPath, $"{tag}|{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}", Encoding.UTF8);
            }
            catch { }
        }

        public static void ShowInstalledUpdateNotice(GlobalAppState state)
        {
            try
            {
                string marker = UpdateMarkerPath;
                if (!File.Exists(marker)) return;
                string tag = (File.ReadAllText(marker) ?? "").Trim();
                try { File.Delete(marker); } catch { }
                if (state == null || string.IsNullOrWhiteSpace(tag)) return;

                lock (state.SyncRoot)
                {
                    state.ToastPopupType = TopPopupType.Notice;
                    state.ToastTitle = "Version installed";
                    state.ToastSubtitle = $"OpenPixel {tag} is now running";
                    state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                    state.ToastIsReminder = false;
                    state.ToastActive = true;
                    state.ToastExpireMs = ConfigManager.GetTickMs() + 8000;
                }
            }
            catch { }
        }

        private static HttpClient CreateHttpClient(TimeSpan timeout)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            var client = new HttpClient(handler) { Timeout = timeout };
            try { client.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenPixel/{CurrentVersion}"); } catch { }
            try { client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json"); } catch { }
            return client;
        }

        // ------------------------------------------------------------------
        // Version history
        // ------------------------------------------------------------------

        /// <summary>
        /// Remembers the version that ran last time, so "Roll back" can return to it.
        /// Safe to call more than once.
        /// </summary>
        public static void SyncVersionHistory(GlobalAppState state)
        {
            if (state?.Settings == null) return;
            try
            {
                string last = (state.Settings.LastRunVersion ?? "").Trim();
                if (string.Equals(last, CurrentVersion, StringComparison.OrdinalIgnoreCase)) return;

                lock (state.SyncRoot)
                {
                    if (!string.IsNullOrWhiteSpace(last))
                        state.Settings.PreviousVersion = last;
                    state.Settings.LastRunVersion = CurrentVersion;
                }
                ConfigManager.SaveAtomic(state);
            }
            catch { }
        }

        /// <summary>
        /// The version the user ran before this one. When it is unknown (first run
        /// after this feature arrived) it falls back to the newest release older
        /// than the running build.
        /// </summary>
        public static string PreviousVersionFor(GlobalAppState state)
        {
            if (HasRecordedPrevious(state)) return state.Settings.PreviousVersion.Trim();

            foreach (var release in Releases)
            {
                if (CompareVersionTags(release.Tag, CurrentVersion) < 0) return release.Tag;
            }
            return "";
        }

        /// <summary>True when the app knows the version that ran before this one.</summary>
        public static bool HasRecordedPrevious(GlobalAppState state)
        {
            string previous = (state?.Settings?.PreviousVersion ?? "").Trim();
            return !string.IsNullOrWhiteSpace(previous) &&
                   !string.Equals(previous, CurrentVersion, StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------
        // Release list
        // ------------------------------------------------------------------

        /// <summary>
        /// Starts one release-list download when the pane needs it. Cheap to call
        /// from a render loop: it is throttled and ignores repeat calls.
        /// </summary>
        public static void EnsureReleasesLoaded()
        {
            if (Releases.Count > 0) return;
            _ = RefreshReleasesAsync(force: false);
        }

        /// <summary>Fetches the published releases, at most once every five minutes.</summary>
        public static async Task RefreshReleasesAsync(bool force)
        {
            long now = Environment.TickCount64;
            if (!force && _releasesFetchedMs != 0 && now - _releasesFetchedMs < 5 * 60 * 1000) return;
            if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0) return;

            try
            {
                using var resp = await Http.GetAsync(ReleasesApi).ConfigureAwait(false);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // A fork with no releases yet: nothing to install, and not an error.
                    lock (ReleasesLock) _releases.Clear();
                    _latestTag = "";
                    _lastError = "";
                    if (force) SetStatus($"No releases published on {Repository} yet.", 0);
                    Interlocked.Increment(ref _releasesRevision);
                    return;
                }
                if (!resp.IsSuccessStatusCode)
                {
                    _lastError = $"Could not read the version list (HTTP {(int)resp.StatusCode}).";
                    if (force) SetStatus(_lastError, 0);
                    return;
                }

                string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

                var parsed = new List<ReleaseInfo>();
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True) continue;
                    if (item.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True) continue;

                    string tag = item.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "").Trim() : "";
                    if (string.IsNullOrWhiteSpace(tag)) continue;

                    string notes = item.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "").Trim() : "";
                    DateTimeOffset published = DateTimeOffset.MinValue;
                    if (item.TryGetProperty("published_at", out var pubEl) &&
                        DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate))
                        published = parsedDate;

                    string zipUrl = "", zipName = "";
                    string exeUrl = "", exeName = "";
                    long exeSize = 0, zipSize = 0;
                    if (item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string assetName = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                            string assetUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                            long size = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long parsedSize) ? parsedSize : 0;
                            if (string.IsNullOrEmpty(assetName) || string.IsNullOrEmpty(assetUrl)) continue;

                            string lower = assetName.ToLowerInvariant();
                            if (lower.EndsWith(".zip") && !lower.Contains("android") && !lower.Contains("apk"))
                            {
                                if (string.IsNullOrEmpty(zipUrl) || lower.Contains("openpixel") || lower.Contains("win"))
                                {
                                    zipUrl = assetUrl;
                                    zipName = assetName;
                                    zipSize = size;
                                }
                            }
                            else if (lower.EndsWith(".exe"))
                            {
                                // Prefer the canonical "openpixel.exe"; ignore other tools.
                                if (string.IsNullOrEmpty(exeUrl) || lower.Contains("openpixel"))
                                {
                                    exeUrl = assetUrl;
                                    exeName = assetName;
                                    exeSize = size;
                                }
                            }
                        }
                    }

                    bool isZip = !string.IsNullOrEmpty(zipUrl);
                    string downloadUrl = isZip ? zipUrl : exeUrl;
                    string fileName = isZip ? zipName : exeName;
                    if (string.IsNullOrEmpty(downloadUrl) || string.IsNullOrEmpty(fileName)) continue;

                    parsed.Add(new ReleaseInfo
                    {
                        Tag = tag,
                        Notes = notes,
                        PublishedAt = published,
                        DownloadUrl = downloadUrl,
                        AssetName = fileName,
                        IsZip = isZip,
                        SizeBytes = isZip ? zipSize : exeSize
                    });
                }

                parsed.Sort((a, b) => CompareVersionTags(b.Tag, a.Tag));
                lock (ReleasesLock)
                {
                    _releases.Clear();
                    _releases.AddRange(parsed);
                }
                _latestTag = parsed.Count > 0 ? parsed[0].Tag : "";
                _lastError = "";
                Interlocked.Increment(ref _releasesRevision);
            }
            catch
            {
                _lastError = "Could not reach GitHub. Check your connection and try again.";
                if (force) SetStatus(_lastError, 0);
            }
            finally
            {
                // Throttle failed attempts too, so an offline machine does not
                // retry on every paint.
                _releasesFetchedMs = Environment.TickCount64;
                Interlocked.Exchange(ref _refreshRunning, 0);
            }
        }

        // ------------------------------------------------------------------
        // Background checks
        // ------------------------------------------------------------------

        /// <summary>
        /// Starts the periodic release check. It only installs by itself when
        /// "Auto-update latest features" is on; otherwise it just refreshes the
        /// version list the Settings pane shows.
        /// </summary>
        public static void StartBackgroundLoop(GlobalAppState state, Action notifyUiWake, Action requestGracefulExit)
        {
            RequestExit = requestGracefulExit;
            SyncVersionHistory(state);

            Task.Run(async () =>
            { try { IslandMainForm.JobThreads[Environment.CurrentManagedThreadId] = "updater"; } catch { }
                try { await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false); } catch { return; }
                while (true)
                {
                    try
                    {
                        await RefreshReleasesAsync(force: false).ConfigureAwait(false);
                        string latest = LatestTag;
                        bool autoApply = state != null && state.Settings != null && state.Settings.AutoUpdateEnabled;
                        if (autoApply && !string.IsNullOrEmpty(latest) &&
                            IsNewerVersion(latest, CurrentVersion) && !RecentlyAttemptedSameTag(latest))
                        {
                            RecordUpdateAttempt(latest);
                            await InstallVersionAsync(latest, state).ConfigureAwait(false);
                        }
                    }
                    catch { }

                    if (!await DelayOrWake(TimeSpan.FromMinutes(30)).ConfigureAwait(false)) return;
                }
            });
        }

        /// <summary>Wakes the background loop so a check runs soon.</summary>
        public static void RequestImmediateCheck() => _wakeRequested = true;

        private static async Task<bool> DelayOrWake(TimeSpan total)
        {
            DateTime end = DateTime.UtcNow + total;
            while (DateTime.UtcNow < end)
            {
                if (_wakeRequested)
                {
                    _wakeRequested = false;
                    return true;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false); }
                catch { return false; }
            }
            return true;
        }

        // ------------------------------------------------------------------
        // Manual install and rollback
        // ------------------------------------------------------------------

        /// <summary>
        /// Downloads one published version and restarts into it. An empty tag
        /// means the newest release. This is the only path a user can start.
        /// </summary>
        public static async Task InstallVersionAsync(string tag, GlobalAppState state)
        {
            if (Interlocked.CompareExchange(ref _installRunning, 1, 0) != 0) return;
            try
            {
                Volatile.Write(ref _busy, 1);
                SetStatus(string.IsNullOrWhiteSpace(tag) ? "Reading the version list\u2026" : $"Preparing {tag}\u2026", 0);

                bool wantLatest = string.IsNullOrWhiteSpace(tag);
                await RefreshReleasesAsync(force: wantLatest || Releases.Count == 0).ConfigureAwait(false);
                // A parallel refresh may still be finishing on first use.
                for (int i = 0; i < 24 && Releases.Count == 0; ++i)
                    await Task.Delay(250).ConfigureAwait(false);

                ReleaseInfo release = FindRelease(wantLatest ? "" : tag);
                if (release == null)
                {
                    SetStatus("Could not find that version. Check your connection and try again.", 0);
                    return;
                }

                if (string.Equals(release.Tag, CurrentVersion, StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus($"You already run {release.Tag}, the version installed now.", 0);
                    return;
                }

                // A downgrade is a deliberate act: stop the automatic path so it
                // cannot overwrite the choice on the next check. An upgrade keeps
                // the user's auto-update choice as it is.
                bool isDowngrade = CompareVersionTags(release.Tag, CurrentVersion) < 0;
                if (state?.Settings != null)
                {
                    lock (state.SyncRoot)
                    {
                        if (isDowngrade) state.Settings.AutoUpdateEnabled = false;
                        state.Settings.PendingUpdateNotes = release.Notes;
                    }
                    ConfigManager.SaveAtomic(state);
                }

                string path = await DownloadReleaseAsync(release).ConfigureAwait(false);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    SetStatus("The download did not finish. Try again.", 0);
                    return;
                }

                // A downgrade must stay put. Older builds (before the opt-in
                // setting existed) auto-update themselves every ten minutes.
                // Pin their staging folder so those builds cannot pull the user
                // forward again. Our own download path removes the pin on demand.
                if (isDowngrade) PinDowngrade(release.Tag);

                _stagedTag = release.Tag;
                _stagedPath = path;
                _stagedIsZip = release.IsZip;

                SetStatus($"Installing {release.Tag} \u00b7 OpenPixel restarts now", 100);
                await Task.Delay(TimeSpan.FromMilliseconds(1200)).ConfigureAwait(false);
                ApplyStagedUpdateAndRestart(RequestExit);
            }
            catch (Exception ex)
            {
                SetStatus("Could not install that version: " + ex.Message, 0);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
                Interlocked.Exchange(ref _installRunning, 0);
            }
        }

        private static ReleaseInfo FindRelease(string tag)
        {
            var list = Releases;
            if (list.Count == 0) return null;
            if (string.IsNullOrWhiteSpace(tag)) return list[0];
            foreach (var release in list)
            {
                if (string.Equals(release.Tag, tag.Trim(), StringComparison.OrdinalIgnoreCase)) return release;
            }
            return null;
        }

        private static async Task<string> DownloadReleaseAsync(ReleaseInfo release)
        {
            Directory.CreateDirectory(UpdatesRoot);
            string stageDir = Path.Combine(UpdatesRoot, SanitizePathSegment(release.Tag));
            // Remove a downgrade pin left by an older build before staging here.
            if (File.Exists(stageDir))
            {
                try { File.Delete(stageDir); } catch { }
            }
            Directory.CreateDirectory(stageDir);

            string targetPath = Path.Combine(stageDir, release.AssetName);
            string tempPath = targetPath + ".part";

            if (File.Exists(targetPath) && new FileInfo(targetPath).Length >= 32 * 1024)
            {
                SetStatus($"{release.Tag} is already downloaded", 100);
                return targetPath;
            }

            SetStatus($"Downloading {release.Tag} \u00b7 0%", 0);
            using var dl = await DownloadHttp.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);
            if (!dl.IsSuccessStatusCode)
            {
                SetStatus($"The download server returned HTTP {(int)dl.StatusCode}.", 0);
                return "";
            }

            long total = dl.Content.Headers.ContentLength ?? release.SizeBytes;
            long copied = 0;
            using (var net = await dl.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await net.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                    copied += read;
                    if (total > 0)
                    {
                        int percent = (int)Math.Clamp(copied * 100L / Math.Max(1L, total), 0L, 100L);
                        if (percent != ProgressPercent)
                            SetStatus($"Downloading {release.Tag} \u00b7 {percent}%", percent);
                    }
                }
            }

            byte[] magic = new byte[2];
            using (var checkFs = File.OpenRead(tempPath))
            {
                if (checkFs.Read(magic, 0, 2) < 2)
                {
                    TryDelete(tempPath);
                    SetStatus("The downloaded file was empty.", 0);
                    return "";
                }
            }
            bool validHeader = release.IsZip
                ? (magic[0] == (byte)'P' && magic[1] == (byte)'K')
                : (magic[0] == (byte)'M' && magic[1] == (byte)'Z');
            if (!validHeader)
            {
                TryDelete(tempPath);
                SetStatus("The downloaded file was not a Windows build.", 0);
                return "";
            }

            if (File.Exists(targetPath)) TryDelete(targetPath);
            File.Move(tempPath, targetPath);
            SetStatus($"Downloaded {release.Tag}", 100);
            CleanOldStagingFolders(stageDir);
            return targetPath;
        }

        /// <summary>
        /// Keeps the last few installers so a rollback does not download again.
        /// </summary>
        private static void CleanOldStagingFolders(string keepDir)
        {
            try
            {
                if (!Directory.Exists(UpdatesRoot)) return;
                var dirs = new List<DirectoryInfo>(new DirectoryInfo(UpdatesRoot).GetDirectories());
                dirs.Sort((a, b) => b.CreationTimeUtc.CompareTo(a.CreationTimeUtc));
                for (int i = 4; i < dirs.Count; ++i)
                {
                    if (string.Equals(dirs[i].FullName, keepDir, StringComparison.OrdinalIgnoreCase)) continue;
                    try { dirs[i].Delete(recursive: true); } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Blocks old builds from auto-updating past the version the user chose.
        /// An old build creates "updates/TAG" as a folder before it downloads;
        /// a file with that name makes that creation fail, so it never stages or
        /// installs. Only versions newer than the chosen one are pinned.
        /// </summary>
        private static void PinDowngrade(string targetTag)
        {
            try
            {
                Directory.CreateDirectory(UpdatesRoot);
                foreach (var release in Releases)
                {
                    if (CompareVersionTags(release.Tag, targetTag) <= 0) continue;
                    string blocker = Path.Combine(UpdatesRoot, SanitizePathSegment(release.Tag));
                    try
                    {
                        if (Directory.Exists(blocker)) Directory.Delete(blocker, recursive: true);
                        if (!File.Exists(blocker))
                            File.WriteAllText(blocker, $"OpenPixel is pinned to {targetTag}; this version is not installed automatically.", Encoding.UTF8);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void SetStatus(string text, int progress)
        {
            _status = text ?? "";
            Volatile.Write(ref _progress, Math.Clamp(progress, 0, 100));
        }

        // ------------------------------------------------------------------
        // Apply
        // ------------------------------------------------------------------

        public static void ApplyStagedUpdateAndRestart(Action requestGracefulExit)
        {
            if (string.IsNullOrEmpty(_stagedPath) || !File.Exists(_stagedPath)) return;
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;

                string appDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
                string stageDir = Path.GetDirectoryName(_stagedPath) ?? Path.GetTempPath();
                string scriptPath = Path.Combine(stageDir, "apply_update.ps1");
                int pid = Environment.ProcessId;

                var sb = new StringBuilder();
                sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
                sb.AppendLine($"$targetPid = {pid}");
                string escStage = _stagedPath.Replace("'", "''");
                string escAppDir = appDir.Replace("'", "''");
                string escExe = exePath.Replace("'", "''");
                string escTag = (_stagedTag ?? "").Replace("'", "''");
                string escMarker = UpdateMarkerPath.Replace("'", "''");
                string targetExe = Path.Combine(appDir, "OpenPixel.exe").Replace("'", "''");

                sb.AppendLine("for ($i = 0; $i -lt 40; $i++) {");
                sb.AppendLine("  if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }");
                sb.AppendLine("  Start-Sleep -Milliseconds 250");
                sb.AppendLine("}");
                // Kill main process AND any sibling OpenPixel process (e.g. --watchdog) running from the same folder
                sb.AppendLine("Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue");
                sb.AppendLine($"Get-Process -Name 'OpenPixel*' -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -and $_.Path.StartsWith('{escAppDir}', [StringComparison]::OrdinalIgnoreCase) }} | Stop-Process -Force -ErrorAction SilentlyContinue");
                sb.AppendLine("Start-Sleep -Milliseconds 450");

                // Only write the "installed" marker after every file copied cleanly.
                // Always relaunch OpenPixel.exe (never a stale versioned filename like OpenPixel-v0.5.139.exe).
                sb.AppendLine("$ok = $false");
                sb.AppendLine("try {");
                sb.AppendLine("  $ErrorActionPreference = 'Stop'");
                if (_stagedIsZip)
                {
                    string extractDir = Path.Combine(stageDir, "extracted").Replace("'", "''");
                    sb.AppendLine($"  if (Test-Path '{extractDir}') {{ Remove-Item '{extractDir}' -Recurse -Force }}");
                    sb.AppendLine($"  Expand-Archive -Path '{escStage}' -DestinationPath '{extractDir}' -Force");
                    sb.AppendLine($"  $srcRoot = '{extractDir}'");
                    sb.AppendLine("  $entries = @(Get-ChildItem -Path $srcRoot)");
                    sb.AppendLine("  if ($entries.Count -eq 1 -and $entries[0].PSIsContainer) { $srcRoot = $entries[0].FullName }");
                    sb.AppendLine($"  if (-not (Test-Path (Join-Path $srcRoot 'OpenPixel.dll'))) {{ Remove-Item (Join-Path '{escAppDir}' 'OpenPixel.dll') -Force -ErrorAction SilentlyContinue }}");
                    sb.AppendLine("  for ($try = 0; $try -lt 5; $try++) {");
                    sb.AppendLine("    try {");
                    sb.AppendLine($"      Copy-Item -Path (Join-Path $srcRoot '*') -Destination '{escAppDir}' -Recurse -Force");
                    sb.AppendLine("      $ok = $true; break");
                    sb.AppendLine("    } catch { Start-Sleep -Milliseconds 400 }");
                    sb.AppendLine("  }");
                    sb.AppendLine($"  $ok = $ok -and (Test-Path '{targetExe}')");
                }
                else
                {
                    sb.AppendLine("  for ($try = 0; $try -lt 5; $try++) {");
                    sb.AppendLine("    try {");
                    sb.AppendLine($"      Copy-Item -Path '{escStage}' -Destination '{targetExe}' -Force");
                    sb.AppendLine("      $ok = $true; break");
                    sb.AppendLine("    } catch { Start-Sleep -Milliseconds 400 }");
                    sb.AppendLine("  }");
                    sb.AppendLine("  if ($ok) {");
                    sb.AppendLine($"    foreach ($f in @('OpenPixel.dll','OpenPixel.deps.json','OpenPixel.runtimeconfig.json','libSkiaSharp.dll','WebView2Loader.dll','openpixel_native.dll')) {{ Remove-Item (Join-Path '{escAppDir}' $f) -Force -ErrorAction SilentlyContinue }}");
                    sb.AppendLine("  }");
                    sb.AppendLine($"  $ok = $ok -and (Test-Path '{targetExe}')");
                }
                sb.AppendLine("} catch { $ok = $false }");
                sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
                sb.AppendLine("if ($ok) {");
                sb.AppendLine($"  New-Item -ItemType Directory -Force -Path (Split-Path '{escMarker}') | Out-Null");
                sb.AppendLine($"  Set-Content -Path '{escMarker}' -Value '{escTag}' -Encoding UTF8");
                sb.AppendLine($"  Start-Process -FilePath '{targetExe}' -WorkingDirectory '{escAppDir}'");
                sb.AppendLine("} else {");
                sb.AppendLine($"  Start-Process -FilePath '{escExe}' -WorkingDirectory '{escAppDir}'");
                sb.AppendLine("}");
                // Keep the downloaded installer so a rollback to this version is instant.
                sb.AppendLine($"if (Test-Path '{Path.Combine(stageDir, "extracted").Replace("'", "''")}') {{ Remove-Item '{Path.Combine(stageDir, "extracted").Replace("'", "''")}' -Recurse -Force -ErrorAction SilentlyContinue }}");

                File.WriteAllText(scriptPath, sb.ToString(), Encoding.UTF8);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                requestGracefulExit?.Invoke();
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // Version helpers
        // ------------------------------------------------------------------

        public static bool IsNewerVersion(string remoteTag, string localVersion)
            => CompareVersionTags(remoteTag, localVersion) > 0;

        private static int CompareVersionTags(string a, string b)
        {
            string cleanA = (a ?? "").Trim().TrimStart('v', 'V');
            string cleanB = (b ?? "").Trim().TrimStart('v', 'V');
            int dashA = cleanA.IndexOf('-');
            if (dashA > 0) cleanA = cleanA.Substring(0, dashA);
            int dashB = cleanB.IndexOf('-');
            if (dashB > 0) cleanB = cleanB.Substring(0, dashB);

            if (Version.TryParse(cleanA, out var va) && Version.TryParse(cleanB, out var vb))
                return va.CompareTo(vb);
            return string.Compare(cleanA, cleanB, StringComparison.OrdinalIgnoreCase);
        }

        private static string SanitizePathSegment(string s)
        {
            if (string.IsNullOrEmpty(s)) return "latest";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
