using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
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
        private static bool _fetchingRepos;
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
                state.GitHub.Repos.Clear();
                state.GitHub.ReposFetchedMs = 0;
                state.GitHub.ReposError = "";
                state.GitHub.RepoPage = 0;
            }
            long now = ConfigManager.GetTickMs();
            if (!_fetchingRepos && (force || state.GitHub.ReposFetchedMs == 0 || now - state.GitHub.ReposFetchedMs >= 15 * 60 * 1000))
            {
                _fetchingRepos = true;
                state.GitHub.ReposLoading = true;
                state.GitHub.ReposError = "";
                _ = Task.Run(async () => await FetchReposAsync(state, user).ConfigureAwait(false));
            }
            if (_fetching) return;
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
                user = (user ?? "").Trim().TrimStart('@');
                int ghSlash = user.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase);
                if (ghSlash >= 0) user = user.Substring(ghSlash + "github.com/".Length).Trim('/').Split('/')[0];

                int year = state.GitHub.SelectedYear;
                if (year < 2008 || year > DateTime.Today.Year) year = DateTime.Today.Year;
                string url = "https://github.com/users/" + Uri.EscapeDataString(user) + "/contributions";
                if (year < DateTime.Today.Year)
                {
                    url += $"?from={year}-01-01&to={year}-12-31";
                }
                using var reqMsg = new HttpRequestMessage(HttpMethod.Get, url);
                reqMsg.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
                reqMsg.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) OpenPixel/" + AutoUpdater.CurrentVersion);
                using HttpResponseMessage response = await Http.SendAsync(reqMsg).ConfigureAwait(false);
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

        public static bool IsRepoPinned(GlobalAppState state, string fullName)
        {
            if (state?.Settings?.PinnedGitHubRepos == null || string.IsNullOrWhiteSpace(fullName)) return false;
            return state.Settings.PinnedGitHubRepos.Any(p => string.Equals(p, fullName, StringComparison.OrdinalIgnoreCase));
        }

        public static void TogglePinRepo(GlobalAppState state, string fullName)
        {
            if (state?.Settings == null || string.IsNullOrWhiteSpace(fullName)) return;
            lock (state.SyncRoot)
            {
                state.Settings.PinnedGitHubRepos ??= new List<string>();
                int idx = state.Settings.PinnedGitHubRepos.FindIndex(p => string.Equals(p, fullName, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) state.Settings.PinnedGitHubRepos.RemoveAt(idx);
                else state.Settings.PinnedGitHubRepos.Insert(0, fullName);
            }
            ConfigManager.SaveAtomic(state);
            _ = Task.Run(async () => await FetchPinnedRepoDetailsAsync(state).ConfigureAwait(false));
            WindowsSystemHooks.RequestUiWake();
        }

        public static void OpenRepoUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private static async Task FetchReposAsync(GlobalAppState state, string user)
        {
            try
            {
                user = (user ?? "").Trim().TrimStart('@');
                int ghSlash = user.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase);
                if (ghSlash >= 0) user = user.Substring(ghSlash + "github.com/".Length).Trim('/').Split('/')[0];
                string url = "https://api.github.com/users/" + Uri.EscapeDataString(user) + "/repos?sort=updated&per_page=30&type=owner";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                req.Headers.TryAddWithoutValidation("User-Agent", "OpenPixel/" + AutoUpdater.CurrentVersion);
                using HttpResponseMessage response = await Http.SendAsync(req).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("GitHub API HTTP " + (int)response.StatusCode);

                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!string.Equals((state.Settings.GitHubUsername ?? "").Trim(), user, StringComparison.OrdinalIgnoreCase))
                    return;

                var list = new List<GitHubRepoInfo>();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement el in doc.RootElement.EnumerateArray())
                    {
                        string name = el.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                        string full = el.TryGetProperty("full_name", out var fEl) ? (fEl.GetString() ?? "") : name;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        list.Add(new GitHubRepoInfo
                        {
                            Name = name,
                            FullName = full,
                            Description = el.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "",
                            Language = el.TryGetProperty("language", out var lEl) && lEl.ValueKind == JsonValueKind.String ? (lEl.GetString() ?? "") : "",
                            Stars = el.TryGetProperty("stargazers_count", out var sEl) && sEl.TryGetInt32(out int sc) ? sc : 0,
                            Forks = el.TryGetProperty("forks_count", out var fkEl) && fkEl.TryGetInt32(out int fc) ? fc : 0,
                            OpenIssues = el.TryGetProperty("open_issues_count", out var iEl) && iEl.TryGetInt32(out int ic) ? ic : 0,
                            // Note: /users/{user}/repos returns watchers_count == stargazers_count (GitHub API quirk).
                            // True watchers (subscribers_count) are fetched per pinned repo in FetchPinnedRepoDetailsAsync.
                            Watchers = 0,
                            HasExactWatchers = false,
                            HtmlUrl = el.TryGetProperty("html_url", out var uEl) ? (uEl.GetString() ?? "") : $"https://github.com/{full}",
                            UpdatedAt = el.TryGetProperty("updated_at", out var upEl) ? (upEl.GetString() ?? "") : ""
                        });
                    }
                }
                lock (state.SyncRoot)
                {
                    state.GitHub.Repos.Clear();
                    state.GitHub.Repos.AddRange(list);
                    state.GitHub.ReposError = "";
                    state.GitHub.ReposFetchedMs = ConfigManager.GetTickMs();
                }
                await FetchPinnedRepoDetailsAsync(state).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (state.SyncRoot)
                {
                    state.GitHub.ReposError = ex.Message;
                    state.GitHub.ReposFetchedMs = ConfigManager.GetTickMs();
                }
            }
            finally
            {
                _fetchingRepos = false;
                lock (state.SyncRoot) state.GitHub.ReposLoading = false;
                WindowsSystemHooks.RequestUiWake();
            }
        }

        // Fetches the individual /repos/{owner}/{repo} endpoint for pinned repos so we get the
        // true GitHub "Watching" count (subscribers_count) instead of the legacy watchers_count (= stars).
        private static async Task FetchPinnedRepoDetailsAsync(GlobalAppState state)
        {
            List<string> pinned;
            lock (state.SyncRoot)
            {
                pinned = state.Settings.PinnedGitHubRepos != null
                    ? new List<string>(state.Settings.PinnedGitHubRepos)
                    : new List<string>();
            }
            if (pinned.Count == 0) return;

            foreach (string fullName in pinned.Take(4))
            {
                if (string.IsNullOrWhiteSpace(fullName) || !fullName.Contains('/')) continue;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/" + fullName.Trim());
                    req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                    req.Headers.TryAddWithoutValidation("User-Agent", "OpenPixel/" + AutoUpdater.CurrentVersion);
                    using HttpResponseMessage resp = await Http.SendAsync(req).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;
                    string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    var el = doc.RootElement;
                    int stars = el.TryGetProperty("stargazers_count", out var sEl) && sEl.TryGetInt32(out int sc) ? sc : -1;
                    int forks = el.TryGetProperty("forks_count", out var fEl) && fEl.TryGetInt32(out int fc) ? fc : -1;
                    int issues = el.TryGetProperty("open_issues_count", out var iEl) && iEl.TryGetInt32(out int ic) ? ic : -1;
                    int subs = el.TryGetProperty("subscribers_count", out var subEl) && subEl.TryGetInt32(out int subc) ? subc : -1;

                    lock (state.SyncRoot)
                    {
                        var repo = state.GitHub.Repos.FirstOrDefault(r => string.Equals(r.FullName, fullName, StringComparison.OrdinalIgnoreCase));
                        if (repo != null)
                        {
                            if (stars >= 0) repo.Stars = stars;
                            if (forks >= 0) repo.Forks = forks;
                            if (issues >= 0) repo.OpenIssues = issues;
                            if (subs >= 0) { repo.Watchers = subs; repo.HasExactWatchers = true; }
                        }
                    }
                    WindowsSystemHooks.RequestUiWake();
                }
                catch { }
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
