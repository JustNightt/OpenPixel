using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    /// <summary>
    /// Zero-dependency GitHub Releases auto-updater for Windows (OpenPixel.exe).
    /// Checks https://api.github.com/repos/JustNightt/OpenPixel/releases/latest
    /// in the background, downloads the latest Windows .zip or .exe asset, and
    /// atomically swaps + relaunches OpenPixel without the user ever downloading a new EXE.
    /// </summary>
    public static class AutoUpdater
    {
        public const string RepoOwner = "JustNightt";
        public const string RepoName = "OpenPixel";
        // Generated from version.txt by OpenPixel.csproj. AssemblyInfo, the tray,
        // the Settings About pane and the Android build all use this same number.
        public const string CurrentVersion = OpenPixel.Core.AppVersion.Value;

        private static readonly string LatestReleaseApi =
            $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

        private static readonly HttpClient Http = CreateHttpClient();
        private static int _checkRunning = 0;
        private static volatile string _stagedTag = "";
        private static volatile string _stagedPath = "";
        private static volatile bool _stagedIsZip = false;
        private static volatile bool _applyScheduled = false;

        public static string AvailableVersion => _stagedTag;
        public static bool HasStagedUpdate => !string.IsNullOrEmpty(_stagedPath) && File.Exists(_stagedPath);

        // The apply script writes this marker only after the new files are copied.
        // The restarted app reads it once and shows "Update installed".
        private static string UpdateMarkerPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "last_update.txt");

        private static string UpdateAttemptPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "last_attempt.txt");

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
                    state.ToastTitle = "Update installed";
                    state.ToastSubtitle = $"OpenPixel {tag} is now running";
                    state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                    state.ToastIsReminder = false;
                    state.ToastActive = true;
                    state.ToastExpireMs = ConfigManager.GetTickMs() + 8000;
                }
            }
            catch { }
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
            try { client.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenPixel/{CurrentVersion}"); } catch { }
            try { client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json"); } catch { }
            return client;
        }

        /// <summary>
        /// Starts background auto-update checks (6s after startup, then every 10 minutes)
        /// so a published release reaches everyone who is currently running the app.
        /// </summary>
        public static void StartBackgroundLoop(GlobalAppState state, Action notifyUiWake, Action requestGracefulExit)
        {
            Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false); } catch { return; }
                while (true)
                {
                    try
                    {
                        await CheckAndDownloadAsync(state, notifyUiWake, requestGracefulExit, autoApply: true)
                            .ConfigureAwait(false);
                    }
                    catch { }

                    try { await Task.Delay(TimeSpan.FromMinutes(10)).ConfigureAwait(false); } catch { break; }
                }
            });
        }

        public static async Task CheckAndDownloadAsync(
            GlobalAppState state, Action notifyUiWake, Action requestGracefulExit, bool autoApply)
        {
            if (Interlocked.CompareExchange(ref _checkRunning, 1, 0) != 0) return;
            try
            {
                using var resp = await Http.GetAsync(LatestReleaseApi).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return;

                string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "").Trim() : "";
                string releaseBody = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "").Trim() : "";
                if (!IsNewerVersion(tag, CurrentVersion)) return;
                if (RecentlyAttemptedSameTag(tag)) return;
                if (!string.IsNullOrWhiteSpace(releaseBody))
                {
                    lock (state.SyncRoot) state.Settings.PendingUpdateNotes = releaseBody;
                    ConfigManager.SaveAtomic(state);
                }

                // Pick the best Windows asset: prefer a .zip bundle (contains OpenPixel.exe + OpenPixel.dll),
                // otherwise fall back to a standalone OpenPixel.exe asset.
                string zipUrl = "", zipName = "";
                string exeUrl = "", exeName = "";
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                        string url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

                        string lower = name.ToLowerInvariant();
                        if (lower.EndsWith(".zip") && !lower.Contains("android") && !lower.Contains("apk"))
                        {
                            if (string.IsNullOrEmpty(zipUrl) || lower.Contains("openpixel") || lower.Contains("notchpixel") || lower.Contains("win"))
                            {
                                zipUrl = url;
                                zipName = name;
                            }
                        }
                        else if (lower.EndsWith(".exe"))
                        {
                            if (string.IsNullOrEmpty(exeUrl) || lower.Contains("openpixel") || lower.Contains("notchpixel"))
                            {
                                exeUrl = url;
                                exeName = name;
                            }
                        }
                    }
                }

                bool isZip = !string.IsNullOrEmpty(zipUrl);
                string downloadUrl = isZip ? zipUrl : exeUrl;
                string fileName = isZip ? zipName : exeName;
                if (string.IsNullOrEmpty(downloadUrl)) return;

                string stageDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OpenPixel", "updates", SanitizePathSegment(tag));
                Directory.CreateDirectory(stageDir);

                string targetPath = Path.Combine(stageDir, fileName);
                string tempPath = targetPath + ".part";

                if (!File.Exists(targetPath) || new FileInfo(targetPath).Length < 32 * 1024)
                {
                    using var dlResp = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    if (!dlResp.IsSuccessStatusCode) return;

                    using (var netStream = await dlResp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await netStream.CopyToAsync(fs).ConfigureAwait(false);
                    }

                    // Basic sanity check: verify ZIP ("PK") or PE ("MZ") header before trusting the file
                    byte[] magic = new byte[2];
                    using (var checkFs = File.OpenRead(tempPath))
                    {
                        if (checkFs.Read(magic, 0, 2) < 2) { TryDelete(tempPath); return; }
                    }
                    bool validHeader = isZip
                        ? (magic[0] == (byte)'P' && magic[1] == (byte)'K')
                        : (magic[0] == (byte)'M' && magic[1] == (byte)'Z');
                    if (!validHeader) { TryDelete(tempPath); return; }

                    if (File.Exists(targetPath)) TryDelete(targetPath);
                    File.Move(tempPath, targetPath);
                }

                _stagedTag = tag;
                _stagedPath = targetPath;
                _stagedIsZip = isZip;

                // Tell the user before the app closes itself to swap the files.
                if (state != null)
                {
                    lock (state.SyncRoot)
                    {
                        state.ToastPopupType = TopPopupType.Notice;
                        state.ToastTitle = "Installing update";
                        state.ToastSubtitle = $"OpenPixel {tag} · restarting automatically";
                        state.ToastAccent = Color.FromArgb(255, 43, 228, 234);
                        state.ToastIsReminder = false;
                        state.ToastActive = true;
                        state.ToastExpireMs = Environment.TickCount64 + 8000;
                    }
                    notifyUiWake?.Invoke();
                }

                if (autoApply && !_applyScheduled)
                {
                    _applyScheduled = true;
                    RecordUpdateAttempt(tag);
                    await Task.Delay(TimeSpan.FromSeconds(3.5)).ConfigureAwait(false);
                    ApplyStagedUpdateAndRestart(requestGracefulExit);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _checkRunning, 0);
            }
        }

        public static void ApplyStagedUpdateAndRestart(Action requestGracefulExit)
        {
            if (!HasStagedUpdate) return;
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
                sb.AppendLine($"Remove-Item -Path '{stageDir.Replace("'", "''")}' -Recurse -Force");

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

        public static bool IsNewerVersion(string remoteTag, string localVersion)
        {
            if (string.IsNullOrWhiteSpace(remoteTag)) return false;
            string rClean = remoteTag.Trim().TrimStart('v', 'V');
            string lClean = (localVersion ?? "0.0.0").Trim().TrimStart('v', 'V');
            int dashR = rClean.IndexOf('-');
            if (dashR > 0) rClean = rClean.Substring(0, dashR);
            int dashL = lClean.IndexOf('-');
            if (dashL > 0) lClean = lClean.Substring(0, dashL);

            if (Version.TryParse(rClean, out var rv) && Version.TryParse(lClean, out var lv))
            {
                return rv > lv;
            }
            return !string.Equals(rClean, lClean, StringComparison.OrdinalIgnoreCase);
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
