using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // Reads local Claude Code and Codex CLI session logs. No account token is
    // scraped; this is the same token accounting the CLIs already write to disk.
    public static class AiUsageService
    {
        private static readonly object ScanGate = new();
        private static bool _scanning;
        private static bool _cacheLoaded;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        private static string GetCachePath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "ai_usage_cache.json");

        private sealed class CachedUsageDto
        {
            public long TodayInput { get; set; }
            public long TodayOutput { get; set; }
            public long WeekInput { get; set; }
            public long WeekOutput { get; set; }
            public long AllTimeInput { get; set; }
            public long AllTimeOutput { get; set; }
            public double TodayCostUsd { get; set; }
            public double WeekCostUsd { get; set; }
            public double AllTimeCostUsd { get; set; }
            public string OpenRouterBalance { get; set; } = "";
            public string FreebuffBalance { get; set; } = "";
            public List<string> DetectedTools { get; set; } = new();
            public List<AiUsageModelRow> Models { get; set; } = new();
        }

        private static void TryLoadDiskCacheOnce(GlobalAppState state)
        {
            if (_cacheLoaded || state == null) return;
            _cacheLoaded = true;
            try
            {
                string path = GetCachePath();
                if (!File.Exists(path)) return;
                string json = File.ReadAllText(path);
                var dto = JsonSerializer.Deserialize<CachedUsageDto>(json);
                if (dto == null) return;
                lock (state.SyncRoot)
                {
                    if (state.AiUsage.Scanned) return;
                    state.AiUsage.TodayInput = dto.TodayInput;
                    state.AiUsage.TodayOutput = dto.TodayOutput;
                    state.AiUsage.WeekInput = dto.WeekInput;
                    state.AiUsage.WeekOutput = dto.WeekOutput;
                    state.AiUsage.AllTimeInput = dto.AllTimeInput;
                    state.AiUsage.AllTimeOutput = dto.AllTimeOutput;
                    state.AiUsage.TodayCostUsd = dto.TodayCostUsd;
                    state.AiUsage.WeekCostUsd = dto.WeekCostUsd;
                    state.AiUsage.AllTimeCostUsd = dto.AllTimeCostUsd;
                    state.AiUsage.OpenRouterBalance = dto.OpenRouterBalance ?? "";
                    state.AiUsage.FreebuffBalance = dto.FreebuffBalance ?? "";
                    state.AiUsage.DetectedTools.Clear();
                    if (dto.DetectedTools != null) state.AiUsage.DetectedTools.AddRange(dto.DetectedTools);
                    state.AiUsage.Models.Clear();
                    if (dto.Models != null) state.AiUsage.Models.AddRange(dto.Models);
                    state.AiUsage.Scanned = true;
                    state.AiUsage.ScannedAtMs = 0; // Hydrated instantly; trigger silent background refresh!
                }
            }
            catch { }
        }

        private static void SaveDiskCache(AiUsageSnapshot snap)
        {
            try
            {
                string path = GetCachePath();
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var dto = new CachedUsageDto
                {
                    TodayInput = snap.TodayInput,
                    TodayOutput = snap.TodayOutput,
                    WeekInput = snap.WeekInput,
                    WeekOutput = snap.WeekOutput,
                    AllTimeInput = snap.AllTimeInput,
                    AllTimeOutput = snap.AllTimeOutput,
                    TodayCostUsd = snap.TodayCostUsd,
                    WeekCostUsd = snap.WeekCostUsd,
                    AllTimeCostUsd = snap.AllTimeCostUsd,
                    OpenRouterBalance = snap.OpenRouterBalance ?? "",
                    FreebuffBalance = snap.FreebuffBalance ?? "",
                    DetectedTools = new List<string>(snap.DetectedTools),
                    Models = new List<AiUsageModelRow>(snap.Models)
                };
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(dto));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }

        public static void EnsureFresh(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            TryLoadDiskCacheOnce(state);
            long now = ConfigManager.GetTickMs();
            if (!force && state.AiUsage.Scanned && state.AiUsage.ScannedAtMs > 0 && now - state.AiUsage.ScannedAtMs < 120_000) return;
            if (_scanning) return;
            _scanning = true;
            // Only show "Loading..." if we have zero cached data yet; otherwise refresh silently in background!
            bool hadCachedData = state.AiUsage.Scanned && (state.AiUsage.Models.Count > 0 || state.AiUsage.AllTimeInput > 0);
            if (!hadCachedData)
            {
                state.AiUsage.Loading = true;
                WindowsSystemHooks.RequestUiWake();
            }

            _ = Task.Run(async () =>
            {
                var snapshot = new AiUsageSnapshot();
                try
                {
                    await ScanAsync(state, snapshot).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    snapshot.Error = ex.Message;
                }
                finally
                {
                    snapshot.Loading = false;
                    snapshot.Scanned = true;
                    snapshot.ScannedAtMs = ConfigManager.GetTickMs();
                    lock (state.SyncRoot)
                    {
                        state.AiUsage.Loading = false;
                        state.AiUsage.Scanned = true;
                        state.AiUsage.ScannedAtMs = snapshot.ScannedAtMs;
                        state.AiUsage.TodayInput = snapshot.TodayInput;
                        state.AiUsage.TodayOutput = snapshot.TodayOutput;
                        state.AiUsage.WeekInput = snapshot.WeekInput;
                        state.AiUsage.WeekOutput = snapshot.WeekOutput;
                        state.AiUsage.AllTimeInput = snapshot.AllTimeInput;
                        state.AiUsage.AllTimeOutput = snapshot.AllTimeOutput;
                        state.AiUsage.TodayCostUsd = snapshot.TodayCostUsd;
                        state.AiUsage.WeekCostUsd = snapshot.WeekCostUsd;
                        state.AiUsage.AllTimeCostUsd = snapshot.AllTimeCostUsd;
                        state.AiUsage.Error = snapshot.Error;
                        state.AiUsage.OpenRouterBalance = snapshot.OpenRouterBalance;
                        state.AiUsage.FreebuffBalance = snapshot.FreebuffBalance;
                        state.AiUsage.DetectedTools.Clear();
                        state.AiUsage.DetectedTools.AddRange(snapshot.DetectedTools);
                        state.AiUsage.Models.Clear();
                        state.AiUsage.Models.AddRange(snapshot.Models);
                    }
                    SaveDiskCache(snapshot);
                    _scanning = false;
                    WindowsSystemHooks.RequestUiWake();
                }
            });
        }

        private static async Task ScanAsync(GlobalAppState state, AiUsageSnapshot snapshot)
        {
            DateTimeOffset now = DateTimeOffset.Now;
            // Scan full local log history so All-Time totals include every recorded session
            DateTimeOffset cutoff = DateTimeOffset.MinValue;
            var models = new Dictionary<string, (long In, long Out, double Cost)>(StringComparer.OrdinalIgnoreCase);

            var installed = AiChatService.DetectInstalledApps(force: true);
            foreach (var app in installed)
                snapshot.DetectedTools.Add(app.Name);

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            // 1. Claude (projects & sessions)
            await ScanFolderAsync(Path.Combine(userProfile, ".claude"),
                cutoff, now, isCodex: false, snapshot, models).ConfigureAwait(false);
            // 2. Codex / ChatGPT
            await ScanFolderAsync(Path.Combine(userProfile, ".codex", "sessions"),
                cutoff, now, isCodex: true, snapshot, models).ConfigureAwait(false);
            // 1b/2b. Claude Code and Codex running inside WSL. Only distros that are already
            // running are read: opening a stopped distro's path would boot it.
            var wslDistros = WslPaths.RunningDistros();
            foreach (string dir in WslPaths.HomeFolders(wslDistros, ".claude"))
                await ScanFolderAsync(dir, cutoff, now, isCodex: false, snapshot, models).ConfigureAwait(false);
            foreach (string dir in WslPaths.HomeFolders(wslDistros, ".codex"))
                await ScanFolderAsync(Path.Combine(dir, "sessions"), cutoff, now, isCodex: true, snapshot, models).ConfigureAwait(false);
            PruneFileCache();
            // 3. Antigravity / Gemini (transcript.jsonl with top-level input_tokens/output_tokens/cache_read_tokens)
            await ScanAntigravityAndGeminiAsync(Path.Combine(userProfile, ".gemini"), cutoff, now, snapshot, models).ConfigureAwait(false);
            // 4. Freebuff (local logs & Codebuff/Freebuff credits API if authenticated)
            int modelsBeforeFreebuff = models.Count;
            long inputBeforeFreebuff = snapshot.WeekInput;
            await ScanGenericUsageFolderAsync(Path.Combine(userProfile, ".freebuff"), "Freebuff", cutoff, now, snapshot, models).ConfigureAwait(false);
            await ScanGenericUsageFolderAsync(Path.Combine(userProfile, ".config", "freebuff-desktop"), "Freebuff", cutoff, now, snapshot, models).ConfigureAwait(false);
            await ScanGenericUsageFolderAsync(Path.Combine(userProfile, ".config", "manicode"), "Freebuff", cutoff, now, snapshot, models).ConfigureAwait(false);
            await ScanGenericUsageFolderAsync(Path.Combine(appData, "Freebuff"), "Freebuff", cutoff, now, snapshot, models).ConfigureAwait(false);
            await ScanGenericUsageFolderAsync(Path.Combine(localAppData, "Freebuff"), "Freebuff", cutoff, now, snapshot, models).ConfigureAwait(false);
            await ScanGenericUsageFolderAsync(Path.Combine(appData, "manicode"), "Freebuff", cutoff, now, snapshot, models).ConfigureAwait(false);
            await TryFreebuffBalanceAsync(userProfile, appData, localAppData, snapshot).ConfigureAwait(false);

            bool hasFreebuffData = !string.IsNullOrWhiteSpace(snapshot.FreebuffBalance)
                || models.Count > modelsBeforeFreebuff
                || snapshot.WeekInput > inputBeforeFreebuff;
            if (!hasFreebuffData)
            {
                snapshot.DetectedTools.RemoveAll(t => t.Equals("Freebuff", StringComparison.OrdinalIgnoreCase)
                    || t.Equals("Free Buff", StringComparison.OrdinalIgnoreCase));
            }

            // Sort by total tokens descending so all actively used models (including Antigravity Neon) show up
            foreach (var pair in models.OrderByDescending(p => p.Value.In + p.Value.Out).ThenByDescending(p => p.Value.Cost))
            {
                snapshot.Models.Add(new AiUsageModelRow
                {
                    Model = pair.Key,
                    InputTokens = pair.Value.In,
                    OutputTokens = pair.Value.Out,
                    CostUsd = pair.Value.Cost
                });
                if (snapshot.Models.Count >= 25) break;
            }

            await TryOpenRouterBalanceAsync(state, snapshot).ConfigureAwait(false);
        }

        private static async Task ScanAntigravityAndGeminiAsync(
            string geminiRoot, DateTimeOffset cutoff, DateTimeOffset now,
            AiUsageSnapshot snapshot, Dictionary<string, (long In, long Out, double Cost)> models)
        {
            if (!Directory.Exists(geminiRoot)) return;
            var files = new List<string>();
            try
            {
                string brainDir = Path.Combine(geminiRoot, "antigravity", "brain");
                if (Directory.Exists(brainDir))
                {
                    foreach (string convDir in Directory.EnumerateDirectories(brainDir))
                    {
                        string compactLog = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                        if (File.Exists(compactLog))
                        {
                            try
                            {
                                if (File.GetLastWriteTimeUtc(compactLog) >= cutoff.UtcDateTime)
                                    files.Add(compactLog);
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            foreach (string file in files)
            {
                try
                {
                    DateTimeOffset fileTs = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(fs);
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (line.Length == 0 || line.Length > 500000) continue;
                        if (!line.Contains("\"input_tokens\"", StringComparison.Ordinal) &&
                            !line.Contains("\"output_tokens\"", StringComparison.Ordinal)) continue;
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(line);
                            JsonElement root = doc.RootElement;
                            long iTok = ReadLong(root, "input_tokens");
                            long oTok = ReadLong(root, "output_tokens");
                            long cRead = ReadLong(root, "cache_read_tokens");
                            if (iTok <= 0 && oTok <= 0 && cRead <= 0) continue;

                            string model = "Antigravity";
                            if (root.TryGetProperty("model", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String)
                            {
                                string mStr = (mEl.GetString() ?? "").Trim();
                                if (mStr.Length > 0) model = "Antigravity · " + mStr;
                            }
                            DateTimeOffset ts = fileTs;
                            if (root.TryGetProperty("created_at", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String &&
                                DateTimeOffset.TryParse(tEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedTs))
                            {
                                ts = parsedTs;
                            }
                            AddUsage(snapshot, models, model, iTok, oTok, 0, cRead, ts, now);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private static async Task ScanGenericUsageFolderAsync(
            string folder, string defaultLabel, DateTimeOffset cutoff, DateTimeOffset now,
            AiUsageSnapshot snapshot, Dictionary<string, (long In, long Out, double Cost)> models)
        {
            if (!Directory.Exists(folder)) return;
            var files = new List<string>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime) continue;
                        files.Add(file);
                        if (files.Count >= 400) break;
                    }
                    catch { }
                }
            }
            catch { }

            foreach (string file in files)
            {
                try
                {
                    DateTimeOffset fileTs = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                    using var reader = new StreamReader(file);
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (line.Length == 0 || line.Length > 250000) continue;
                        if (!line.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                            !line.Contains("usage", StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(line);
                            JsonElement root = doc.RootElement;
                            if (TryParseClaudeUsage(root, out string cm, out long ci, out long co, out long cc, out long cr, out DateTimeOffset cts))
                            {
                                AddUsage(snapshot, models, string.IsNullOrWhiteSpace(cm) ? defaultLabel : cm, ci, co, cc, cr, cts, now);
                                continue;
                            }
                            if (root.TryGetProperty("usageMetadata", out JsonElement um) && um.ValueKind == JsonValueKind.Object)
                            {
                                long iTok = ReadLong(um, "promptTokenCount");
                                long oTok = ReadLong(um, "candidatesTokenCount");
                                if (iTok > 0 || oTok > 0)
                                    AddUsage(snapshot, models, defaultLabel, iTok, oTok, 0, 0, fileTs, now);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private static async Task ScanFolderAsync(
            string folder, DateTimeOffset cutoff, DateTimeOffset now, bool isCodex,
            AiUsageSnapshot snapshot, Dictionary<string, (long In, long Out, double Cost)> models)
        {
            if (!Directory.Exists(folder)) return;
            var files = new List<string>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff.UtcDateTime) continue;
                        files.Add(file);
                        if (files.Count >= 4000) break;
                    }
                    catch { }
                }
            }
            catch { }

            foreach (string file in files)
            {
                foreach (UsageEntry e in ReadFileUsage(file, isCodex))
                    AddUsage(snapshot, models, e.Model, e.In, e.Out, e.CacheCreate, e.CacheRead, e.Ts, now);
            }
        }

        // Parsed usage per log file, reused until the file's size or write time changes, so a
        // rescan only reads new or growing sessions (WSL logs are read over the slow 9P share).
        private readonly record struct UsageEntry(string Model, long In, long Out, long CacheCreate, long CacheRead, DateTimeOffset Ts);
        private static readonly Dictionary<string, (long Len, DateTime Mtime, List<UsageEntry> Entries)> FileCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> FilesSeenThisScan = new(StringComparer.OrdinalIgnoreCase);

        private static List<UsageEntry> ReadFileUsage(string file, bool isCodex)
        {
            long len; DateTime mtime;
            try { var fi = new FileInfo(file); len = fi.Length; mtime = fi.LastWriteTimeUtc; }
            catch { return new List<UsageEntry>(); }
            lock (FileCache)
            {
                FilesSeenThisScan.Add(file);
                if (FileCache.TryGetValue(file, out var hit) && hit.Len == len && hit.Mtime == mtime) return hit.Entries;
            }

            var entries = new List<UsageEntry>();
            string currentModel = isCodex ? "Codex" : "Claude Code";
            try
            {
                using var reader = new StreamReader(file);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line.Length > 250000) continue;
                    bool maybe = isCodex
                        ? line.Contains("\"token_count\"", StringComparison.Ordinal)
                        : line.Contains("\"usage\"", StringComparison.Ordinal);
                    if (!maybe) continue;
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(line);
                        JsonElement root = doc.RootElement;
                        if (isCodex)
                        {
                            TryTrackCodexModel(root, ref currentModel);
                            if (TryParseCodexUsage(root, currentModel, out string model, out long input, out long output, out DateTimeOffset ts))
                                entries.Add(new UsageEntry(model, input, output, 0, 0, ts));
                        }
                        else if (TryParseClaudeUsage(root, out string model, out long input, out long output,
                                     out long cacheCreate, out long cacheRead, out DateTimeOffset ts))
                        {
                            entries.Add(new UsageEntry(model, input, output, cacheCreate, cacheRead, ts));
                        }
                    }
                    catch { } // one bad line must not drop the rest of the file
                }
            }
            catch { }
            lock (FileCache) FileCache[file] = (len, mtime, entries);
            return entries;
        }

        // Drops cached files that no longer exist (or were not scanned, e.g. WSL stopped).
        private static void PruneFileCache()
        {
            lock (FileCache)
            {
                var stale = new List<string>();
                foreach (string key in FileCache.Keys) if (!FilesSeenThisScan.Contains(key)) stale.Add(key);
                foreach (string key in stale) FileCache.Remove(key);
                FilesSeenThisScan.Clear();
            }
        }

        private static void TryTrackCodexModel(JsonElement root, ref string currentModel)
        {
            try
            {
                if (root.TryGetProperty("payload", out JsonElement payload))
                {
                    if (payload.TryGetProperty("model", out JsonElement m) && m.ValueKind == JsonValueKind.String)
                        currentModel = m.GetString() ?? currentModel;
                    if (payload.TryGetProperty("info", out JsonElement info) &&
                        info.TryGetProperty("model", out JsonElement im) && im.ValueKind == JsonValueKind.String)
                        currentModel = im.GetString() ?? currentModel;
                }
                if (root.TryGetProperty("model", out JsonElement rm) && rm.ValueKind == JsonValueKind.String)
                    currentModel = rm.GetString() ?? currentModel;
            }
            catch { }
        }

        public static bool TryParseClaudeUsage(
            JsonElement root, out string model, out long input, out long output,
            out long cacheCreate, out long cacheRead, out DateTimeOffset timestamp)
        {
            model = "Claude";
            input = output = cacheCreate = cacheRead = 0;
            timestamp = DateTimeOffset.Now;
            try
            {
                if (root.TryGetProperty("message", out JsonElement message) &&
                    message.TryGetProperty("usage", out JsonElement usage))
                {
                    if (message.TryGetProperty("model", out JsonElement modelEl) && modelEl.ValueKind == JsonValueKind.String)
                        model = modelEl.GetString() ?? model;
                    input = ReadLong(usage, "input_tokens");
                    output = ReadLong(usage, "output_tokens");
                    cacheCreate = ReadLong(usage, "cache_creation_input_tokens");
                    cacheRead = ReadLong(usage, "cache_read_input_tokens");
                    if (input + output + cacheCreate + cacheRead == 0) return false;
                }
                else
                {
                    return false;
                }

                if (root.TryGetProperty("timestamp", out JsonElement ts) && ts.ValueKind == JsonValueKind.String)
                    DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out timestamp);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseCodexUsage(
            JsonElement root, string fallbackModel, out string model, out long input, out long output, out DateTimeOffset timestamp)
        {
            model = fallbackModel;
            input = output = 0;
            timestamp = DateTimeOffset.Now;
            try
            {
                if (!root.TryGetProperty("payload", out JsonElement payload)) return false;
                if (!payload.TryGetProperty("type", out JsonElement type) || type.GetString() != "token_count") return false;
                if (!payload.TryGetProperty("info", out JsonElement info)) return false;
                if (!info.TryGetProperty("last_token_usage", out JsonElement usage)) return false;

                input = ReadLong(usage, "input_tokens") + ReadLong(usage, "cached_input_tokens");
                output = ReadLong(usage, "output_tokens") + ReadLong(usage, "reasoning_output_tokens");
                if (input + output == 0) return false;

                if (root.TryGetProperty("timestamp", out JsonElement ts) && ts.ValueKind == JsonValueKind.String)
                    DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out timestamp);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AddUsage(
            AiUsageSnapshot snapshot,
            Dictionary<string, (long In, long Out, double Cost)> models,
            string model, long input, long output, long cacheCreate, long cacheRead,
            DateTimeOffset timestamp, DateTimeOffset now)
        {
            var price = PriceFor(model);
            double cost = (input * price.In + output * price.Out +
                           cacheCreate * price.In * 1.25 + cacheRead * price.In * 0.10) / 1_000_000.0;

            bool today = timestamp.LocalDateTime.Date == now.LocalDateTime.Date;
            bool week = timestamp >= now.AddDays(-7);

            long totalIn = input + cacheCreate + cacheRead;
            snapshot.AllTimeInput += totalIn;
            snapshot.AllTimeOutput += output;
            snapshot.AllTimeCostUsd += cost;
            if (!models.TryGetValue(model, out var row)) row = (0, 0, 0);
            models[model] = (row.In + totalIn, row.Out + output, row.Cost + cost);

            if (today)
            {
                snapshot.TodayInput += totalIn;
                snapshot.TodayOutput += output;
                snapshot.TodayCostUsd += cost;
            }
            if (week)
            {
                snapshot.WeekInput += totalIn;
                snapshot.WeekOutput += output;
                snapshot.WeekCostUsd += cost;
            }
        }

        private static long ReadLong(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement value)) return 0;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n)) return n;
            if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out long s)) return s;
            return 0;
        }

        public static (double In, double Out) PriceFor(string model)
        {
            string m = (model ?? "").ToLowerInvariant();
            if (m.Length == 0) return (0.0, 0.0);

            // Anthropic Claude
            if (m.Contains("opus")) return (15.0, 75.0);
            if (m.Contains("sonnet")) return (3.0, 15.0);
            if (m.Contains("haiku")) return (0.80, 4.0);
            if (m.Contains("claude")) return (3.0, 15.0);

            // Google Gemini / Antigravity
            if (m.Contains("flash-lite") || m.Contains("flash lite")) return (0.075, 0.30);
            if (m.Contains("flash")) return (0.15, 0.60);
            if (m.Contains("gemini") || m.Contains("neon") || m.Contains("antigravity")) return (1.25, 10.0);

            // OpenAI / Codex
            if (m.Contains("gpt-5-mini") || m.Contains("codex-mini")) return (0.25, 2.0);
            if (m.Contains("gpt-5") || m.Contains("codex")) return (1.25, 10.0);
            if (m.Contains("gpt-4.1-mini")) return (0.40, 1.60);
            if (m.Contains("gpt-4.1")) return (2.0, 8.0);
            if (m.Contains("gpt-4o-mini")) return (0.15, 0.60);
            if (m.Contains("gpt-4o")) return (2.50, 10.0);
            if (m.Contains("o4-mini") || m.Contains("o3-mini")) return (1.10, 4.40);
            if (m.Contains("o3")) return (2.00, 8.00);
            if (m.Contains("o1")) return (15.0, 60.0);

            // Other popular models
            if (m.Contains("deepseek")) return (0.27, 1.10);
            if (m.Contains("qwen")) return (0.30, 1.20);
            if (m.Contains("llama")) return (0.20, 0.80);

            return (1.0, 4.0);
        }

        private static async Task TryOpenRouterBalanceAsync(GlobalAppState state, AiUsageSnapshot snapshot)
        {
            try
            {
                string key = CredentialStore.Read(FeatureCredentialTargets.AiApiKey("OpenRouter"));
                if (string.IsNullOrWhiteSpace(key)) return;
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/credits");
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                using var res = await Http.SendAsync(req).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) return;
                string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("data", out JsonElement data)) return;
                double total = data.TryGetProperty("total_credits", out JsonElement tc) ? tc.GetDouble() : 0;
                double used = data.TryGetProperty("total_usage", out JsonElement tu) ? tu.GetDouble() : 0;
                snapshot.OpenRouterBalance = "$" + Math.Max(0, total - used).ToString("0.00", CultureInfo.InvariantCulture) + " left";
            }
            catch { }
        }

        private static string ReadFreebuffAuthToken(string userProfile, string appData, string localAppData)
        {
            string envKey = Environment.GetEnvironmentVariable("FREEBUFF_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey)) return envKey.Trim();
            envKey = Environment.GetEnvironmentVariable("CODEBUFF_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey)) return envKey.Trim();

            string[] candidateFiles =
            {
                Path.Combine(userProfile, ".config", "manicode", "credentials.json"),
                Path.Combine(userProfile, ".config", "freebuff", "credentials.json"),
                Path.Combine(userProfile, ".config", "freebuff-desktop", "credentials.json"),
                Path.Combine(userProfile, ".freebuff", "credentials.json"),
                Path.Combine(appData, "manicode", "credentials.json"),
                Path.Combine(localAppData, "manicode", "credentials.json"),
                Path.Combine(appData, "Freebuff", "credentials.json"),
                Path.Combine(localAppData, "Freebuff", "credentials.json")
            };

            foreach (string path in candidateFiles)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;

                    if (root.TryGetProperty("default", out JsonElement def) && def.ValueKind == JsonValueKind.Object)
                    {
                        if (def.TryGetProperty("authToken", out JsonElement dt) && dt.ValueKind == JsonValueKind.String)
                        {
                            string tok = dt.GetString();
                            if (!string.IsNullOrWhiteSpace(tok)) return tok.Trim();
                        }
                    }
                    foreach (string prop in new[] { "authToken", "token", "apiKey" })
                    {
                        if (root.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String)
                        {
                            string tok = el.GetString();
                            if (!string.IsNullOrWhiteSpace(tok)) return tok.Trim();
                        }
                    }
                }
                catch { }
            }
            return "";
        }

        private static async Task TryFreebuffBalanceAsync(
            string userProfile, string appData, string localAppData, AiUsageSnapshot snapshot)
        {
            try
            {
                string token = ReadFreebuffAuthToken(userProfile, appData, localAppData);
                if (string.IsNullOrWhiteSpace(token)) return;

                using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.codebuff.com/api/v1/usage");
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                req.Content = new StringContent("{\"fingerprintId\":\"openpixel-usage\"}", System.Text.Encoding.UTF8, "application/json");
                using var res = await Http.SendAsync(req).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) return;

                string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                bool hasRemaining = root.TryGetProperty("remainingBalance", out JsonElement remEl) && remEl.ValueKind == JsonValueKind.Number;
                bool hasUsage = root.TryGetProperty("usage", out JsonElement useEl) && useEl.ValueKind == JsonValueKind.Number;
                if (!hasRemaining && !hasUsage) return;

                if (hasRemaining)
                {
                    double rem = Math.Max(0, remEl.GetDouble());
                    string remStr = rem.ToString("N0", CultureInfo.InvariantCulture) + " credits left";
                    if (hasUsage)
                    {
                        double used = Math.Max(0, useEl.GetDouble());
                        remStr += " · " + used.ToString("N0", CultureInfo.InvariantCulture) + " used";
                    }
                    snapshot.FreebuffBalance = remStr;
                }
                else if (hasUsage)
                {
                    double used = Math.Max(0, useEl.GetDouble());
                    snapshot.FreebuffBalance = used.ToString("N0", CultureInfo.InvariantCulture) + " credits used";
                }
            }
            catch { }
        }
    }
}
