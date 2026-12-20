using System;
using System.Collections.Generic;
using System.IO;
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
    //
    // Every source keeps its own status line, so an empty widget always says why it is
    // empty: not connected, no key yet, the service failed, or nobody is online.
    // The JSON readers are public and pure so `--friends-test` can feed them fake
    // replies and prove all three sources work.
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

            // 1. Discord: live RPC relationships plus the people in the voice call.
            int discordCount = 0;
            bool discordConnected = state.Discord.Connected;
            string discordError = "";
            try
            {
                var dcFriends = await DiscordService.TryGetOnlineFriendsAsync(state).ConfigureAwait(false);
                discordCount = dcFriends.Count;
                combined.AddRange(dcFriends);
            }
            catch (Exception ex) { discordError = ex.GetType().Name; }

            // 2. Steam: the local SteamID64 is found for you; the key comes from Settings.
            int steamCount = 0;
            string steamKey = CredentialStore.Read(FeatureCredentialTargets.SteamApiKey);
            string steamId = state.Settings.SteamId64;
            if (string.IsNullOrWhiteSpace(steamId))
            {
                steamId = TryDetectLocalSteamId64();
                if (!string.IsNullOrWhiteSpace(steamId)) state.Settings.SteamId64 = steamId;
            }
            bool steamConfigured = !string.IsNullOrWhiteSpace(steamKey) && !string.IsNullOrWhiteSpace(steamId);
            string steamError = "";
            if (steamConfigured)
            {
                try
                {
                    var steamFriends = await FetchSteamOnlineFriendsAsync(steamKey.Trim(), steamId.Trim()).ConfigureAwait(false);
                    steamCount = steamFriends.Count;
                    combined.AddRange(steamFriends);
                }
                catch (Exception ex) { steamError = ex.GetType().Name; }
            }

            // 3. Xbox Live (OpenXBL key).
            int xboxCount = 0;
            string xboxKey = CredentialStore.Read(FeatureCredentialTargets.XboxApiKey);
            bool xboxConfigured = !string.IsNullOrWhiteSpace(xboxKey);
            string xboxError = "";
            if (xboxConfigured)
            {
                try
                {
                    var xboxFriends = await FetchXboxOnlineFriendsAsync(xboxKey.Trim()).ConfigureAwait(false);
                    xboxCount = xboxFriends.Count;
                    combined.AddRange(xboxFriends);
                }
                catch (Exception ex) { xboxError = ex.GetType().Name; }
            }

            // Sort: Playing / In Voice first, then Online, then Away; alphabetical within group
            combined.Sort((a, b) =>
            {
                int ra = RankFriend(a), rb = RankFriend(b);
                if (ra != rb) return ra.CompareTo(rb);
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            string discordNote = discordConnected && discordCount == 0
                ? "Discord: Join a voice channel to see peers (API restricts global friends list)."
                : BuildSourceNote("Discord", discordConnected, true, discordCount, discordError);
            string steamNote = BuildSourceNote("Steam", true, steamConfigured, steamCount, steamError);
            string xboxNote = BuildSourceNote("Xbox", true, xboxConfigured, xboxCount, xboxError);

            lock (state.SyncRoot)
            {
                state.OnlineFriends.Friends.Clear();
                state.OnlineFriends.Friends.AddRange(combined);
                state.OnlineFriends.DiscordReady = discordConnected;
                state.OnlineFriends.SteamReady = steamConfigured;
                state.OnlineFriends.XboxReady = xboxConfigured;
                state.OnlineFriends.DiscordNote = discordNote;
                state.OnlineFriends.SteamNote = steamNote;
                state.OnlineFriends.XboxNote = xboxNote;
                state.OnlineFriends.StatusNote = !discordConnected && !steamConfigured && !xboxConfigured
                    ? "No friends source is connected yet. Press Keys to add Steam or Xbox, or open the Discord tab."
                    : combined.Count == 0 ? "No friends online right now"
                    : "";
                state.OnlineFriends.UpdatedMs = ConfigManager.GetTickMs();
                state.OnlineFriends.Loading = false;
            }
            WindowsSystemHooks.RequestUiWake();
        }

        // One plain sentence per source, so a user knows why a list is empty.
        public static string BuildSourceNote(string source, bool connected, bool configured, int count, string error)
        {
            if (!string.IsNullOrWhiteSpace(error))
                return $"{source}: could not be read. Check your key and your internet, then press Refresh.";
            if (!connected)
                return $"{source}: not connected. Open the Discord tab and press Connect.";
            if (!configured)
                return source == "Steam"
                    ? "Steam: add a free Steam Web API key with Keys."
                    : $"{source}: add the free key with Keys.";
            if (count == 0)
                return $"{source}: no friends online right now.";
            return "";
        }

        public static string NoteFor(OnlineFriendsSnapshot snapshot, FriendPlatform platform)
        {
            if (snapshot == null) return "";
            return platform switch
            {
                FriendPlatform.Discord => snapshot.DiscordNote,
                FriendPlatform.Xbox => snapshot.XboxNote,
                _ => snapshot.SteamNote
            };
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

        // ------------------------------------------------------------------
        // Steam
        // ------------------------------------------------------------------
        private static async Task<List<OnlineFriendInfo>> FetchSteamOnlineFriendsAsync(string apiKey, string steamId64)
        {
            string listUrl = $"https://api.steampowered.com/ISteamUser/GetFriendList/v1/?key={Uri.EscapeDataString(apiKey)}&steamid={Uri.EscapeDataString(steamId64)}&relationship=friend";
            using HttpResponseMessage listResp = await Http.GetAsync(listUrl).ConfigureAwait(false);
            if (!listResp.IsSuccessStatusCode)
                throw new InvalidOperationException("Steam friend list rejected the key");
            string listBody = await listResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var ids = ParseSteamFriendIds(listBody);
            if (ids.Count == 0) return new List<OnlineFriendInfo>();

            string sumUrl = $"https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/?key={Uri.EscapeDataString(apiKey)}&steamids={string.Join(",", ids)}";
            using HttpResponseMessage sumResp = await Http.GetAsync(sumUrl).ConfigureAwait(false);
            if (!sumResp.IsSuccessStatusCode)
                throw new InvalidOperationException("Steam player list rejected the key");
            string sumBody = await sumResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ParseSteamPlayers(sumBody);
        }

        public static List<string> ParseSteamFriendIds(string json)
        {
            var ids = new List<string>();
            if (string.IsNullOrWhiteSpace(json)) return ids;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("friendslist", out var fl) &&
                fl.TryGetProperty("friends", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("steamid", out var sid) && sid.ValueKind == JsonValueKind.String)
                    {
                        string s = sid.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) ids.Add(s);
                    }
                    if (ids.Count >= 100) break;
                }
            }
            return ids;
        }

        public static List<OnlineFriendInfo> ParseSteamPlayers(string json)
        {
            var result = new List<OnlineFriendInfo>();
            if (string.IsNullOrWhiteSpace(json)) return result;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("response", out var resp) ||
                !resp.TryGetProperty("players", out var players) || players.ValueKind != JsonValueKind.Array)
                return result;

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
            return result;
        }

        // ------------------------------------------------------------------
        // Xbox
        // ------------------------------------------------------------------
        private static async Task<List<OnlineFriendInfo>> FetchXboxOnlineFriendsAsync(string apiKey)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://xbl.io/api/v2/friends");
            req.Headers.TryAddWithoutValidation("X-Authorization", apiKey);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using HttpResponseMessage resp = await Http.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException("Xbox friend list rejected the key");
            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ParseXboxFriends(body);
        }

        // OpenXBL answers with "people". Other builds use "friends", and presence is
        // sometimes a string and sometimes a bool, so both shapes are read.
        public static List<OnlineFriendInfo> ParseXboxFriends(string json)
        {
            var result = new List<OnlineFriendInfo>();
            if (string.IsNullOrWhiteSpace(json)) return result;
            using var doc = JsonDocument.Parse(json);
            JsonElement people = default;
            if (!doc.RootElement.TryGetProperty("people", out people) &&
                !doc.RootElement.TryGetProperty("friends", out people))
                return result;
            if (people.ValueKind != JsonValueKind.Array) return result;

            foreach (var person in people.EnumerateArray())
            {
                bool online = false;
                string presText = "";
                if (person.TryGetProperty("presenceState", out var ps))
                {
                    if (ps.ValueKind == JsonValueKind.String)
                    {
                        string s = ps.GetString() ?? "";
                        online = !s.Equals("Offline", StringComparison.OrdinalIgnoreCase) && s.Length > 0;
                    }
                    else if (ps.ValueKind == JsonValueKind.True || ps.ValueKind == JsonValueKind.False)
                        online = ps.GetBoolean();
                }
                if (person.TryGetProperty("isOnline", out var onl) &&
                    (onl.ValueKind == JsonValueKind.True || onl.ValueKind == JsonValueKind.False))
                    online |= onl.GetBoolean();
                if (!online) continue;

                presText = person.TryGetProperty("presenceText", out var pt) ? (pt.GetString() ?? "") : "";
                if (presText.Equals("Online", StringComparison.OrdinalIgnoreCase) ||
                    presText.Equals("Home", StringComparison.OrdinalIgnoreCase))
                    presText = "";

                string name = person.TryGetProperty("gamertag", out var gt) ? (gt.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(name) && person.TryGetProperty("displayName", out var dn))
                    name = dn.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;

                string xuid = person.TryGetProperty("xuid", out var xu) ? (xu.GetString() ?? name) : name;
                result.Add(new OnlineFriendInfo
                {
                    Id = "xb-" + xuid,
                    Name = name,
                    Platform = FriendPlatform.Xbox,
                    Status = string.IsNullOrWhiteSpace(presText) ? "Online" : "Playing",
                    Activity = presText
                });
            }
            return result;
        }
    }
}
