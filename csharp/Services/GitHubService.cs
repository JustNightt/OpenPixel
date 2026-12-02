using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // GitHub has no public REST endpoint for the contribution calendar without a
    // token, so this reads the same public contributions page a browser does.
    public static class GitHubService
    {
        private static readonly HttpClient Http = CreateClient();
        private static readonly Regex TdTag = new(@"<td\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DateAttr = new("data-date=\"(\\d{4}-\\d{2}-\\d{2})\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex LevelAttr = new("data-level=\"([0-4])\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AriaAttr = new("aria-label=\"([^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TooltipTag = new(@"<tool-tip\b[^>]*\bfor=""([^""]+)""[^>]*>(.*?)</tool-tip>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex IdAttr = new("id=\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TotalText = new(@"([\d,]+)\s+contributions?\s+in\s+the\s+last\s+year", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex TotalYear = new(@"([\d,]+)\s+contributions?\s+in\s+\d{4}", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CountText = new(@"^(\d[\d,]*)\s+contribution", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static bool _fetching;
        private static string _detectedUser = "";
        private static long _detectedAtMs;

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "OpenPixel/" + AutoUpdater.CurrentVersion);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
            return client;
        }

        public static void EnsureFresh(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            string user = (state.Settings.GitHubUsername ?? "").Trim();
            if (user.Length == 0)
            {
                string detected = DetectUsername();
                if (detected.Length > 0)
                {
                    state.Settings.GitHubUsername = detected;
                    state.GitHub.Username = detected;
                    user = detected;
                }
                else
                {
                    if (state.GitHub.HasData || state.GitHub.Days.Count > 0)
                    {
                        state.GitHub.HasData = false;
                        state.GitHub.Days.Clear();
                        state.GitHub.Username = "";
                    }
                    return;
                }
            }
            if (!string.Equals(state.GitHub.Username, user, StringComparison.OrdinalIgnoreCase))
            {
                state.GitHub.Username = user;
                state.GitHub.HasData = false;
                state.GitHub.Error = "";
                state.GitHub.Days.Clear();
            }
            if (_fetching) return;
            long now = ConfigManager.GetTickMs();
            if (!force && state.GitHub.HasData && now - state.GitHub.FetchedMs < 15 * 60 * 1000) return;
            if (!force && state.GitHub.Error.Length > 0 && now - state.GitHub.FetchedMs < 60 * 1000) return;

            _fetching = true;
            state.GitHub.Loading = true;
            state.GitHub.Error = "";
            WindowsSystemHooks.RequestUiWake();
            _ = Task.Run(async () => await FetchAsync(state, user).ConfigureAwait(false));
        }

        // Zero-config default: read the GitHub owner from this checkout's origin
        // remote. A published copy outside a git checkout still gets the panel's
        // one-field username prompt.
        public static string DetectUsername()
        {
            long now = ConfigManager.GetTickMs();
            if (_detectedAtMs > 0 && now - _detectedAtMs < 10 * 60 * 1000) return _detectedUser;
            _detectedAtMs = now;
            _detectedUser = "";
            try
            {
                var psi = new ProcessStartInfo("git", "config --get remote.origin.url")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                using var process = Process.Start(psi);
                if (process == null) return "";
                if (!process.WaitForExit(900))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return "";
                }
                string url = process.StandardOutput.ReadToEnd().Trim();
                Match match = Regex.Match(url, @"github\.com[:/]+([^/\s]+)/[^/\s]+",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (match.Success)
                {
                    string owner = match.Groups[1].Value;
                    if (!owner.Equals("www", StringComparison.OrdinalIgnoreCase) && owner.Length > 0)
                        _detectedUser = owner;
                }
            }
            catch { }
            return _detectedUser;
        }

        public static void SetYear(GlobalAppState state, int year)
        {
            if (state == null) return;
            int clamped = Math.Clamp(year, 2008, DateTime.Today.Year);
            lock (state.SyncRoot)
            {
                if (state.GitHub.SelectedYear == clamped && state.GitHub.HasData) return;
                state.GitHub.SelectedYear = clamped;
                state.GitHub.HasData = false;
                state.GitHub.Error = "";
                state.GitHub.Days.Clear();
            }
            EnsureFresh(state, force: true);
        }

        private static async Task FetchAsync(GlobalAppState state, string user)
        {
            try
            {
                int year = state.GitHub.SelectedYear;
                if (year < 2008 || year > DateTime.Today.Year) year = DateTime.Today.Year;
                string url = "https://github.com/users/" + Uri.EscapeDataString(user) + "/contributions";
                if (year < DateTime.Today.Year)
                {
                    url += $"?from={year}-01-01&to={year}-12-31";
                }
                using HttpResponseMessage response = await Http.GetAsync(url).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    throw new InvalidOperationException("No GitHub user named @" + user + ".");
                if (response.StatusCode == (HttpStatusCode)429)
                    throw new InvalidOperationException("GitHub is rate limiting. Try again in a minute.");
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("GitHub returned HTTP " + (int)response.StatusCode + ".");

                string html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!string.Equals((state.Settings.GitHubUsername ?? "").Trim(), user, StringComparison.OrdinalIgnoreCase))
                    return;
                var days = ParseDays(html);
                if (days.Count == 0)
                    throw new InvalidOperationException("Could not read the contribution graph for @" + user + ".");

                int total = ParseTotal(html);
                if (total <= 0) total = days.Sum(d => d.Count);
                DateTime today = DateTime.Today;
                var byDate = days.GroupBy(d => d.Date.Date).ToDictionary(g => g.Key, g => g.Last());
                int todayCount = byDate.TryGetValue(today, out GitHubDay todayDay) ? Math.Max(todayDay.Count, todayDay.Level > 0 ? 1 : 0) : 0;

                var ordered = days.OrderBy(d => d.Date).ToList();
                int longest = 0, run = 0;
                DateTime previous = DateTime.MinValue;
                foreach (GitHubDay day in ordered)
                {
                    if (day.Date.Date == previous.AddDays(1) && day.Level > 0) run++;
                    else run = day.Level > 0 ? 1 : 0;
                    longest = Math.Max(longest, run);
                    previous = day.Date.Date;
                }

                int current = 0;
                DateTime cursor = today;
                if (!byDate.TryGetValue(cursor, out GitHubDay cursorDay) || cursorDay.Level == 0)
                    cursor = cursor.AddDays(-1);
                while (byDate.TryGetValue(cursor, out GitHubDay streakDay) && streakDay.Level > 0)
                {
                    current++;
                    cursor = cursor.AddDays(-1);
                }

                lock (state.SyncRoot)
                {
                    state.GitHub.Username = user;
                    state.GitHub.HasData = true;
                    state.GitHub.Total = total;
                    state.GitHub.Today = todayCount;
                    state.GitHub.CurrentStreak = current;
                    state.GitHub.LongestStreak = longest;
                    state.GitHub.Error = "";
                    state.GitHub.FetchedMs = ConfigManager.GetTickMs();
                    state.GitHub.Days.Clear();
                    state.GitHub.Days.AddRange(days);
                }
            }
            catch (Exception ex)
            {
                lock (state.SyncRoot)
                {
                    state.GitHub.Error = ex is HttpRequestException ? "Network error: " + ex.Message : ex.Message;
                    state.GitHub.FetchedMs = ConfigManager.GetTickMs();
                }
            }
            finally
            {
                _fetching = false;
                lock (state.SyncRoot) state.GitHub.Loading = false;
                WindowsSystemHooks.RequestUiWake();
            }
        }

        public static List<GitHubDay> ParseDays(string html)
        {
            var result = new List<GitHubDay>();
            if (string.IsNullOrEmpty(html)) return result;

            // New GitHub markup puts the readable count in a <tool-tip for="cell-id">.
            var tooltipCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (Match tip in TooltipTag.Matches(html))
            {
                string id = tip.Groups[1].Value;
                string text = Regex.Replace(tip.Groups[2].Value, "<[^>]+>", "").Trim();
                Match countMatch = CountText.Match(text);
                if (countMatch.Success && int.TryParse(countMatch.Groups[1].Value.Replace(",", ""), out int parsed))
                    tooltipCounts[id] = parsed;
                else if (text.StartsWith("No contributions", StringComparison.OrdinalIgnoreCase))
                    tooltipCounts[id] = 0;
            }

            foreach (Match tag in TdTag.Matches(html))
            {
                Match dateMatch = DateAttr.Match(tag.Value);
                Match levelMatch = LevelAttr.Match(tag.Value);
                if (!dateMatch.Success || !levelMatch.Success) continue;
                if (!DateTime.TryParseExact(dateMatch.Groups[1].Value, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)) continue;
                int level = Math.Clamp(levelMatch.Groups[1].Value[0] - '0', 0, 4);
                int count = 0;
                Match aria = AriaAttr.Match(tag.Value);
                if (aria.Success)
                {
                    Match countMatch = CountText.Match(aria.Groups[1].Value.Trim());
                    if (countMatch.Success && int.TryParse(countMatch.Groups[1].Value.Replace(",", ""), out int parsed))
                        count = parsed;
                }
                if (count == 0)
                {
                    Match idMatch = IdAttr.Match(tag.Value);
                    if (idMatch.Success && tooltipCounts.TryGetValue(idMatch.Groups[1].Value, out int tooltipCount))
                        count = tooltipCount;
                }
                result.Add(new GitHubDay { Date = date, Level = level, Count = count });
            }
            return result;
        }

        public static int ParseTotal(string html)
        {
            if (string.IsNullOrEmpty(html)) return 0;
            Match match = TotalText.Match(html);
            if (!match.Success) match = TotalYear.Match(html);
            if (match.Success && int.TryParse(match.Groups[1].Value.Replace(",", ""), out int total))
                return total;
            return 0;
        }
    }
}
