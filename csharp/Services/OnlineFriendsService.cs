using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // Aggregates live online friends across Discord, Xbox, and Steam for the Online Friends widget.
    public static class OnlineFriendsService
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        private static int _refreshing = 0;
        private static long _lastRefreshMs = 0;

        public static void RefreshIfStale(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            long now = ConfigManager.GetTickMs();
            if (!force && _lastRefreshMs > 0 && (now - _lastRefreshMs) < 45_000) return;
            if (Interlocked.Exchange(ref _refreshing, 1) != 0) return;
            _lastRefreshMs = now;
            _ = Task.Run(async () =>
            {
                try { await RefreshCoreAsync(state).ConfigureAwait(false); }
                catch { }
                finally { Interlocked.Exchange(ref _refreshing, 0); }
            });
        }

        private static async Task RefreshCoreAsync(GlobalAppState state)
        {
            lock (state.SyncRoot) state.OnlineFriends.Loading = true;

            var combined = new List<OnlineFriendInfo>();
            bool discordReady = state.Discord.Connected;
            bool steamReady = false;
            bool xboxReady = false;

            // 1. Discord (live RPC relationships + active voice peers)
            try
            {
                var dcFriends = await DiscordService.TryGetOnlineFriendsAsync(state).ConfigureAwait(false);
                if (dcFriends.Count > 0) discordReady = true;
                combined.AddRange(dcFriends);
            }
            catch { }

            // 2. Steam (auto-detects local SteamID64 from Steam install + Steam Web API key)
            try
            {
                string steamKey = CredentialStore.Read(FeatureCredentialTargets.SteamApiKey);
                string steamId = state.Settings.SteamId64;
                if (string.IsNullOrWhiteSpace(steamId))
                {
                    steamId = TryDetectLocalSteamId64();
                    if (!string.IsNullOrWhiteSpace(steamId))
                    {
                        state.Settings.SteamId64 = steamId;
                    }
                }
                if (!string.IsNullOrWhiteSpace(steamKey) && !string.IsNullOrWhiteSpace(steamId))
                {
                    steamReady = true;
                    var steamFriends = await FetchSteamOnlineFriendsAsync(steamKey.Trim(), steamId.Trim()).ConfigureAwait(false);
                    combined.AddRange(steamFriends);
                }
            }
            catch { }

            // 3. Xbox Live (OpenXBL API key)
            try
            {
                string xboxKey = CredentialStore.Read(FeatureCredentialTargets.XboxApiKey);
                if (!string.IsNullOrWhiteSpace(xboxKey))
                {
                    xboxReady = true;
                    var xboxFriends = await FetchXboxOnlineFriendsAsync(xboxKey.Trim()).ConfigureAwait(false);
                    combined.AddRange(xboxFriends);
                }
            }
            catch { }

            // Sort: Playing / In Voice first, then Online, then Away; alphabetical within group
            combined.Sort((a, b) =>
            {
                int ra = RankFriend(a), rb = RankFriend(b);
                if (ra != rb) return ra.CompareTo(rb);
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            string note = "";
            if (!discordReady && !steamReady && !xboxReady)
                note = "Click Setup to link Discord, Xbox, or Steam";
            else if (combined.Count == 0)
                note = "No friends online right now";

            lock (state.SyncRoot)
            {
                state.OnlineFriends.Friends.Clear();
                state.OnlineFriends.Friends.AddRange(combined);
                state.OnlineFriends.DiscordReady = discordReady;
                state.OnlineFriends.SteamReady = steamReady;
                state.OnlineFriends.XboxReady = xboxReady;
                state.OnlineFriends.StatusNote = note;
                state.OnlineFriends.UpdatedMs = ConfigManager.GetTickMs();
                state.OnlineFriends.Loading = false;
            }
            WindowsSystemHooks.RequestUiWake();
        }

        private static int RankFriend(OnlineFriendInfo f)
        {
            if (f.Status.Equals("Speaking", StringComparison.OrdinalIgnoreCase)) return 0;
            if (f.Status.Equals("In Voice", StringComparison.OrdinalIgnoreCase)) return 1;
            if (f.IsPlaying || f.Status.Equals("Playing", StringComparison.OrdinalIgnoreCase) || f.Status.Equals("In-Game", StringComparison.OrdinalIgnoreCase)) return 2;
            if (f.Status.Equals("Online", StringComparison.OrdinalIgnoreCase)) return 3;
            return 4;
        }

        public static string TryDetectLocalSteamId64()
        {
            try
            {
                string steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (string.IsNullOrWhiteSpace(steamPath))
                    steamPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
                string vdfPath = Path.Combine(steamPath.Replace('/', '\\'), "config", "loginusers.vdf");
                if (!File.Exists(vdfPath)) return "";
                string text = File.ReadAllText(vdfPath);
                // Find the SteamID64 block with "MostRecent" "1" (or first 17-digit 7656119... id)
                var matches = Regex.Matches(text, "\"(7656119\\d{10})\"\\s*\\{([^}]*)\\}", RegexOptions.Singleline);
                string fallback = "";
                foreach (Match m in matches)
                {
                    string id = m.Groups[1].Value;
                    string body = m.Groups[2].Value;
                    if (string.IsNullOrEmpty(fallback)) fallback = id;
                    if (Regex.IsMatch(body, "\"MostRecent\"\\s+\"1\"", RegexOptions.IgnoreCase))
                        return id;
                }
                return fallback;
            }
            catch { return ""; }
        }

        private static async Task<List<OnlineFriendInfo>> FetchSteamOnlineFriendsAsync(string apiKey, string steamId64)
        {
            var result = new List<OnlineFriendInfo>();
            string listUrl = $"https://api.steampowered.com/ISteamUser/GetFriendList/v1/?key={Uri.EscapeDataString(apiKey)}&steamid={Uri.EscapeDataString(steamId64)}&relationship=friend";
            using HttpResponseMessage listResp = await Http.GetAsync(listUrl).ConfigureAwait(false);
            if (!listResp.IsSuccessStatusCode) return result;
            string listBody = await listResp.Content.ReadAsStringAsync().ConfigureAwait(false);

            var ids = new List<string>();
            using (var doc = JsonDocument.Parse(listBody))
            {
                if (doc.RootElement.TryGetProperty("friendslist", out var fl) &&
                    fl.TryGetProperty("friends", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.TryGetProperty("steamid", out var sid))
                        {
                            string s = sid.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) ids.Add(s);
                        }
                        if (ids.Count >= 100) break;
                    }
                }
            }
            if (ids.Count == 0) return result;

            string sumUrl = $"https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/?key={Uri.EscapeDataString(apiKey)}&steamids={string.Join(",", ids)}";
            using HttpResponseMessage sumResp = await Http.GetAsync(sumUrl).ConfigureAwait(false);
            if (!sumResp.IsSuccessStatusCode) return result;
            string sumBody = await sumResp.Content.ReadAsStringAsync().ConfigureAwait(false);

            using (var doc = JsonDocument.Parse(sumBody))
            {
                if (doc.RootElement.TryGetProperty("response", out var resp) &&
                    resp.TryGetProperty("players", out var players) && players.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in players.EnumerateArray())
                    {
                        int pState = p.TryGetProperty("personastate", out var ps) && ps.TryGetInt32(out int v) ? v : 0;
                        string game = p.TryGetProperty("gameextrainfo", out var ge) ? (ge.GetString() ?? "") : "";
                        if (pState == 0 && string.IsNullOrWhiteSpace(game)) continue; // Offline

                        string name = p.TryGetProperty("personaname", out var pn) ? (pn.GetString() ?? "") : "";
                        string sid = p.TryGetProperty("steamid", out var idEl) ? (idEl.GetString() ?? "") : "";
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        string statusStr = !string.IsNullOrWhiteSpace(game) ? "In-Game"
                            : pState == 3 || pState == 4 ? "Away"
                            : pState == 2 ? "Busy"
                            : "Online";
                        result.Add(new OnlineFriendInfo
                        {
                            Id = "st-" + sid,
                            Name = name,
                            Platform = FriendPlatform.Steam,
                            Status = statusStr,
                            Activity = game
                        });
                    }
                }
            }
            return result;
        }

        private static async Task<List<OnlineFriendInfo>> FetchXboxOnlineFriendsAsync(string apiKey)
        {
            var result = new List<OnlineFriendInfo>();
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://xbl.io/api/v2/friends");
            req.Headers.TryAddWithoutValidation("X-Authorization", apiKey);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using HttpResponseMessage resp = await Http.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return result;
            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var person in people.EnumerateArray())
            {
                string presState = person.TryGetProperty("presenceState", out var ps) ? (ps.GetString() ?? "") : "";
                if (!presState.Equals("Online", StringComparison.OrdinalIgnoreCase) &&
                    !presState.Equals("Away", StringComparison.OrdinalIgnoreCase))
                    continue;

                string name = person.TryGetProperty("gamertag", out var gt) ? (gt.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(name) && person.TryGetProperty("displayName", out var dn))
                    name = dn.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;

                string xuid = person.TryGetProperty("xuid", out var xu) ? (xu.GetString() ?? name) : name;
                string presText = person.TryGetProperty("presenceText", out var pt) ? (pt.GetString() ?? "") : "";
                if (presText.Equals("Online", StringComparison.OrdinalIgnoreCase) || presText.Equals("Home", StringComparison.OrdinalIgnoreCase))
                    presText = "";

                result.Add(new OnlineFriendInfo
                {
                    Id = "xb-" + xuid,
                    Name = name,
                    Platform = FriendPlatform.Xbox,
                    Status = !string.IsNullOrWhiteSpace(presText) ? "Playing" : presState,
                    Activity = presText
                });
            }
            return result;
        }
    }
}
