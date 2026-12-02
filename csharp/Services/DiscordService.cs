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
    // the resulting token is kept in Windows Credential Manager.
    public static class DiscordService
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<string, TaskCompletionSource<JsonElement>> Pending = new();
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private static NamedPipeClientStream _pipe;
        private static Stream _stream;
        private static CancellationTokenSource _cts;
        private static TaskCompletionSource<bool> _ready;
        private static GlobalAppState _state;
        private static bool _running;
        private static bool _authorizing;
        private static int _nonce;

        // Test seams: never set by the running app. They let the headless suite
        // exercise the real IPC frames against a private fake pipe.
        internal static string TokenOverrideForTest;
        internal static string PipeNameOverrideForTest;
        private static readonly Dictionary<string, string> GuildNames = new();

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

            _state = state;
            _running = true;
            _authorizing = false;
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
            _ = Task.Run(() => RunAsync(state, _cts.Token));
        }

        public static void Disconnect(GlobalAppState state)
        {
            try { _cts?.Cancel(); } catch { }
            try { SendClose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
            _stream = null;
            _running = false;
            lock (Pending)
            {
                foreach (var tcs in Pending.Values) tcs.TrySetException(new InvalidOperationException("Disconnected."));
                Pending.Clear();
            }
            if (state != null)
            {
                lock (state.SyncRoot)
                {
                    state.Discord.Connecting = false;
                    state.Discord.Connected = false;
                    state.Discord.Authenticated = false;
                    state.Discord.InVoice = false;
                    state.Discord.Members.Clear();
                    state.Discord.Error = "";
                }
                WindowsSystemHooks.RequestUiWake();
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

        private static async Task RunAsync(GlobalAppState state, CancellationToken token)
        {
            try
            {
                if (!await OpenPipeAsync().ConfigureAwait(false))
                {
                    SetError(state, "Discord desktop is not running (or local RPC is disabled).");
                    return;
                }

                _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(() => ReadLoopAsync(token));
                await SendFrameAsync(0, new { v = 1, client_id = state.Settings.DiscordClientId }).ConfigureAwait(false);
                Task<bool> readyTask = _ready.Task;
                Task completed = await Task.WhenAny(readyTask, Task.Delay(8000, token)).ConfigureAwait(false);
                if (completed != readyTask || !await readyTask.ConfigureAwait(false))
                    throw new InvalidOperationException("Discord did not answer. Is the desktop app signed in?");

                await AuthenticateAsync(state).ConfigureAwait(false);
                lock (state.SyncRoot) state.Discord.Authenticated = true;

                await TryLoadGuildsAsync().ConfigureAwait(false);
                await RefreshVoiceSettingsAsync(state).ConfigureAwait(false);
                await RefreshVoiceAsync(state).ConfigureAwait(false);

                lock (state.SyncRoot)
                {
                    state.Discord.Connected = true;
                    state.Discord.Connecting = false;
                    state.Discord.Error = "";
                    state.Discord.UpdatedMs = ConfigManager.GetTickMs();
                }
                WindowsSystemHooks.RequestUiWake();
                _ = Task.Run(() => PollVoiceAsync(state, token));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) SetError(state, Friendly(ex));
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    try { _pipe?.Dispose(); } catch { }
                    _pipe = null;
                    _stream = null;
                    _running = false;
                }
                if (state != null)
                {
                    lock (state.SyncRoot) state.Discord.Connecting = false;
                }
                WindowsSystemHooks.RequestUiWake();
            }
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

        private static async Task AuthenticateAsync(GlobalAppState state)
        {
            string cached = TokenOverrideForTest ?? CredentialStore.Read(FeatureCredentialTargets.DiscordToken);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                try
                {
                    await RequestAsync("AUTHENTICATE", new { access_token = cached }, 12000).ConfigureAwait(false);
                    return;
                }
                catch
                {
                    CredentialStore.Delete(FeatureCredentialTargets.DiscordToken);
                }
            }

            _authorizing = true;
            SetStatus(state, "Approve OpenPixel in the Discord window…");
            JsonElement auth = await RequestAsync("AUTHORIZE", new
            {
                client_id = state.Settings.DiscordClientId,
                scopes = new[] { "rpc", "rpc.voice.read", "rpc.voice.write", "guilds" }
            }, 180000).ConfigureAwait(false);
            _authorizing = false;

            if (!auth.TryGetProperty("data", out JsonElement data) ||
                !data.TryGetProperty("code", out JsonElement codeEl))
                throw new InvalidOperationException("Discord did not return an authorization code.");
            string code = codeEl.GetString() ?? "";
            if (code.Length == 0) throw new InvalidOperationException("Discord authorization was cancelled.");

            string token = code;
            string secret = CredentialStore.Read(FeatureCredentialTargets.DiscordClientSecret);
            if (!string.IsNullOrWhiteSpace(secret))
            {
                string exchanged = await ExchangeCodeAsync(state.Settings.DiscordClientId, secret, code).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(exchanged)) token = exchanged;
            }
            await RequestAsync("AUTHENTICATE", new { access_token = token }, 12000).ConfigureAwait(false);
            if (TokenOverrideForTest == null)
                CredentialStore.Save(FeatureCredentialTargets.DiscordToken, token);
        }

        private static async Task<string> ExchangeCodeAsync(string clientId, string secret, string code)
        {
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["client_secret"] = secret,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = "http://localhost"
                });
                using HttpResponseMessage response = await Http.PostAsync("https://discord.com/api/oauth2/token", content).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return "";
                using JsonDocument doc = JsonDocument.Parse(body);
                return doc.RootElement.TryGetProperty("access_token", out JsonElement token) ? token.GetString() ?? "" : "";
            }
            catch { return ""; }
        }

        private static async Task PollVoiceAsync(GlobalAppState state, CancellationToken token)
        {
            while (!token.IsCancellationRequested && _running)
            {
                try { await Task.Delay(5000, token).ConfigureAwait(false); } catch { return; }
                if (token.IsCancellationRequested || !_running) return;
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
                lock (state.SyncRoot)
                {
                    state.Discord.SelfMute = mute;
                    state.Discord.SelfDeaf = deaf;
                }
                WindowsSystemHooks.RequestUiWake();
            }
            catch { }
        }

        private static async Task TryLoadGuildsAsync()
        {
            try
            {
                JsonElement root = await RequestAsync("GET_GUILDS", null, 5000).ConfigureAwait(false);
                if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array) return;
                GuildNames.Clear();
                foreach (JsonElement guild in data.EnumerateArray())
                {
                    if (guild.TryGetProperty("id", out JsonElement id) && guild.TryGetProperty("name", out JsonElement name))
                        GuildNames[id.GetString() ?? ""] = name.GetString() ?? "";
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
                        state.Discord.ChannelName = "";
                        state.Discord.GuildName = "";
                        state.Discord.Members.Clear();
                    }
                    WindowsSystemHooks.RequestUiWake();
                    return;
                }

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
                            Name = display,
                            AvatarUrl = userId,
                            Muted = vs.TryGetProperty("mute", out JsonElement m) && m.ValueKind == JsonValueKind.True,
                            Deafened = vs.TryGetProperty("deaf", out JsonElement d) && d.ValueKind == JsonValueKind.True,
                            SelfMute = vs.TryGetProperty("self_mute", out JsonElement sm) && sm.ValueKind == JsonValueKind.True,
                            SelfDeaf = vs.TryGetProperty("self_deaf", out JsonElement sd) && sd.ValueKind == JsonValueKind.True
                        });
                    }
                }

                lock (state.SyncRoot)
                {
                    state.Discord.InVoice = true;
                    state.Discord.ChannelName = channel;
                    state.Discord.GuildName = guildName;
                    state.Discord.Members.Clear();
                    state.Discord.Members.AddRange(members);
                    state.Discord.UpdatedMs = ConfigManager.GetTickMs();
                }
                WindowsSystemHooks.RequestUiWake();
            }
            catch (Exception ex)
            {
                SetError(state, ex.Message);
            }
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
                                tcs.TrySetException(new InvalidOperationException(ReadErrorMessage(root)));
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
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (_state != null && _running && !_authorizing)
                {
                    lock (_state.SyncRoot)
                    {
                        _state.Discord.Connected = false;
                        _state.Discord.Authenticated = false;
                    }
                    SetError(_state, Friendly(ex));
                }
                _running = false;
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

        private static async Task<JsonElement> RequestAsync(string command, object args, int timeoutMs = 10000)
        {
            if (_stream == null) throw new InvalidOperationException("Discord is not connected.");
            string nonce = Interlocked.Increment(ref _nonce).ToString();
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Pending) Pending[nonce] = tcs;

            object frame = args == null
                ? new { cmd = command, nonce }
                : new { cmd = command, args, nonce };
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
            if (ex is IOException) return "Discord closed the connection. Reconnect to continue.";
            return ex.Message;
        }
    }
}
