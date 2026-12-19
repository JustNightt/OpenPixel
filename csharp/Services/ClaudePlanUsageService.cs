using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // Claude plan limits (5-hour session and weekly), the same numbers Claude Code's
    // /usage shows. They are not in the local logs, so this asks Anthropic with the
    // Claude Code login already on this PC.
    //
    // The login is only ever READ: never refreshed, never written. Claude Code rotates
    // its refresh token, so refreshing it here would sign Claude Code out. Instead every
    // Claude Code install (Windows and each WSL distro) is checked and the freshest
    // unexpired token is used. The token stays in memory for one request and is never
    // logged or cached. The endpoint is undocumented, so a changed response is
    // reported, not guessed at.
    public static class ClaudePlanUsageService
    {
        private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
        private static readonly HttpClient Http = ResilientHttp.Create(TimeSpan.FromSeconds(15));
        private static bool _fetching;

        public static void EnsureFresh(GlobalAppState state, bool force = false)
        {
            if (state == null || _fetching) return;
            long age = ConfigManager.GetTickMs() - state.AiUsage.PlanFetchedMs;
            bool due = state.AiUsage.PlanFetchedMs == 0 || age >= 5 * 60 * 1000 ||
                       (state.AiUsage.PlanError.Length > 0 && age >= 60 * 1000);
            if (!force && !due) return;

            _fetching = true;
            lock (state.SyncRoot) state.AiUsage.PlanLoading = true;
            WindowsSystemHooks.RequestUiWake();
            _ = Task.Run(async () => await FetchAsync(state).ConfigureAwait(false));
        }

        private static async Task FetchAsync(GlobalAppState state)
        {
            try
            {
                Login login = FindFreshestLogin();
                if (login == null)
                    throw new InvalidOperationException("No Claude Code login found on this PC. Sign in with `claude` first.");
                if (login.ExpiresUtc <= DateTime.UtcNow)
                    throw new InvalidOperationException("Claude login expired. Run `claude` once to refresh it.");

                using HttpResponseMessage response = await ResilientHttp.SendAsync(Http, () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + login.AccessToken);
                    req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    req.Headers.TryAddWithoutValidation("User-Agent", "OpenPixel/" + AutoUpdater.CurrentVersion);
                    return req;
                }).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    throw new InvalidOperationException("Claude rejected the saved login. Run `claude` once to refresh it.");
                if (response.StatusCode == (HttpStatusCode)429)
                    throw new InvalidOperationException("Claude is rate limiting usage checks. Retrying shortly.");
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("Claude usage returned HTTP " + (int)response.StatusCode + ".");

                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!TryParse(json, out PlanWindow session, out PlanWindow week))
                    throw new InvalidOperationException("Claude changed its usage format; limits can't be read.");

                lock (state.SyncRoot)
                {
                    var u = state.AiUsage;
                    u.PlanName = login.Plan;
                    u.PlanSessionPct = session.Percent;
                    u.PlanSessionResetsUtc = session.ResetsUtc;
                    u.PlanWeekPct = week.Percent;
                    u.PlanWeekResetsUtc = week.ResetsUtc;
                    u.PlanHasData = true;
                    u.PlanError = "";
                    u.PlanFetchedMs = ConfigManager.GetTickMs();
                }
            }
            catch (Exception ex)
            {
                // Keep the last good numbers; only the note changes.
                lock (state.SyncRoot)
                {
                    state.AiUsage.PlanError = ResilientHttp.Describe(ex, "Claude");
                    state.AiUsage.PlanFetchedMs = ConfigManager.GetTickMs();
                }
            }
            finally
            {
                _fetching = false;
                lock (state.SyncRoot) state.AiUsage.PlanLoading = false;
                WindowsSystemHooks.RequestUiWake();
            }
        }

        public struct PlanWindow
        {
            public double Percent;
            public DateTime ResetsUtc;
        }

        // { "five_hour": { "utilization": 29.0, "resets_at": "..." }, "seven_day": { ... } }
        public static bool TryParse(string json, out PlanWindow session, out PlanWindow week)
        {
            session = default;
            week = default;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                return TryReadWindow(doc.RootElement, "five_hour", out session) &
                       TryReadWindow(doc.RootElement, "seven_day", out week);
            }
            catch { return false; }
        }

        private static bool TryReadWindow(JsonElement root, string name, out PlanWindow window)
        {
            window = default;
            if (!root.TryGetProperty(name, out JsonElement w) || w.ValueKind != JsonValueKind.Object) return false;
            JsonElement util;
            if (!(w.TryGetProperty("utilization_precise", out util) && util.ValueKind == JsonValueKind.Number) &&
                !(w.TryGetProperty("utilization", out util) && util.ValueKind == JsonValueKind.Number))
                return false;
            window.Percent = Math.Clamp(util.GetDouble(), 0.0, 100.0);
            if (w.TryGetProperty("resets_at", out JsonElement r) && r.ValueKind == JsonValueKind.String &&
                DateTime.TryParse(r.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime resets))
                window.ResetsUtc = resets;
            return true;
        }

        private sealed class Login
        {
            public string AccessToken = "";
            public DateTime ExpiresUtc;
            public string Plan = "";
        }

        private static Login FindFreshestLogin()
        {
            Login best = null;
            foreach (string dir in CandidateClaudeDirs())
            {
                Login login = TryReadLogin(Path.Combine(dir, ".credentials.json"));
                if (login != null && (best == null || login.ExpiresUtc > best.ExpiresUtc)) best = login;
                // The Windows login comes first. Only look in WSL when it is missing or about to
                // expire: opening \\wsl.localhost\<distro> starts that distro if it is stopped.
                if (best != null && best.ExpiresUtc > DateTime.UtcNow.AddMinutes(5)) break;
            }
            return best;
        }

        private static Login TryReadLogin(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("claudeAiOauth", out JsonElement o)) return null;
                string token = o.TryGetProperty("accessToken", out JsonElement t) ? t.GetString() ?? "" : "";
                if (token.Length == 0) return null;
                long expiresMs = o.TryGetProperty("expiresAt", out JsonElement e) && e.TryGetInt64(out long ms) ? ms : 0;
                string plan = o.TryGetProperty("subscriptionType", out JsonElement p) ? p.GetString() ?? "" : "";
                return new Login
                {
                    AccessToken = token,
                    ExpiresUtc = expiresMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(expiresMs).UtcDateTime : DateTime.MinValue,
                    Plan = plan
                };
            }
            catch { return null; }
        }

        // Windows %USERPROFILE%\.claude, then ~/.claude in every registered WSL distro.
        // \\wsl.localhost\ cannot be listed, so distro names come from the registry.
        private static IEnumerable<string> CandidateClaudeDirs()
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

            var distros = new List<string>();
            try
            {
                using RegistryKey lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
                if (lxss != null)
                {
                    foreach (string id in lxss.GetSubKeyNames())
                    {
                        using RegistryKey d = lxss.OpenSubKey(id);
                        if (d?.GetValue("DistributionName") is string name && name.Length > 0) distros.Add(name);
                    }
                }
            }
            catch { }

            foreach (string distro in distros)
            {
                string root = @"\\wsl.localhost\" + distro;
                string[] homes;
                try { homes = Directory.GetDirectories(Path.Combine(root, "home")); }
                catch { continue; } // distro not running or not reachable
                foreach (string home in homes) yield return Path.Combine(home, ".claude");
                yield return Path.Combine(root, "root", ".claude");
            }
        }

        public static string ResetsIn(DateTime resetsUtc, DateTime nowUtc)
        {
            if (resetsUtc == default) return "";
            TimeSpan left = resetsUtc - nowUtc;
            if (left.TotalMinutes < 1) return "resets now";
            if (left.TotalHours < 1) return $"resets in {(int)left.TotalMinutes}m";
            if (left.TotalHours < 24) return $"resets in {(int)left.TotalHours}h {left.Minutes}m";
            return "resets " + resetsUtc.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        }
    }
}
