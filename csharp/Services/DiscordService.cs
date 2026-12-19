using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // Discord's local RPC endpoint. The user supplies their own Discord
    // application (client ID + optional secret) and authorises this PC once;
    // the resulting access & refresh tokens are kept in Windows Credential Manager
    // and OpenPixel stays permanently connected with silent auto-reconnect.
    public static class DiscordService
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<string, TaskCompletionSource<JsonElement>> Pending = new();
        private static readonly HttpClient Http = ResilientHttp.Create(TimeSpan.FromSeconds(20));
        private static NamedPipeClientStream _pipe;
        private static Stream _stream;
        private static CancellationTokenSource _cts;
        private static TaskCompletionSource<bool> _ready;
        private static GlobalAppState _state;
        private static bool _running;
        private static bool _authorizing;
        private static int _nonce;
        private static string _subscribedChannelId = "";

        // Test seams: never set by the running app. They let the headless suite
        // exercise the real IPC frames against a private fake pipe.
        internal static string TokenOverrideForTest;
        internal static string PipeNameOverrideForTest;
        private static readonly Dictionary<string, string> GuildNames = new();

        public static bool IsRunning => _running;

        public static void AutoConnectIfConfigured(GlobalAppState state)
        {
            if (state == null || _running) return;
            if (!state.Settings.DiscordAutoConnect) return;
            if (string.IsNullOrWhiteSpace(state.Settings.DiscordClientId)) return;
            // Only auto-connect silently if the user has already authorized at least once
            string cached = TokenOverrideForTest ?? CredentialStore.Read(FeatureCredentialTargets.DiscordToken);
            string refresh = CredentialStore.Read(FeatureCredentialTargets.DiscordRefreshToken);
            if (string.IsNullOrWhiteSpace(cached) && string.IsNullOrWhiteSpace(refresh)) return;
            ConnectInternal(state, userInitiated: false);
        }

        public static void Connect(GlobalAppState state)
        {
            if (state == null) return;
            if (_running)
            {
                Disconnect(state);
                return;
            }
            if (string.IsNullOrWhiteSpace(state.Settings.DiscordClientId))
            {
                lock (state.SyncRoot) state.Discord.Error = "Set your Discord application Client ID first.";
                WindowsSystemHooks.RequestUiWake();
                return;
            }
            state.Settings.DiscordAutoConnect = true;
            ConfigManager.SaveAtomic(state);
            ConnectInternal(state, userInitiated: true);
        }

        private static void ConnectInternal(GlobalAppState state, bool userInitiated)
        {
            _state = state;
            _running = true;
            _authorizing = false;
            _subscribedChannelId = "";
            lock (state.SyncRoot)
            {
                state.Discord.Connecting = true;
                state.Discord.Connected = false;
                state.Discord.Authenticated = false;
                state.Discord.InVoice = false;
                state.Discord.Error = "";
                state.Discord.Members.Clear();
            }
            WindowsSystemHooks.RequestUiWake();
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => RunSupervisorAsync(state, userInitiated, _cts.Token));
        }

        public static void Disconnect(GlobalAppState state, bool disableAutoConnect = true)
        {
            if (disableAutoConnect && state != null)
            {
                state.Settings.DiscordAutoConnect = false;
                ConfigManager.SaveAtomic(state);
            }
            try { _cts?.Cancel(); } catch { }
            ClosePipeOnly();
            _running = false;
            _subscribedChannelId = "";
            if (state != null)
            {
                lock (state.SyncRoot)
                {
                    state.Discord.Connecting = false;
                    state.Discord.Connected = false;
                    state.Discord.Authenticated = false;
                    state.Discord.InVoice = false;
                    state.Discord.ChannelId = "";
                    state.Discord.ChannelName = "";
                    state.Discord.GuildId = "";
                    state.Discord.GuildName = "";
                    state.Discord.CallStartedMs = 0;
                    state.Discord.Members.Clear();
                    state.Discord.VoiceChannels.Clear();
                    state.Discord.Error = "";
                }
                WindowsSystemHooks.RequestUiWake();
            }
        }

        private static void ClosePipeOnly()
        {
            try { SendClose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
            _stream = null;
            lock (Pending)
            {
                foreach (var tcs in Pending.Values) tcs.TrySetException(new InvalidOperationException("Disconnected."));
                Pending.Clear();
            }
        }

        public static void ToggleMute(GlobalAppState state)
        {
            if (state == null) return;
            bool mute = !state.Discord.SelfMute;
            _ = SetVoiceSettingsAsync(state, mute, state.Discord.SelfDeaf);
        }

        public static void ToggleDeafen(GlobalAppState state)
        {
            if (state == null) return;
            bool deaf = !state.Discord.SelfDeaf;
            _ = SetVoiceSettingsAsync(state, state.Discord.SelfMute, deaf);
        }

        public static void TogglePushToTalk(GlobalAppState state)
        {
            if (state == null) return;
            bool nextPtt = !state.Discord.PushToTalk;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SET_VOICE_SETTINGS", new
                    {
                        mode = new { type = nextPtt ? "PUSH_TO_TALK" : "VOICE_ACTIVITY" }
                    }, 6000).ConfigureAwait(false);
                    lock (state.SyncRoot) state.Discord.PushToTalk = nextPtt;
                    WindowsSystemHooks.RequestUiWake();
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void AdjustOutputVolume(GlobalAppState state, float delta)
        {
            if (state == null) return;
            float next = Math.Clamp(state.Discord.OutputVolume + delta, 0.0f, 200.0f);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SET_VOICE_SETTINGS", new { output = new { volume = next } }, 6000).ConfigureAwait(false);
                    lock (state.SyncRoot) state.Discord.OutputVolume = next;
                    WindowsSystemHooks.RequestUiWake();
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void AdjustInputVolume(GlobalAppState state, float delta)
        {
            if (state == null) return;
            float next = Math.Clamp(state.Discord.InputVolume + delta, 0.0f, 100.0f);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SET_VOICE_SETTINGS", new { input = new { volume = next } }, 6000).ConfigureAwait(false);
                    lock (state.SyncRoot) state.Discord.InputVolume = next;
                    WindowsSystemHooks.RequestUiWake();
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void LeaveVoiceChannel(GlobalAppState state)
        {
            if (state == null) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SELECT_VOICE_CHANNEL", new { channel_id = (string)null }, 8000).ConfigureAwait(false);
                    await RefreshVoiceAsync(state).ConfigureAwait(false);
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void JoinVoiceChannel(GlobalAppState state, string channelId)
        {
            if (state == null || string.IsNullOrWhiteSpace(channelId)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SELECT_VOICE_CHANNEL", new { channel_id = channelId, force = true }, 8000).ConfigureAwait(false);
                    lock (state.SyncRoot) state.Discord.ShowChannelSwitcher = false;
                    await RefreshVoiceAsync(state).ConfigureAwait(false);
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void ToggleNoiseSuppression(GlobalAppState state)
        {
            if (state == null) return;
            bool next = !state.Discord.NoiseSuppression;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SET_VOICE_SETTINGS", new { noise_suppression = next }, 6000).ConfigureAwait(false);
                    lock (state.SyncRoot) state.Discord.NoiseSuppression = next;
                    WindowsSystemHooks.RequestUiWake();
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void ToggleMemberLocalMute(GlobalAppState state, string userId)
        {
            if (state == null || string.IsNullOrWhiteSpace(userId)) return;
            bool nextMute;
            float curVol;
            lock (state.SyncRoot)
            {
                var m = state.Discord.Members.Find(x => string.Equals(x.Id, userId, StringComparison.Ordinal));
                if (m == null) return;
                nextMute = !m.LocalMute;
                curVol = m.LocalVolume;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SET_USER_VOICE_SETTINGS", new { user_id = userId, mute = nextMute, volume = curVol }, 6000).ConfigureAwait(false);
                    lock (state.SyncRoot)
                    {
                        var m = state.Discord.Members.Find(x => string.Equals(x.Id, userId, StringComparison.Ordinal));
                        if (m != null) m.LocalMute = nextMute;
                    }
                    WindowsSystemHooks.RequestUiWake();
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        public static void AdjustMemberVolume(GlobalAppState state, string userId, float delta)
        {
            if (state == null || string.IsNullOrWhiteSpace(userId)) return;
            float nextVol;
            bool curMute;
            lock (state.SyncRoot)
            {
                var m = state.Discord.Members.Find(x => string.Equals(x.Id, userId, StringComparison.Ordinal));
                if (m == null) return;
                nextVol = Math.Clamp(m.LocalVolume + delta, 0.0f, 200.0f);
                curMute = m.LocalMute;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await RequestAsync("SET_USER_VOICE_SETTINGS", new { user_id = userId, mute = curMute, volume = nextVol }, 6000).ConfigureAwait(false);
                    lock (state.SyncRoot)
                    {
                        var m = state.Discord.Members.Find(x => string.Equals(x.Id, userId, StringComparison.Ordinal));
                        if (m != null) m.LocalVolume = nextVol;
                    }
                    WindowsSystemHooks.RequestUiWake();
                }
                catch (Exception ex) { SetError(state, ex.Message); }
            });
        }

        private static async Task SetVoiceSettingsAsync(GlobalAppState state, bool mute, bool deaf)
        {
            try
            {
                await RequestAsync("SET_VOICE_SETTINGS", new { mute, deaf }).ConfigureAwait(false);
                lock (state.SyncRoot)
                {
                    state.Discord.SelfMute = mute;
                    state.Discord.SelfDeaf = deaf;
                }
                WindowsSystemHooks.RequestUiWake();
            }
            catch (Exception ex)
            {
                SetError(state, ex.Message);
            }
        }

        // Permanent connection supervisor: stays connected for the entire lifetime of the session
        // and silently reconnects if Discord restarts or launches later.
        private static async Task RunSupervisorAsync(GlobalAppState state, bool userInitiated, CancellationToken token)
        {
            bool allowPrompt = userInitiated;
            bool isTestPipe = !string.IsNullOrWhiteSpace(PipeNameOverrideForTest);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool connectedOnce = await RunSessionOnceAsync(state, allowPrompt, token).ConfigureAwait(false);
                    allowPrompt = false; // Never pop up Discord authorization repeatedly in background retries

                    if (token.IsCancellationRequested || isTestPipe || !state.Settings.DiscordAutoConnect)
                        break;

                    // Wait silently before reconnecting (e.g. if Discord desktop was closed or restarting)
                    int delayMs = connectedOnce ? 5000 : 10000;
                    try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
                    catch { break; }
                }
            }
            finally
            {
                ClosePipeOnly();
                _running = false;
                if (state != null)
                {
                    lock (state.SyncRoot)
                    {
                        state.Discord.Connecting = false;
                        state.Discord.Connected = false;
                        state.Discord.Authenticated = false;
                    }
                }
                WindowsSystemHooks.RequestUiWake();
            }
        }

        private static async Task<bool> RunSessionOnceAsync(GlobalAppState state, bool allowInteractiveAuth, CancellationToken token)
        {
            bool reachedConnected = false;
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                if (!await OpenPipeAsync().ConfigureAwait(false))
                {
                    if (allowInteractiveAuth)
                        SetError(state, "Discord desktop is not running (or local RPC is disabled).");
                    return false;
                }

                _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task readTask = Task.Run(() => ReadLoopAsync(sessionCts.Token));

                await SendFrameAsync(0, new { v = 1, client_id = state.Settings.DiscordClientId }).ConfigureAwait(false);
                Task<bool> readyTask = _ready.Task;
                Task completed = await Task.WhenAny(readyTask, Task.Delay(8000, token)).ConfigureAwait(false);
                if (completed != readyTask || !await readyTask.ConfigureAwait(false))
                    throw new InvalidOperationException("Discord did not answer. Is the desktop app signed in?");

                await AuthenticateAsync(state, allowInteractiveAuth).ConfigureAwait(false);
                lock (state.SyncRoot) state.Discord.Authenticated = true;

                await TryLoadGuildsAsync(state).ConfigureAwait(false);
                await RefreshVoiceSettingsAsync(state).ConfigureAwait(false);
                await RefreshVoiceAsync(state).ConfigureAwait(false);

                // Subscribe to real-time voice channel switch events so updates are instant
                try { await RequestAsync("SUBSCRIBE", null, 4000, evtName: "VOICE_CHANNEL_SELECT").ConfigureAwait(false); } catch { }

                lock (state.SyncRoot)
                {
                    state.Discord.Connected = true;
                    state.Discord.Connecting = false;
                    state.Discord.Error = "";
                    state.Discord.UpdatedMs = ConfigManager.GetTickMs();
                }
                reachedConnected = true;
                WindowsSystemHooks.RequestUiWake();

                // Stay alive until EITHER the pipe closes (readTask ends) OR cancellation is requested.
                Task pollTask = PollVoiceAsync(state, sessionCts.Token);
                await Task.WhenAny(readTask, pollTask).ConfigureAwait(false);
                sessionCts.Cancel();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && allowInteractiveAuth)
                    SetError(state, Friendly(ex));
            }
            finally
            {
                sessionCts.Cancel();
                ClosePipeOnly();
                _subscribedChannelId = "";
                if (state != null)
                {
                    lock (state.SyncRoot)
                    {
                        state.Discord.Connecting = false;
                        state.Discord.Connected = false;
                        state.Discord.Authenticated = false;
                    }
                }
                WindowsSystemHooks.RequestUiWake();
            }
            return reachedConnected;
        }

        private static async Task<bool> OpenPipeAsync()
        {
            if (!string.IsNullOrWhiteSpace(PipeNameOverrideForTest))
            {
                var testPipe = new NamedPipeClientStream(".", PipeNameOverrideForTest, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await testPipe.ConnectAsync(1000).ConfigureAwait(false);
                    if (testPipe.IsConnected)
                    {
                        _pipe = testPipe;
                        _stream = testPipe;
                        return true;
                    }
                }
                catch { }
                try { testPipe.Dispose(); } catch { }
                return false;
            }

            for (int i = 0; i < 10; i++)
            {
                var pipe = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(250).ConfigureAwait(false);
                    if (pipe.IsConnected)
                    {
                        _pipe = pipe;
                        _stream = pipe;
                        return true;
                    }
                }
                catch { }
                try { pipe.Dispose(); } catch { }
            }
            return false;
        }

        // Bumped when the requested Discord scopes change, so an old token that
        // cannot read friends asks once for permission again instead of staying
        // silently empty.
        public const int ScopeVersion = 2;

        private static async Task AuthenticateAsync(GlobalAppState state, bool allowInteractiveAuth)
        {
            if (TokenOverrideForTest == null && state.Settings.DiscordScopeVersion < ScopeVersion)
            {
                // The saved token was made without the friends scope.
                CredentialStore.Delete(FeatureCredentialTargets.DiscordToken);
                CredentialStore.Delete(FeatureCredentialTargets.DiscordRefreshToken);
            }
            string cached = TokenOverrideForTest ?? CredentialStore.Read(FeatureCredentialTargets.DiscordToken);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                // Only an explicit rejection from Discord means the token is bad. A
                // timeout or dropped pipe propagates so the supervisor retries with
                // the saved token instead of throwing away a working login.
                try
                {
                    await RequestAsync("AUTHENTICATE", new { access_token = cached }, 12000).ConfigureAwait(false);
                    return;
                }
                catch (DiscordRpcException) { }

                // Try refreshing via saved refresh_token before ever asking user to re-authorize.
                // A network failure here also propagates (keeping the tokens for the next retry).
                string secretForRefresh = CredentialStore.Read(FeatureCredentialTargets.DiscordClientSecret);
                string refreshToken = CredentialStore.Read(FeatureCredentialTargets.DiscordRefreshToken);
                if (!string.IsNullOrWhiteSpace(secretForRefresh) && !string.IsNullOrWhiteSpace(refreshToken))
                {
                    var refreshed = await RefreshAccessTokenAsync(state.Settings.DiscordClientId, secretForRefresh, refreshToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(refreshed.AccessToken))
                    {
                        // Discord rotates the refresh token, so keep the new pair before anything else can fail.
                        if (TokenOverrideForTest == null)
                        {
                            CredentialStore.Save(FeatureCredentialTargets.DiscordToken, refreshed.AccessToken);
                            if (!string.IsNullOrWhiteSpace(refreshed.RefreshToken))
                                CredentialStore.Save(FeatureCredentialTargets.DiscordRefreshToken, refreshed.RefreshToken);
                        }
                        await RequestAsync("AUTHENTICATE", new { access_token = refreshed.AccessToken }, 12000).ConfigureAwait(false);
                        return;
                    }
                }
                if (TokenOverrideForTest == null)
                    CredentialStore.Delete(FeatureCredentialTargets.DiscordToken);
            }

            if (!allowInteractiveAuth)
                throw new InvalidOperationException("Discord session expired. Click Connect once to re-authorize.");

            _authorizing = true;
            SetStatus(state, "Approve OpenPixel in the Discord window…");
            JsonElement auth = await RequestAsync("AUTHORIZE", new
            {
                client_id = state.Settings.DiscordClientId,
                // relationships.read is what lets the friends widget read your
                // online friends. Without it Discord answers with an error and the
                // widget stayed empty.
                scopes = new[] { "rpc", "rpc.voice.read", "rpc.voice.write", "guilds", "relationships.read" }
            }, 180000).ConfigureAwait(false);
            _authorizing = false;

            if (!auth.TryGetProperty("data", out JsonElement data) ||
                !data.TryGetProperty("code", out JsonElement codeEl))
                throw new InvalidOperationException("Discord did not return an authorization code.");
            string code = codeEl.GetString() ?? "";
            if (code.Length == 0) throw new InvalidOperationException("Discord authorization was cancelled.");

            string token = code;
            string newRefresh = "";
            string secret = CredentialStore.Read(FeatureCredentialTargets.DiscordClientSecret);
            if (!string.IsNullOrWhiteSpace(secret))
            {
                var exchanged = await ExchangeCodeAsync(state.Settings.DiscordClientId, secret, code).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(exchanged.AccessToken))
                {
                    token = exchanged.AccessToken;
                    newRefresh = exchanged.RefreshToken;
                }
            }
            await RequestAsync("AUTHENTICATE", new { access_token = token }, 12000).ConfigureAwait(false);
            if (TokenOverrideForTest == null)
            {
                CredentialStore.Save(FeatureCredentialTargets.DiscordToken, token);
                if (!string.IsNullOrWhiteSpace(newRefresh))
                    CredentialStore.Save(FeatureCredentialTargets.DiscordRefreshToken, newRefresh);
                state.Settings.DiscordScopeVersion = ScopeVersion;
                try { ConfigManager.SaveAtomic(state); } catch { }
            }
        }

        private static async Task<(string AccessToken, string RefreshToken)> ExchangeCodeAsync(string clientId, string secret, string code)
        {
            try
            {
                return await PostTokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["client_secret"] = secret,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = "http://localhost"
                }).ConfigureAwait(false);
            }
            catch { return ("", ""); }
        }

        // Network failures propagate: the caller must not treat them as a rejected refresh token.
        private static Task<(string AccessToken, string RefreshToken)> RefreshAccessTokenAsync(string clientId, string secret, string refreshToken) =>
            PostTokenAsync(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = secret,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            });

        // Empty result = Discord rejected the request (4xx). Network errors and 5xx throw.
        private static async Task<(string AccessToken, string RefreshToken)> PostTokenAsync(Dictionary<string, string> form)
        {
            using HttpResponseMessage response = await ResilientHttp.SendAsync(Http, () => new HttpRequestMessage(HttpMethod.Post, "https://discord.com/api/oauth2/token")
            {
                Content = new FormUrlEncodedContent(form)
            }).ConfigureAwait(false);
            if ((int)response.StatusCode >= 500)
                throw new HttpRequestException("Discord token server returned HTTP " + (int)response.StatusCode + ".");
            if (!response.IsSuccessStatusCode) return ("", "");
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(body);
            string at = doc.RootElement.TryGetProperty("access_token", out JsonElement token) ? token.GetString() ?? "" : "";
            string rt = doc.RootElement.TryGetProperty("refresh_token", out JsonElement rtok) ? rtok.GetString() ?? "" : "";
            return (at, rt);
        }

        private static async Task PollVoiceAsync(GlobalAppState state, CancellationToken token)
        {
            while (!token.IsCancellationRequested && _stream != null)
            {
                try { await Task.Delay(5000, token).ConfigureAwait(false); } catch { return; }
                if (token.IsCancellationRequested || _stream == null) return;
                await RefreshVoiceAsync(state).ConfigureAwait(false);
                await RefreshVoiceSettingsAsync(state).ConfigureAwait(false);
            }
        }

        private static async Task RefreshVoiceSettingsAsync(GlobalAppState state)
        {
            try
            {
                JsonElement root = await RequestAsync("GET_VOICE_SETTINGS", null, 5000).ConfigureAwait(false);
                if (!root.TryGetProperty("data", out JsonElement data)) return;
                bool mute = data.TryGetProperty("mute", out JsonElement m) && m.ValueKind == JsonValueKind.True;
                bool deaf = data.TryGetProperty("deaf", out JsonElement d) && d.ValueKind == JsonValueKind.True;
                bool ptt = data.TryGetProperty("mode", out JsonElement mode) &&
                           mode.TryGetProperty("type", out JsonElement mt) &&
                           string.Equals(mt.GetString(), "PUSH_TO_TALK", StringComparison.OrdinalIgnoreCase);
                float outVol = state.Discord.OutputVolume;
                if (data.TryGetProperty("output", out JsonElement outEl) &&
                    outEl.TryGetProperty("volume", out JsonElement ov) && ov.TryGetSingle(out float ovf))
                    outVol = ovf;
                float inVol = state.Discord.InputVolume;
                if (data.TryGetProperty("input", out JsonElement inEl) &&
                    inEl.TryGetProperty("volume", out JsonElement iv) && iv.TryGetSingle(out float ivf))
                    inVol = ivf;

                lock (state.SyncRoot)
                {
                    state.Discord.SelfMute = mute;
                    state.Discord.SelfDeaf = deaf;
                    state.Discord.PushToTalk = ptt;
                    state.Discord.OutputVolume = outVol;
                    state.Discord.InputVolume = inVol;
                }
                WindowsSystemHooks.RequestUiWake();
            }
            catch { }
        }

        private static async Task TryLoadGuildsAsync(GlobalAppState state)
        {
            try
            {
                JsonElement root = await RequestAsync("GET_GUILDS", null, 5000).ConfigureAwait(false);
                if (!root.TryGetProperty("data", out JsonElement data)) return;
                JsonElement guildsEl = data.ValueKind == JsonValueKind.Array
                    ? data
                    : (data.TryGetProperty("guilds", out JsonElement gArr) && gArr.ValueKind == JsonValueKind.Array ? gArr : default);
                if (guildsEl.ValueKind != JsonValueKind.Array) return;
                GuildNames.Clear();
                string firstGuildId = "";
                foreach (JsonElement guild in guildsEl.EnumerateArray())
                {
                    if (guild.TryGetProperty("id", out JsonElement id) && guild.TryGetProperty("name", out JsonElement name))
                    {
                        string gid = id.GetString() ?? "";
                        GuildNames[gid] = name.GetString() ?? "";
                        if (string.IsNullOrEmpty(firstGuildId)) firstGuildId = gid;
                    }
                }
                if (!string.IsNullOrEmpty(firstGuildId))
                    await TryLoadVoiceChannelsForGuildAsync(state, firstGuildId).ConfigureAwait(false);
            }
            catch { }
        }

        private static async Task TryLoadVoiceChannelsForGuildAsync(GlobalAppState state, string guildId)
        {
            if (string.IsNullOrWhiteSpace(guildId)) return;
            try
            {
                JsonElement root = await RequestAsync("GET_CHANNELS", new { guild_id = guildId }, 5000).ConfigureAwait(false);
                if (!root.TryGetProperty("data", out JsonElement data)) return;
                JsonElement chArr = data.ValueKind == JsonValueKind.Array
                    ? data
                    : (data.TryGetProperty("channels", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array ? cEl : default);
                if (chArr.ValueKind != JsonValueKind.Array) return;
                string gName = GuildNames.TryGetValue(guildId, out string gn) ? gn : "";
                var list = new List<DiscordVoiceChannelInfo>();
                foreach (JsonElement ch in chArr.EnumerateArray())
                {
                    int type = ch.TryGetProperty("type", out JsonElement t) && t.TryGetInt32(out int tv) ? tv : -1;
                    if (type != 2) continue; // 2 = GUILD_VOICE
                    string id = ch.TryGetProperty("id", out JsonElement cid) ? cid.GetString() ?? "" : "";
                    string name = ch.TryGetProperty("name", out JsonElement cname) ? cname.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        list.Add(new DiscordVoiceChannelInfo { Id = id, Name = name, GuildId = guildId, GuildName = gName });
                    if (list.Count >= 6) break;
                }
                lock (state.SyncRoot)
                {
                    state.Discord.VoiceChannels.Clear();
                    state.Discord.VoiceChannels.AddRange(list);
                }
            }
            catch { }
        }

        private static async Task RefreshVoiceAsync(GlobalAppState state)
        {
            try
            {
                JsonElement root = await RequestAsync("GET_SELECTED_VOICE_CHANNEL", null, 8000).ConfigureAwait(false);
                if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind == JsonValueKind.Null)
                {
                    lock (state.SyncRoot)
                    {
                        state.Discord.InVoice = false;
                        state.Discord.ChannelId = "";
                        state.Discord.ChannelName = "";
                        state.Discord.GuildId = "";
                        state.Discord.GuildName = "";
                        state.Discord.CallStartedMs = 0;
                        state.Discord.Members.Clear();
                    }
                    _subscribedChannelId = "";
                    WindowsSystemHooks.RequestUiWake();
                    return;
                }

                string channelId = data.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() ?? "" : "";
                string channel = data.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() ?? "" : "Voice";
                string guildId = data.TryGetProperty("guild_id", out JsonElement gid) ? gid.GetString() ?? "" : "";
                string guildName = GuildNames.TryGetValue(guildId, out string gn) ? gn : "";

                var members = new List<DiscordMemberInfo>();
                if (data.TryGetProperty("voice_states", out JsonElement states) && states.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement vs in states.EnumerateArray())
                    {
                        string display = "Member";
                        string userId = "";
                        if (vs.TryGetProperty("user", out JsonElement user))
                        {
                            if (user.TryGetProperty("global_name", out JsonElement global) && global.ValueKind == JsonValueKind.String)
                                display = global.GetString() ?? display;
                            else if (user.TryGetProperty("username", out JsonElement username))
                                display = username.GetString() ?? display;
                            if (user.TryGetProperty("id", out JsonElement uid)) userId = uid.GetString() ?? "";
                        }
                        if (vs.TryGetProperty("nick", out JsonElement nick) && nick.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(nick.GetString()))
                            display = nick.GetString();
                        members.Add(new DiscordMemberInfo
                        {
                            Id = userId,
                            Name = display,
                            AvatarUrl = userId,
                            Muted = vs.TryGetProperty("mute", out JsonElement m) && m.ValueKind == JsonValueKind.True,
                            Deafened = vs.TryGetProperty("deaf", out JsonElement d) && d.ValueKind == JsonValueKind.True,
                            SelfMute = vs.TryGetProperty("self_mute", out JsonElement sm) && sm.ValueKind == JsonValueKind.True,
                            SelfDeaf = vs.TryGetProperty("self_deaf", out JsonElement sd) && sd.ValueKind == JsonValueKind.True
                        });
                    }
                }

                bool switchedGuild = !string.IsNullOrEmpty(guildId) && guildId != state.Discord.GuildId;
                lock (state.SyncRoot)
                {
                    bool wasInVoice = state.Discord.InVoice && state.Discord.ChannelId == channelId;
                    state.Discord.InVoice = true;
                    state.Discord.ChannelId = channelId;
                    state.Discord.ChannelName = channel;
                    state.Discord.GuildId = guildId;
                    state.Discord.GuildName = guildName;
                    if (!wasInVoice || state.Discord.CallStartedMs <= 0)
                        state.Discord.CallStartedMs = ConfigManager.GetTickMs();
                    state.Discord.Members.Clear();
                    state.Discord.Members.AddRange(members);
                    state.Discord.UpdatedMs = ConfigManager.GetTickMs();
                }

                if (!string.IsNullOrEmpty(channelId) && channelId != _subscribedChannelId)
                {
                    _subscribedChannelId = channelId;
                    try
                    {
                        await RequestAsync("SUBSCRIBE", new { channel_id = channelId }, 3000, evtName: "SPEAKING_START").ConfigureAwait(false);
                        await RequestAsync("SUBSCRIBE", new { channel_id = channelId }, 3000, evtName: "SPEAKING_STOP").ConfigureAwait(false);
                    }
                    catch { }
                }
                if (switchedGuild)
                    _ = TryLoadVoiceChannelsForGuildAsync(state, guildId);

                WindowsSystemHooks.RequestUiWake();
            }
            catch (Exception ex)
            {
                SetError(state, ex.Message);
            }
        }

        // Returns online Discord friends via RPC GET_RELATIONSHIPS (if available) plus active voice peers.
        public static async Task<List<OnlineFriendInfo>> TryGetOnlineFriendsAsync(GlobalAppState state)
        {
            var result = new List<OnlineFriendInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Live voice channel peers are always available when in a call
            if (state != null)
            {
                lock (state.SyncRoot)
                {
                    if (state.Discord.Connected && state.Discord.InVoice)
                    {
                        foreach (var m in state.Discord.Members)
                        {
                            if (string.IsNullOrWhiteSpace(m.Name) || !seen.Add(m.Name)) continue;
                            result.Add(new OnlineFriendInfo
                            {
                                Id = "dc-" + (string.IsNullOrEmpty(m.Id) ? m.Name : m.Id),
                                Name = m.Name,
                                Platform = FriendPlatform.Discord,
                                Status = m.Speaking ? "Speaking" : "In Voice",
                                Activity = string.IsNullOrWhiteSpace(state.Discord.ChannelName) ? "Voice channel" : "#" + state.Discord.ChannelName
                            });
                        }
                    }
                }
            }

            // 2. Try RPC GET_RELATIONSHIPS when connected (returns online/idle/dnd friends if scope permits)
            if (_stream != null && state != null && state.Discord.Connected)
            {
                try
                {
                    JsonElement root = await RequestAsync("GET_RELATIONSHIPS", null, 4000).ConfigureAwait(false);
                    foreach (var f in ParseRelationships(root))
                    {
                        if (seen.Add(f.Name)) result.Add(f);
                    }
                }
                catch { }
            }
            return result;
        }

        // GET_RELATIONSHIPS reply to online friends. Public and pure so
        // `--friends-test` can prove the Discord source fills the widget.
        public static List<OnlineFriendInfo> ParseRelationships(JsonElement root)
        {
            var result = new List<OnlineFriendInfo>();
            if (root.ValueKind != JsonValueKind.Object) return result;
            if (!root.TryGetProperty("data", out JsonElement data) ||
                !data.TryGetProperty("relationships", out JsonElement rels) ||
                rels.ValueKind != JsonValueKind.Array)
                return result;

            foreach (JsonElement rel in rels.EnumerateArray())
            {
                int rType = rel.TryGetProperty("type", out JsonElement rt) && rt.TryGetInt32(out int rv) ? rv : 0;
                if (rType != 1) continue; // 1 = FRIEND
                string presenceStatus = "";
                string activityName = "";
                if (rel.TryGetProperty("presence", out JsonElement pres))
                {
                    presenceStatus = pres.TryGetProperty("status", out JsonElement st) ? (st.GetString() ?? "") : "";
                    if (pres.TryGetProperty("activity", out JsonElement act) && act.ValueKind == JsonValueKind.Object)
                        activityName = act.TryGetProperty("name", out JsonElement an) ? (an.GetString() ?? "") : "";
                }
                if (string.IsNullOrEmpty(presenceStatus) ||
                    presenceStatus.Equals("offline", StringComparison.OrdinalIgnoreCase) ||
                    presenceStatus.Equals("invisible", StringComparison.OrdinalIgnoreCase))
                    continue;

                string name = "";
                string uid = "";
                if (rel.TryGetProperty("user", out JsonElement user))
                {
                    uid = user.TryGetProperty("id", out JsonElement idEl) ? (idEl.GetString() ?? "") : "";
                    if (user.TryGetProperty("global_name", out JsonElement gn) && gn.ValueKind == JsonValueKind.String)
                        name = gn.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(name) && user.TryGetProperty("username", out JsonElement un))
                        name = un.GetString() ?? "";
                }
                if (string.IsNullOrWhiteSpace(name)) continue;

                result.Add(new OnlineFriendInfo
                {
                    Id = "dc-" + (string.IsNullOrEmpty(uid) ? name : uid),
                    Name = name,
                    Platform = FriendPlatform.Discord,
                    Status = presenceStatus.Equals("idle", StringComparison.OrdinalIgnoreCase) ? "Away"
                           : presenceStatus.Equals("dnd", StringComparison.OrdinalIgnoreCase) ? "Busy"
                           : (string.IsNullOrEmpty(activityName) ? "Online" : "Playing"),
                    Activity = activityName
                });
            }
            return result;
        }

        private static async Task ReadLoopAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested && _stream != null)
                {
                    byte[] header = new byte[8];
                    await _stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                    int opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                    int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                    if (length <= 0 || length > 4 * 1024 * 1024) continue;
                    byte[] payload = new byte[length];
                    await _stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);

                    if (opcode == 3)
                    {
                        await SendFrameAsync(4, JsonSerializer.Deserialize<JsonElement>(payload)).ConfigureAwait(false);
                        continue;
                    }
                    if (opcode == 2)
                    {
                        break;
                    }
                    if (opcode != 1) continue;

                    using JsonDocument doc = JsonDocument.Parse(payload);
                    JsonElement root = doc.RootElement.Clone();
                    string nonce = root.TryGetProperty("nonce", out JsonElement n) ? n.ToString() : "";
                    if (nonce.Length > 0)
                    {
                        TaskCompletionSource<JsonElement> tcs;
                        lock (Pending)
                        {
                            Pending.TryGetValue(nonce, out tcs);
                            if (tcs != null) Pending.Remove(nonce);
                        }
                        if (tcs != null)
                        {
                            if (root.TryGetProperty("evt", out JsonElement evt) && evt.ValueKind == JsonValueKind.String &&
                                evt.GetString() == "ERROR")
                                tcs.TrySetException(new DiscordRpcException(ReadErrorMessage(root)));
                            else
                                tcs.TrySetResult(root);
                            continue;
                        }
                    }

                    string eventName = root.TryGetProperty("evt", out JsonElement evtEl) && evtEl.ValueKind == JsonValueKind.String
                        ? evtEl.GetString() ?? "" : "";
                    if (eventName == "READY")
                    {
                        _ready?.TrySetResult(true);
                    }
                    else if (eventName == "VOICE_CHANNEL_SELECT" || eventName.StartsWith("VOICE_STATE_", StringComparison.Ordinal))
                    {
                        if (_state != null) _ = RefreshVoiceAsync(_state);
                    }
                    else if ((eventName == "SPEAKING_START" || eventName == "SPEAKING_STOP") && _state != null)
                    {
                        if (root.TryGetProperty("data", out JsonElement sd) && sd.TryGetProperty("user_id", out JsonElement uidEl))
                        {
                            string uid = uidEl.GetString() ?? "";
                            bool speaking = eventName == "SPEAKING_START";
                            lock (_state.SyncRoot)
                            {
                                foreach (var m in _state.Discord.Members)
                                {
                                    if (m.Id == uid || m.AvatarUrl == uid) m.Speaking = speaking;
                                }
                            }
                            WindowsSystemHooks.RequestUiWake();
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _ready?.TrySetResult(false);
                lock (Pending)
                {
                    foreach (var tcs in Pending.Values) tcs.TrySetException(ex);
                    Pending.Clear();
                }
            }
        }

        private static string ReadErrorMessage(JsonElement root)
        {
            if (root.TryGetProperty("data", out JsonElement data))
            {
                if (data.TryGetProperty("message", out JsonElement msg)) return msg.GetString() ?? "Discord request failed.";
                if (data.TryGetProperty("code", out JsonElement code)) return "Discord error " + code;
            }
            return "Discord request failed.";
        }

        private static async Task<JsonElement> RequestAsync(string command, object args, int timeoutMs = 10000, string evtName = null)
        {
            if (_stream == null) throw new InvalidOperationException("Discord is not connected.");
            string nonce = Interlocked.Increment(ref _nonce).ToString();
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Pending) Pending[nonce] = tcs;

            object frame;
            if (!string.IsNullOrEmpty(evtName))
            {
                frame = args == null
                    ? new { cmd = command, evt = evtName, nonce }
                    : new { cmd = command, evt = evtName, args, nonce };
            }
            else
            {
                frame = args == null
                    ? new { cmd = command, nonce }
                    : new { cmd = command, args, nonce };
            }
            await SendFrameAsync(1, frame).ConfigureAwait(false);

            Task done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != tcs.Task)
            {
                lock (Pending) Pending.Remove(nonce);
                throw new InvalidOperationException("Discord did not respond to " + command + ".");
            }
            return await tcs.Task.ConfigureAwait(false);
        }

        private static async Task SendFrameAsync(int opcode, object payload)
        {
            Stream stream = _stream;
            if (stream == null) throw new InvalidOperationException("Discord is not connected.");
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
            byte[] frame = new byte[8 + json.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), json.Length);
            Buffer.BlockCopy(json, 0, frame, 8, json.Length);
            lock (Gate)
            {
                stream.Write(frame, 0, frame.Length);
                stream.Flush();
            }
            await Task.CompletedTask;
        }

        private static void SendClose()
        {
            try
            {
                if (_stream == null) return;
                byte[] frame = new byte[8];
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), 2);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), 0);
                lock (Gate)
                {
                    _stream.Write(frame, 0, frame.Length);
                    _stream.Flush();
                }
            }
            catch { }
        }

        // One plain sentence with the fix, so the user never reads a raw error.
        public static string PlainError(string raw)
        {
            string e = (raw ?? "").Trim();
            if (e.Length == 0) return "";
            if (e.Contains("not running", StringComparison.OrdinalIgnoreCase))
                return "Discord is not open on this PC. Open the Discord app, then press Connect again.";
            if (e.Contains("expired", StringComparison.OrdinalIgnoreCase))
                return "Discord needs your permission again. Press Connect, then press Authorize in the Discord window.";
            if (e.Contains("did not answer", StringComparison.OrdinalIgnoreCase))
                return "Discord did not answer. Sign in to the Discord app on this PC, then press Connect again.";
            if (e.Contains("closed the connection", StringComparison.OrdinalIgnoreCase))
                return "Discord closed the link. Open Discord, then press Connect again.";
            if (e.Contains("cancelled", StringComparison.OrdinalIgnoreCase) || e.Contains("did not return", StringComparison.OrdinalIgnoreCase))
                return "OpenPixel was not approved. Press Connect again, then press Authorize in the Discord window.";
            if (e.Contains("Client ID", StringComparison.OrdinalIgnoreCase) || e.Contains("client_id", StringComparison.OrdinalIgnoreCase))
                return "The Client ID is not right. Copy it again from the Discord page and paste it here.";
            return "Discord said: " + e + " Press Connect again.";
        }

        private static void SetError(GlobalAppState state, string error)
        {
            if (state == null) return;
            lock (state.SyncRoot)
            {
                state.Discord.Error = error ?? "";
                state.Discord.Connecting = false;
            }
            WindowsSystemHooks.RequestUiWake();
        }

        private static void SetStatus(GlobalAppState state, string status)
        {
            if (state == null) return;
            lock (state.SyncRoot) state.Discord.Error = status ?? "";
            WindowsSystemHooks.RequestUiWake();
        }

        private static string Friendly(Exception ex)
        {
            if (ex is IOException) return "Discord closed the connection. Reconnecting automatically…";
            if (ResilientHttp.IsTransient(ex)) return ResilientHttp.Describe(ex, "Discord");
            return ex.Message;
        }
    }

    // Discord answered the request with an ERROR event, as opposed to a timeout or a dropped pipe.
    internal sealed class DiscordRpcException : InvalidOperationException
    {
        public DiscordRpcException(string message) : base(message) { }
    }
}
