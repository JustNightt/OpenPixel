using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;

namespace OpenPixel.Services
{
    /// <summary>
    /// Exact 1:1 iOS / iPadOS Liquid Glass Web App (PWA) replica of OpenPixel Deck (Android),
    /// served directly by OpenPixel PC over local Wi-Fi at /ios.
    /// Reuses LocalNetworkServers PC action, thumbnail, icon, audio, and telemetry helpers directly.
    /// </summary>
    public static class IosDeckWebApp
    {
        private static readonly object SessionLock = new();
        private static readonly HashSet<string> AuthorizedTokens = new(StringComparer.Ordinal);

        public static string BuildIosUrl(GlobalAppState state)
        {
            if (state == null) return "http://127.0.0.1:47824/ios";
            LocalNetworkServers.DetectPrivateNetworkAndLocalIp(state);
            if (string.IsNullOrWhiteSpace(state.ActivePairingCode) || ConfigManager.GetTickMs() > state.PairingCodeExpireMs)
                LocalNetworkServers.GenerateTwoMinutePairingCode(state);
            lock (state.SyncRoot)
            {
                string ip = string.IsNullOrWhiteSpace(state.LocalPrivateIp) ? "127.0.0.1" : state.LocalPrivateIp;
                int port = state.Settings.PcDeckPort > 0 ? state.Settings.PcDeckPort : 47824;
                return $"http://{ip}:{port}/ios?pin={state.ActivePairingCode}";
            }
        }

        private static bool IsAuthorized(GlobalAppState state, string remoteIp, Dictionary<string, string> queryParams, out string issuedToken)
        {
            issuedToken = "";
            if (remoteIp == "127.0.0.1" || remoteIp == "::1" || remoteIp == "::ffff:127.0.0.1")
                return true;

            if (queryParams.TryGetValue("tok", out string tok) && !string.IsNullOrEmpty(tok))
            {
                lock (SessionLock)
                {
                    if (AuthorizedTokens.Contains(tok)) { issuedToken = tok; return true; }
                }
                // Also accept persisted tokens from PairedDeckDevices so iOS never gets stuck
                // "Connecting forever" or loses pairing after OpenPixel restarts!
                bool persisted = false;
                lock (state.SyncRoot)
                {
                    persisted = state.PairedDeckDevices != null &&
                                state.PairedDeckDevices.Exists(d => d != null && !string.IsNullOrEmpty(d.AuthToken) && d.AuthToken == tok);
                }
                if (persisted)
                {
                    lock (SessionLock)
                    {
                        if (AuthorizedTokens.Count > 24) AuthorizedTokens.Clear();
                        AuthorizedTokens.Add(tok);
                    }
                    issuedToken = tok;
                    return true;
                }
            }

            if (queryParams.TryGetValue("pin", out string pin) && !string.IsNullOrWhiteSpace(pin))
            {
                bool validPin;
                lock (state.SyncRoot)
                {
                    validPin = !string.IsNullOrWhiteSpace(state.ActivePairingCode) &&
                               string.Equals(pin.Trim(), state.ActivePairingCode.Trim(), StringComparison.Ordinal);
                }
                if (validPin)
                {
                    byte[] bytes = new byte[18];
                    RandomNumberGenerator.Fill(bytes);
                    issuedToken = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
                    lock (SessionLock)
                    {
                        if (AuthorizedTokens.Count > 24) AuthorizedTokens.Clear();
                        AuthorizedTokens.Add(issuedToken);
                    }
                    return true;
                }
            }

            return false;
        }

        public static bool TryHandleRequest(
            GlobalAppState state,
            string path,
            Dictionary<string, string> queryParams,
            string remoteIp,
            out (string Status, string ContentType, byte[] Body, string ExtraHeaders) response)
        {
            response = default;
            if (path.Equals("/monitor", StringComparison.OrdinalIgnoreCase))
                path = "/ios/monitor";
            if (!path.Equals("/ios", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith("/ios/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (path.Equals("/ios/manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                string tokQ = queryParams.TryGetValue("tok", out string tq) ? tq.Trim() : "";
                string startUrl = string.IsNullOrEmpty(tokQ) ? "/ios" : $"/ios?tok={Uri.EscapeDataString(tokQ)}";
                string manifest = JsonSerializer.Serialize(new
                {
                    name = "OpenPixel Deck",
                    short_name = "OpenPixel",
                    start_url = startUrl,
                    display = "standalone",
                    background_color = "#090A0D",
                    theme_color = "#090A0D",
                    orientation = "portrait",
                    icons = new[]
                    {
                        new { src = "/ios/icon.svg", sizes = "any", type = "image/svg+xml", purpose = "any maskable" }
                    }
                });
                response = ("200 OK", "application/manifest+json", Encoding.UTF8.GetBytes(manifest), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/icon.svg", StringComparison.OrdinalIgnoreCase))
            {
                const string svg = @"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 512 512'>
  <defs><linearGradient id='g' x1='0' y1='0' x2='1' y2='1'><stop offset='0%' stop-color='#151822'/><stop offset='100%' stop-color='#08090D'/></linearGradient></defs>
  <rect width='512' height='512' rx='112' fill='url(#g)'/>
  <rect x='96' y='188' width='320' height='136' rx='68' fill='#050608' stroke='rgba(255,255,255,0.22)' stroke-width='10'/>
  <circle cx='182' cy='256' r='26' fill='#2BE4EA'/>
  <rect x='236' y='238' width='120' height='36' rx='18' fill='#F5F7FA'/>
</svg>";
                response = ("200 OK", "image/svg+xml", Encoding.UTF8.GetBytes(svg), "");
                return true;
            }

            if (path.Equals("/ios", StringComparison.OrdinalIgnoreCase))
            {
                bool authedOnOpen = IsAuthorized(state, remoteIp, queryParams, out string initialToken);
                if (authedOnOpen && !string.IsNullOrWhiteSpace(initialToken))
                {
                    MarkIosDeviceActive(state, initialToken, remoteIp);
                }
                bool isLocal = remoteIp == "127.0.0.1" || remoteIp == "::1" || remoteIp == "::ffff:127.0.0.1";
                string html = BuildIosHtml(Environment.MachineName, initialToken, isLocal);
                response = ("200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/api/pair", StringComparison.OrdinalIgnoreCase))
            {
                if (IsAuthorized(state, remoteIp, queryParams, out string tok))
                {
                    // The notch reads the paired phone list. The web app kept its own
                    // token list, so a working iPhone still showed "Waiting". The phone
                    // now joins the same list, marked as seen right now.
                    MarkIosDeviceActive(state, tok, remoteIp);
                    string json = JsonSerializer.Serialize(new { ok = true, token = tok, pcName = Environment.MachineName });
                    response = ("200 OK", "application/json", Encoding.UTF8.GetBytes(json), "Cache-Control: no-store\r\n");
                }
                else
                {
                    response = ("401 Unauthorized", "application/json", Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Invalid or expired 6-digit code\"}"), "");
                }
                return true;
            }

            if (!IsAuthorized(state, remoteIp, queryParams, out string activeToken))
            {
                response = ("401 Unauthorized", "application/json", Encoding.UTF8.GetBytes("{\"ok\":false,\"needPin\":true}"), "");
                return true;
            }

            // Every action from the phone proves it is still talking to the PC, so the
            // notch stays on "Live" and falls back to "Waiting" when the phone stops.
            MarkIosDeviceActive(state, activeToken, remoteIp);

            if (path.Equals("/ios/api/state", StringComparison.OrdinalIgnoreCase))
            {
                string json = BuildStateJson(state);
                response = ("200 OK", "application/json", Encoding.UTF8.GetBytes(json), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/monitor", StringComparison.OrdinalIgnoreCase))
            {
                string activeTok = queryParams.TryGetValue("tok", out string t) ? t : "";
                string html = BuildMonitorHtml(activeTok);
                response = ("200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/api/monitor/list", StringComparison.OrdinalIgnoreCase))
            {
                var screens = Screen.AllScreens;
                var list = new List<object>();
                for (int i = 0; i < screens.Length; i++)
                {
                    var sc = screens[i];
                    list.Add(new
                    {
                        id = i,
                        name = sc.Primary ? $"Display {i + 1} (Main)" : $"Display {i + 1} (Extended)",
                        width = sc.Bounds.Width,
                        height = sc.Bounds.Height,
                        primary = sc.Primary
                    });
                }
                string json = JsonSerializer.Serialize(new
                {
                    monitors = list,
                    defaultMonitor = 0,
                    hasExtended = false
                });
                response = ("200 OK", "application/json", Encoding.UTF8.GetBytes(json), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/api/pad", StringComparison.OrdinalIgnoreCase))
            {
                string act = queryParams.TryGetValue("a", out string a) ? a : "";
                int.TryParse(queryParams.TryGetValue("dx", out string sdx) ? sdx : "0", out int dx);
                int.TryParse(queryParams.TryGetValue("dy", out string sdy) ? sdy : "0", out int dy);
                string txt = queryParams.TryGetValue("text", out string tx) ? tx : "";
                LocalNetworkServers.ExecutePadCommand(act, dx, dy, txt);
                response = ("200 OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/api/otp", StringComparison.OrdinalIgnoreCase))
            {
                string raw = queryParams.TryGetValue("text", out string t) ? t : (queryParams.TryGetValue("code", out string c) ? c : "");
                string src = queryParams.TryGetValue("sender", out string sn) ? sn : (queryParams.TryGetValue("from", out string f) ? f : "iPhone");
                string via = queryParams.TryGetValue("source", out string vs) ? vs : "SMS / Mail";
                bool copied = HandleOtpOrNotify(state, src, via, raw, isOtp: true);
                string json = JsonSerializer.Serialize(new { ok = true, copied });
                response = ("200 OK", "application/json", Encoding.UTF8.GetBytes(json), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/api/notify", StringComparison.OrdinalIgnoreCase))
            {
                string title = queryParams.TryGetValue("title", out string t) ? t : (queryParams.TryGetValue("app", out string ap) ? ap : "iPhone");
                string body = queryParams.TryGetValue("body", out string b) ? b : (queryParams.TryGetValue("text", out string tx) ? tx : "");
                HandleOtpOrNotify(state, title, "iPhone", body, isOtp: false);
                response = ("200 OK", "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"), "Cache-Control: no-store\r\n");
                return true;
            }

            if (path.Equals("/ios/api/action", StringComparison.OrdinalIgnoreCase))
            {
                string cmd = queryParams.TryGetValue("cmd", out string c) ? c : "";
                string val = queryParams.TryGetValue("val", out string v) ? v : "";
                string extra = queryParams.TryGetValue("extra", out string ex) ? ex : "";
                var (ok, err) = HandleAction(state, cmd, val, extra);
                string json = ok
                    ? "{\"ok\":true}"
                    : JsonSerializer.Serialize(new { ok = false, error = err });
                response = (ok ? "200 OK" : "400 Bad Request", "application/json", Encoding.UTF8.GetBytes(json), "Cache-Control: no-store\r\n");
                return true;
            }

            response = ("404 Not Found", "text/plain", Encoding.UTF8.GetBytes("Not found"), "");
            return true;
        }

        // The notch shows "Live" from PairedDeckDevices[].LastSeenMs. The iPhone web
        // app used its own token list, so the phone worked but the notch stayed on
        // "Waiting" and no phone was listed. The first pair adds the phone to the
        // same paired list, and every later request marks it as seen.
        private static void MarkIosDeviceActive(GlobalAppState state, string token, string remoteIp)
        {
            if (state == null) return;
            bool local = remoteIp == "127.0.0.1" || remoteIp == "::1" || remoteIp == "::ffff:127.0.0.1";
            if (string.IsNullOrWhiteSpace(token) && local) return;
            string useToken = string.IsNullOrWhiteSpace(token) ? "local-console" : token;
            bool added = false;
            long now = ConfigManager.GetTickMs();
            lock (state.SyncRoot)
            {
                PairedDeckDevice dev = null;
                foreach (PairedDeckDevice d in state.PairedDeckDevices)
                {
                    if (d != null && !string.IsNullOrEmpty(d.AuthToken) && d.AuthToken == useToken) { dev = d; break; }
                }
                if (dev == null)
                {
                    dev = new PairedDeckDevice
                    {
                        DeviceId = Guid.NewGuid().ToString("N"),
                        DeviceName = "iPhone",
                        Model = "iPhone",
                        OsVersion = "iOS web app",
                        AppVersion = "web",
                        IpAddress = remoteIp ?? "",
                        KeyFingerprint = "",
                        AuthToken = useToken,
                        PairedAtMs = now
                    };
                    state.PairedDeckDevices.Add(dev);
                    added = true;
                }
                dev.LastSeenMs = now;
                if (!string.IsNullOrWhiteSpace(remoteIp)) dev.IpAddress = remoteIp;
            }
            if (added)
            {
                try { LocalNetworkServers.SavePairedDevices(state); } catch { }
            }
            WindowsSystemHooks.RequestUiWake();
        }

        private static bool HandleOtpOrNotify(GlobalAppState state, string sender, string source, string text, bool isOtp)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string code = "";
            var m = Regex.Match(text, @"\b\d{4,8}\b");
            if (m.Success) code = m.Value;

            if (isOtp || !string.IsNullOrEmpty(code))
            {
                string copyVal = !string.IsNullOrEmpty(code) ? code : text.Trim();
                string safeSender = string.IsNullOrWhiteSpace(sender) ? "iPhone" : sender.Trim();
                string headerLabel = (!string.IsNullOrEmpty(source) && !safeSender.Equals(source, StringComparison.OrdinalIgnoreCase))
                    ? $"{safeSender} \u00B7 {source}"
                    : safeSender;

                bool copiedNow = SetClipboardSta(copyVal, waitMs: 450);
                long nowMs = ConfigManager.GetTickMs();
                lock (state.SyncRoot)
                {
                    state.SetToastPreviewImage(null);
                    state.ToastPopupType = TopPopupType.VerificationCode;
                    state.ToastAppName = safeSender;
                    state.ToastTitle = headerLabel;
                    state.ToastSubtitle = string.IsNullOrEmpty(source) ? "Verification code" : source;
                    state.ToastOtpCode = copyVal;
                    state.ToastOtpCopied = true;
                    state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                    state.ToastIsReminder = false;
                    state.ToastStartMs = nowMs;
                    state.ToastExpireMs = nowMs + 14_000;
                    state.ToastActive = true;
                }
                WindowsSystemHooks.PushNotification(
                    state,
                    safeSender,
                    $"{headerLabel} \u00B7 {copyVal}",
                    copiedNow ? "Copied to clipboard automatically" : "Verification code received from phone",
                    Color.FromArgb(255, 48, 209, 88),
                    processId: 0,
                    showNotchToast: false);
                WindowsSystemHooks.RequestUiWake();
                return copiedNow;
            }

            WindowsSystemHooks.PushNotification(
                state,
                string.IsNullOrWhiteSpace(sender) ? "iPhone" : sender.Trim(),
                string.IsNullOrWhiteSpace(sender) ? "iPhone" : sender.Trim(),
                text.Trim(),
                Color.FromArgb(255, 88, 166, 255),
                processId: 0,
                showNotchToast: true);
            WindowsSystemHooks.RequestUiWake();
            return false;
        }

        private static bool SetClipboardSta(string text, int waitMs = 300)
        {
            bool ok = false;
            try
            {
                WindowsSystemHooks.SuppressNextClipboardUpdate(1500);
                var th = new System.Threading.Thread(() =>
                {
                    try { System.Windows.Forms.Clipboard.SetText(text); ok = true; } catch { }
                });
                th.SetApartmentState(System.Threading.ApartmentState.STA);
                th.Start();
                if (waitMs > 0) th.Join(waitMs);
            }
            catch { }
            return ok;
        }

        private static (bool Ok, string Error) HandleAction(GlobalAppState state, string cmd, string val, string extra)
        {
            switch (cmd)
            {
                // Media
                // A cheap no-op: the phone uses it to prove it is still connected.
                case "ping": break;
                case "playpause": WindowsSystemHooks.MediaTogglePlayPause(state); break;
                case "prev": WindowsSystemHooks.MediaPreviousTrack(state); break;
                case "next": WindowsSystemHooks.MediaNextTrack(state); break;
                case "seek":
                    if (double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sec))
                        WindowsSystemHooks.SeekMediaPosition(state, Math.Max(0.0, sec));
                    break;
                case "mute_out": WindowsSystemHooks.ToggleMasterOutputMute(state, showPopup: true); break;
                case "vol":
                    if (float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vol))
                        WindowsSystemHooks.SetMasterVolume(state, Math.Clamp(vol, 0, 100), showPopup: true);
                    break;
                case "test_audio":
                    try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                    break;

                // Modes (identical to Android /deck/mode)
                case "gamebar":
                case "screenshot":
                case "clip":
                case "record":
                case "switch":
                case "mic":
                case "mute_mic":
                case "slide_start":
                case "slide_next":
                case "slide_prev":
                case "slide_black":
                case "slide_end":
                case "movie_play":
                case "movie_back":
                case "movie_fwd":
                case "movie_full":
                case "movie_mute":
                case "work_copy":
                case "work_paste":
                case "work_undo":
                    LocalNetworkServers.ExecuteModeCommand(state, cmd == "mute_mic" ? "mic" : cmd);
                    break;

                case "focus":
                    WindowsSystemHooks.SetFocusModeEnabled(state, !state.FocusModeEnabled);
                    break;
                case "nightlight":
                    state.NightLightEnabled = !state.NightLightEnabled;
                    WindowsSystemHooks.SetNightLightEnabled(state.NightLightEnabled);
                    break;
                case "game_overlay":
                    state.Settings.GameOverlayMasterEnabled = !state.Settings.GameOverlayMasterEnabled;
                    ConfigManager.SaveAtomic(state);
                    break;

                // Apps
                case "launch_app":
                    if (int.TryParse(val, out int slotIdx) && slotIdx >= 0 && slotIdx < state.LauncherSlots.Length)
                    {
                        string target;
                        lock (state.SyncRoot) target = state.LauncherSlots[slotIdx]?.TargetPath ?? "";
                        if (!string.IsNullOrWhiteSpace(target))
                        {
                            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
                        }
                    }
                    break;
                case "add_app":
                    return LocalNetworkServers.ExecuteAddAppSlot(state, val, extra);

                // To-Do / Clipboard / Optimizers
                case "todo_toggle":
                    if (int.TryParse(val, out int tidx))
                    {
                        lock (state.SyncRoot)
                        {
                            if (tidx >= 0 && tidx < state.TodoList.Count)
                                state.TodoList[tidx].Done = !state.TodoList[tidx].Done;
                        }
                        ConfigManager.SaveAtomic(state);
                    }
                    break;
                case "todo_add":
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        string t = val.Trim();
                        if (t.Length > 120) t = t.Substring(0, 120);
                        lock (state.SyncRoot)
                        {
                            state.TodoList.Insert(0, new TodoItem { Text = t, Done = false });
                        }
                        ConfigManager.SaveAtomic(state);
                    }
                    break;
                case "clip_send":
                    if (!string.IsNullOrWhiteSpace(val)) SetClipboardSta(val, waitMs: 250);
                    break;
                case "clean_ram":
                    MemoryOptimizerService.CleanAsync(MemoryCleanAreas.SmartDefault, protectForeground: true);
                    break;
                case "clean_storage":
                    StorageOptimizerService.CleanAsync();
                    break;

                // Power (identical 30s grace & Lid-Close sleep)
                case "power_lock": LocalNetworkServers.ExecutePowerCommand(state, "lock"); break;
                case "power_sleep": LocalNetworkServers.ExecutePowerCommand(state, "sleep"); break;
                case "power_restart": LocalNetworkServers.ExecutePowerCommand(state, "restart"); break;
                case "power_shutdown": LocalNetworkServers.ExecutePowerCommand(state, "shutdown"); break;
                case "power_abort": LocalNetworkServers.ExecutePowerCommand(state, "abort"); break;
            }
            WindowsSystemHooks.RequestUiWake();
            return (true, "");
        }

        private static string BuildStateJson(GlobalAppState state)
        {
            var mem = MemoryOptimizerService.GetSnapshot(refreshTopApps: false);
            var apps = new List<object>();
            var shelf = new List<object>();
            var clipboard = new List<object>();
            var todos = new List<object>();

            lock (state.SyncRoot)
            {
                for (int i = 0; i < 6 && i < state.LauncherSlots.Length; ++i)
                {
                    var slot = state.LauncherSlots[i];
                    bool cfg = slot != null && !string.IsNullOrEmpty(slot.TargetPath);
                    apps.Add(new
                    {
                        index = i,
                        label = slot?.Label ?? "",
                        configured = cfg,
                        iconB64 = cfg ? LocalNetworkServers.EncodeSlotIconPngBase64(slot.IconPath) : ""
                    });
                }

                for (int i = 0; i < Math.Min(12, state.ShelfFiles.Count); ++i)
                {
                    var sf = state.ShelfFiles[i];
                    string extUp = (sf.Extension ?? "").TrimStart('.').ToUpperInvariant();
                    bool isImg = sf.IsImage || extUp == "PNG" || extUp == "JPG" || extUp == "JPEG" || extUp == "BMP" || extUp == "GIF" || extUp == "WEBP";
                    shelf.Add(new
                    {
                        index = i,
                        name = sf.DisplayName ?? "",
                        ext = extUp,
                        sizeBytes = sf.FileSize,
                        size = MemoryOptimizerService.FormatBytes(sf.FileSize),
                        isImage = isImg,
                        thumbB64 = isImg ? LocalNetworkServers.EncodeShelfThumbJpegBase64(sf.FullPath) : ""
                    });
                }

                for (int i = 0; i < Math.Min(12, state.ClipboardHistory.Count); ++i)
                {
                    var ci = state.ClipboardHistory[i];
                    string txt = ci?.Text ?? "";
                    if (txt.Length > 240) txt = txt.Substring(0, 240);
                    clipboard.Add(new
                    {
                        index = i,
                        text = txt,
                        pinned = ci?.IsPinned ?? false
                    });
                }

                for (int i = 0; i < Math.Min(20, state.TodoList.Count); ++i)
                {
                    var ti = state.TodoList[i];
                    if (ti != null)
                    {
                        todos.Add(new
                        {
                            index = i,
                            text = ti.Text ?? "",
                            done = ti.Done
                        });
                    }
                }

                int audioLvl = Math.Clamp((int)MathF.Round(MathF.Pow(Math.Clamp(state.AudioPeakSmoothed * 3.8f, 0f, 1f), 0.72f) * 100f), 0, 100);
                ThemeSpec activeTheme = ThemeSpec.Get(state.Settings.Theme);
                Color activeAccent = state.Settings.AccentColorArgb != 0
                    ? Color.FromArgb(255, Color.FromArgb(state.Settings.AccentColorArgb))
                    : activeTheme.Accent;
                bool themeIsLight = state.Settings.Theme == SurfaceTheme.PureWhite
                    || state.Settings.Theme == SurfaceTheme.Rose
                    || state.Settings.Theme == SurfaceTheme.Lavender
                    || state.Settings.Theme == SurfaceTheme.Peach
                    || state.Settings.Theme == SurfaceTheme.Sakura;
                bool themeIsGlass = state.Settings.Theme == SurfaceTheme.LiquidGlass
                    || state.Settings.Theme == SurfaceTheme.CandyGlass
                    || state.Settings.Theme == SurfaceTheme.Acrylic;

                string artB64 = LocalNetworkServers.EncodeAlbumArtJpegBase64(state.Media.AlbumArt);
                string mediaAccentHex = $"#{state.Media.DominantColor.R:X2}{state.Media.DominantColor.G:X2}{state.Media.DominantColor.B:X2}";
                string themeAccentHex = $"#{activeAccent.R:X2}{activeAccent.G:X2}{activeAccent.B:X2}";

                return JsonSerializer.Serialize(new
                {
                    pcName = Environment.MachineName,
                    ip = state.LocalPrivateIp ?? "",
                    port = state.Settings.PcDeckPort > 0 ? state.Settings.PcDeckPort : 47824,
                    mac = state.LocalMacAddress ?? "",
                    cpu = (int)MathF.Round(state.Telemetry.CpuPercent),
                    gpu = (int)MathF.Round(state.Telemetry.GpuPercent),
                    ram = (int)MathF.Round(mem.LoadPercent),
                    ramFree = MemoryOptimizerService.FormatBytes(mem.AvailableBytes),
                    cpuTempAvailable = state.Telemetry.CpuTempAvailable,
                    cpuTempC = (int)MathF.Round(state.Telemetry.CpuTempC),
                    gpuTempAvailable = state.Telemetry.GpuTempAvailable,
                    gpuTempC = (int)MathF.Round(state.Telemetry.GpuTempC),
                    recording = state.IsRecordingScreen,
                    recordingSec = state.IsRecordingScreen ? (int)((ConfigManager.GetTickMs() - state.RecordingStartMs) / 1000) : 0,
                    micMuted = state.GlobalMicMuted,
                    volume = (int)MathF.Round(state.MasterVolume),
                    muted = state.MasterOutputMuted,
                    focusOn = state.FocusModeEnabled,
                    nightOn = state.NightLightEnabled,
                    gameOn = state.Settings.GameOverlayMasterEnabled,
                    theme = new
                    {
                        name = state.Settings.Theme.ToString(),
                        isLight = themeIsLight,
                        isGlass = themeIsGlass,
                        blurRadius = (int)state.Settings.GlassBlurRadius,
                        accentHex = themeAccentHex
                    },
                    media = new
                    {
                        hasSession = state.Media.HasSession,
                        isPlaying = state.Media.IsPlaying,
                        title = state.Media.Title ?? "",
                        artist = state.Media.Artist ?? "",
                        app = state.Media.SourceAppName ?? "",
                        posSec = (int)state.Media.PositionSec,
                        durSec = (int)state.Media.DurationSec,
                        accentHex = mediaAccentHex,
                        albumArtB64 = artB64,
                        audioLevel = audioLvl
                    },
                    apps,
                    shelf,
                    clipboard,
                    todos
                });
            }
        }

        private static string BuildIosHtml(string pcName, string initialToken, bool isLoopback)
        {
            string safePc = WebUtility.HtmlEncode(pcName ?? "Desk PC");
            string safeTok = WebUtility.HtmlEncode(initialToken ?? "");
            string localFlag = isLoopback ? "true" : "false";

            return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
<meta name="apple-mobile-web-app-title" content="OpenPixel">
<link rel="manifest" id="manifestLink" href="/ios/manifest.json">
<link rel="apple-touch-icon" href="/ios/icon.svg">
<title>OpenPixel Deck</title>
<style>
  :root {
    --accent: #2BE4EA;
    --bg: linear-gradient(180deg, rgb(18,20,27) 0%, rgb(12,14,19) 55%, rgb(9,10,13) 100%);
    --ink: rgb(246, 248, 251);
    --muted: rgba(205, 214, 226, 0.70);
    --neutral-fill: rgba(255, 255, 255, 0.15);
    --neutral-rim: rgba(255, 255, 255, 0.18);
    --row-fill: rgba(255, 255, 255, 0.095);
    --row-rim: rgba(255, 255, 255, 0.08);
    --card-bg: linear-gradient(180deg, rgba(255,255,255,0.17) 0%, rgba(255,255,255,0.11) 100%);
    --card-rim: rgba(255, 255, 255, 0.24);
    --card-spec: rgba(255, 255, 255, 0.42);
    --dock-bg: linear-gradient(180deg, rgba(28,32,38,0.62) 0%, rgba(14,17,22,0.72) 100%);
    --dock-rim: rgba(255, 255, 255, 0.24);
    --dock-pill-bg: linear-gradient(180deg, rgba(255,255,255,0.26) 0%, rgba(255,255,255,0.15) 100%);
    --dock-pill-rim: rgba(255, 255, 255, 0.44);
    --inverse-bg: rgb(247, 247, 244);
    --inverse-ink: rgb(12, 12, 14);
    --blur: 26px;
    --danger-bg: rgba(216, 66, 66, 0.21);
    --danger-rim: rgba(255, 128, 128, 0.26);
    --danger-ink: rgb(248, 113, 113);
  }
  body.light-surface {
    --ink: rgb(16, 18, 22);
    --muted: rgba(56, 62, 74, 0.72);
    --neutral-fill: rgba(255, 255, 255, 0.84);
    --neutral-rim: rgba(12, 16, 22, 0.16);
    --row-fill: rgba(12, 16, 22, 0.065);
    --row-rim: rgba(12, 16, 22, 0.10);
    --card-bg: linear-gradient(180deg, rgba(255,255,255,0.91) 0%, rgba(240,244,250,0.85) 100%);
    --card-rim: rgba(18, 24, 32, 0.14);
    --card-spec: rgba(255, 255, 255, 0.85);
    --dock-bg: linear-gradient(180deg, rgba(255,255,255,0.91) 0%, rgba(240,243,248,0.84) 100%);
    --dock-rim: rgba(18, 24, 32, 0.12);
    --dock-pill-bg: linear-gradient(180deg, rgba(16,20,28,0.15) 0%, rgba(16,20,28,0.09) 100%);
    --dock-pill-rim: rgba(255, 255, 255, 0.58);
    --inverse-bg: rgb(18, 20, 26);
    --inverse-ink: #ffffff;
    --danger-bg: rgba(198, 46, 46, 0.11);
    --danger-rim: rgba(198, 46, 46, 0.18);
    --danger-ink: rgb(158, 26, 26);
  }
  body.flat-surface {
    --blur: 0px;
    --card-bg: rgb(19, 21, 26);
    --card-rim: rgba(255, 255, 255, 0.12);
    --card-spec: transparent;
  }
  body.light-surface.flat-surface {
    --card-bg: rgb(252, 252, 250);
    --card-rim: rgba(16, 20, 28, 0.16);
  }

  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  html, body { height: 100%; margin: 0; padding: 0; overflow: hidden; }
  body {
    color: var(--ink);
    font-family: -apple-system, BlinkMacSystemFont, 'SF Pro Display', 'Segoe UI', system-ui, sans-serif;
    background: #090A0D;
    display: flex;
    justify-content: center;
    -webkit-font-smoothing: antialiased;
    user-select: none;
  }
  .tnum { font-variant-numeric: tabular-nums; }

  #ambientBackdrop {
    position: fixed; inset: 0; z-index: 0;
    background: var(--bg);
    transition: background 0.9s ease;
  }
  #waveCanvas {
    position: fixed; inset: 0; width: 100%; height: 100%; z-index: 1;
    pointer-events: none;
  }

  .app-shell {
    position: relative; z-index: 2;
    width: 100%; max-width: 470px; height: 100%;
    display: flex; flex-direction: column;
    padding: calc(env(safe-area-inset-top) + 12px) 14px calc(env(safe-area-inset-bottom) + 10px);
  }
  body.deck-landscape .app-shell { max-width: 100%; padding: 8px; }

  /* Top Dynamic-Island Status Pill */
  .top-pill-wrap {
    display: flex; justify-content: center; flex-shrink: 0;
    margin-top: 2px; margin-bottom: 10px;
  }
  .top-pill {
    display: inline-flex; align-items: center; gap: 8px;
    background: rgb(9, 10, 14);
    border: 1px solid rgba(255,255,255,0.22);
    border-radius: 18px;
    padding: 7px 15px;
    color: rgb(242, 241, 238);
    font-size: 12.5px; font-weight: 500; letter-spacing: -0.01em;
    cursor: pointer; transition: transform 0.12s ease;
  }
  body.light-surface .top-pill { background: rgb(18, 20, 24); }
  .top-pill:active { transform: scale(0.96); }
  .status-dot { width: 7px; height: 7px; border-radius: 50%; background: #38DCF4; flex-shrink: 0; }
  .status-dot.rec { background: #FF453A; box-shadow: 0 0 8px #FF453A; }
  .status-dot.off { background: #F0A541; }

  .banner-notice {
    text-align: center; font-size: 12px; color: rgb(240, 185, 85);
    padding: 0 8px 8px; display: none; flex-shrink: 0;
  }
  .ios-install-bar {
    display: none; text-align: center; font-size: 12px; color: var(--ink);
    background: rgba(43,228,234,0.14); border: 1px solid rgba(43,228,234,0.34);
    border-radius: 14px; padding: 8px 12px; margin-bottom: 10px; flex-shrink: 0;
  }

  /* Main Scroll Host */
  .scroll-host {
    flex: 1; min-height: 0; overflow-y: auto; overflow-x: hidden;
    -webkit-overflow-scrolling: touch;
    scrollbar-width: none; padding-bottom: 14px;
  }
  .scroll-host::-webkit-scrollbar { display: none; }

  .tab-pane { display: none; }
  .tab-pane.active { display: block; animation: tabFadeIn 0.16s ease-out; }
  @keyframes tabFadeIn { from { opacity: 0; } to { opacity: 1; } }

  /* LiquidGlassHelper.GlassContainer replica */
  .glass-card {
    position: relative;
    background: var(--card-bg);
    backdrop-filter: blur(var(--blur)); -webkit-backdrop-filter: blur(var(--blur));
    border: 1px solid var(--card-rim);
    border-radius: 22px;
    padding: 16px;
    margin-bottom: 12px;
    box-shadow: 0 3px 10px rgba(0,0,0,0.18), inset 0 1px 0 var(--card-spec);
  }

  /* SVG Icons */
  svg.ico { display: block; fill: none; stroke: currentColor; stroke-width: 1.85; stroke-linecap: round; stroke-linejoin: round; flex-shrink: 0; }
  svg.ico .f { fill: currentColor; stroke: none; }

  /* Press feedback matching attachPressFeedback */
  .pressable { transition: transform 0.12s cubic-bezier(0.2, 0.8, 0.2, 1); cursor: pointer; }
  .pressable:active { transform: scale(0.965); }

  /* NOW TAB */
  .now-wrap { display: flex; flex-direction: column; align-items: center; }
  .art-card {
    width: min(242px, 60vw); height: min(242px, 60vw);
    border-radius: 24px;
    border: 1px solid rgba(255,255,255,0.16);
    background: rgba(18, 22, 29, 0.74);
    box-shadow: 0 14px 36px rgba(0,0,0,0.42);
    display: flex; align-items: center; justify-content: center;
    overflow: hidden; margin-top: 8px; margin-bottom: 22px;
    position: relative;
  }
  body.light-surface .art-card { background: rgba(226, 230, 238, 0.85); }
  .art-card img { width: 100%; height: 100%; object-fit: cover; display: none; }
  .art-card.has-art img { display: block; }
  .art-card.has-art .art-fallback { display: none; }
  .media-title {
    width: 100%; text-align: center; padding: 0 8px 4px;
    font-size: 20.5px; font-weight: 600; letter-spacing: -0.022em;
    white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  }
  .media-artist {
    width: 100%; text-align: center;
    font-size: 13.5px; font-weight: 400; color: var(--muted);
    white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  }

  /* LiquidSliderView replica */
  .liq-slider {
    position: relative; width: 100%; height: 38px;
    display: flex; align-items: center; touch-action: none; cursor: pointer;
    padding: 0 12px;
  }
  .liq-track {
    position: relative; width: 100%; height: 5px; border-radius: 99px;
    background: rgba(255,255,255,0.18);
  }
  body.light-surface .liq-track { background: rgba(26,32,42,0.14); }
  .liq-fill {
    position: absolute; left: 0; top: 0; bottom: 0; border-radius: 99px;
    background: var(--accent); pointer-events: none;
  }
  .liq-thumb {
    position: absolute; top: 50%; width: 22px; height: 22px; border-radius: 50%;
    transform: translate(-50%, -50%) scale(1);
    background: #ffffff;
    border: 1px solid rgba(255,255,255,0.75);
    box-shadow: 0 2px 6px rgba(0,0,0,0.28);
    transition: transform 0.14s ease, background 0.14s ease;
    pointer-events: none;
  }
  .liq-slider.dragging .liq-thumb {
    transform: translate(-50%, -50%) scale(1.1);
    background: rgba(242, 248, 255, 0.56);
    backdrop-filter: blur(8px); -webkit-backdrop-filter: blur(8px);
  }
  .time-row {
    width: 100%; display: flex; justify-content: space-between;
    padding: 0 12px; font-size: 11.5px; color: var(--muted); margin-top: -2px;
  }

  /* Transport Row */
  .transport {
    display: flex; align-items: center; justify-content: center;
    gap: 22px; padding: 18px 0 20px;
  }
  .circle-btn {
    border-radius: 50%; border: 1px solid var(--neutral-rim);
    background: var(--neutral-fill); color: var(--ink);
    display: flex; align-items: center; justify-content: center;
    backdrop-filter: blur(var(--blur)); -webkit-backdrop-filter: blur(var(--blur));
  }
  .circle-side { width: 52px; height: 52px; }
  .circle-play {
    width: 68px; height: 68px;
    background: var(--inverse-bg); color: var(--inverse-ink); border-color: transparent;
    box-shadow: 0 8px 22px rgba(0,0,0,0.28);
  }
  .vol-row {
    width: 100%; display: flex; align-items: center; gap: 6px; padding: 0 2px 8px;
  }
  .vol-btn { width: 38px; height: 38px; flex-shrink: 0; }
  .vol-val { width: 32px; text-align: right; font-size: 12.5px; color: var(--muted); }

  /* LiquidStatCardView 3-up row */
  .stats-row {
    width: 100%; display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px;
    margin: 12px 0 10px;
  }
  .stat-card {
    height: 82px; border-radius: 18px;
    background: var(--neutral-fill);
    border: 1px solid var(--neutral-rim);
    display: flex; flex-direction: column; align-items: center; justify-content: center;
    gap: 4px;
  }
  .stat-val { font-size: 21px; font-weight: 600; letter-spacing: -0.025em; line-height: 1.05; }
  .stat-sub { font-size: 10.5px; color: var(--muted); }

  /* Now widget deck switcher */
  .w-tabs { display: grid; grid-template-columns: repeat(3, 1fr); gap: 6px; margin-bottom: 10px; }
  .w-tab-btn {
    height: 38px; border-radius: 14px; border: none;
    background: var(--row-fill); color: var(--ink);
    display: flex; align-items: center; justify-content: center; gap: 6px;
    font-size: 11px; font-weight: 500; cursor: pointer;
  }
  .w-tab-btn.active { background: var(--accent); color: rgb(10,12,16); font-weight: 600; }
  .w-row {
    display: flex; align-items: center; gap: 9px;
    background: var(--row-fill); border: 1px solid var(--row-rim);
    border-radius: 12px; padding: 9px 12px; margin-bottom: 6px;
    font-size: 13px; color: var(--ink); cursor: pointer;
  }
  .w-row.done { background: rgba(48,209,88,0.12); color: var(--muted); text-decoration: line-through; }
  .w-row.done svg.ico { color: rgb(48,209,88); }
  .w-row span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
  .w-empty { font-size: 12px; color: var(--muted); padding: 4px; }

  .shelf-row {
    display: flex; align-items: center; gap: 10px;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim);
    border-radius: 14px; padding: 8px 12px 8px 8px; margin-bottom: 7px; cursor: pointer;
  }
  .shelf-thumb {
    width: 44px; height: 44px; border-radius: 10px; object-fit: cover; flex-shrink: 0;
  }
  .shelf-badge {
    width: 44px; height: 44px; border-radius: 10px; flex-shrink: 0;
    background: rgba(43,228,234,0.24); border: 1px solid rgba(255,255,255,0.18);
    display: flex; align-items: center; justify-content: center;
    font-size: 10.5px; font-weight: 600; letter-spacing: 0.04em; color: #fff;
  }
  .shelf-meta { min-width: 0; flex: 1; }
  .shelf-name { font-size: 12.5px; font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .shelf-sub { font-size: 11px; color: var(--muted); margin-top: 2px; }

  /* PAD TAB */
  .pad-wrap {
    position: relative; width: 100%; height: min(390px, 50vh); min-height: 250px;
    border-radius: 24px;
    background: rgba(255,255,255,0.125);
    border: 1.2px solid rgba(255,255,255,0.19);
    overflow: hidden; margin-bottom: 10px; touch-action: none;
  }
  body.light-surface .pad-wrap {
    background: rgba(250,252,255,0.82); border-color: rgba(25,35,50,0.25);
  }
  .pad-wrap.drag-lock { border-color: rgb(255, 198, 60); }
  #padCanvas { width: 100%; height: 100%; display: block; }

  .pad-actions { display: grid; grid-template-columns: 1fr 1fr 54px; gap: 8px; margin-bottom: 10px; }
  .pad-btn {
    height: 50px; border-radius: 16px; border: 1px solid var(--neutral-rim);
    background: var(--neutral-fill); color: var(--ink);
    font-size: 13px; font-weight: 500; display: flex; align-items: center; justify-content: center;
  }
  .kb-bar { display: none; gap: 8px; align-items: center; margin-bottom: 10px; }
  .kb-bar.open { display: flex; }
  .kb-pill {
    flex: 1; height: 44px; display: flex; align-items: center;
    background: rgba(255,255,255,0.18); border: 1px solid rgba(255,255,255,0.22);
    border-radius: 22px; padding: 0 10px 0 14px;
  }
  body.light-surface .kb-pill { background: rgba(255,255,255,0.9); border-color: rgba(16,20,28,0.16); }
  .kb-pill input {
    flex: 1; background: none; border: none; outline: none; color: var(--ink); font-size: 15px;
  }
  .kb-pill input::placeholder { color: var(--muted); }
  .kb-clear { font-size: 20px; color: var(--muted); padding: 4px 6px; cursor: pointer; }
  .kb-send {
    height: 44px; border-radius: 22px; border: none; padding: 0 18px;
    background: #fff; color: rgb(14,16,20); font-weight: 600; font-size: 13px; cursor: pointer;
  }
  body.light-surface .kb-send { background: rgb(18,20,26); color: #fff; }

  .clip3 { display: grid; grid-template-columns: repeat(3, 1fr); gap: 6px; margin-bottom: 12px; }
  .h-btn {
    height: 40px; border-radius: 14px; border: 1px solid var(--neutral-rim);
    background: var(--neutral-fill); color: var(--ink);
    display: flex; align-items: center; justify-content: center; gap: 6px;
    font-size: 11.5px; font-weight: 500;
  }
  .sec-cap { font-size: 12px; color: var(--muted); margin-bottom: 6px; }
  .seg4 { display: grid; grid-template-columns: repeat(4, 1fr); gap: 5px; margin-bottom: 10px; }
  .seg-btn {
    padding: 9px 4px; border-radius: 10px; border: none;
    background: var(--row-fill); color: var(--ink);
    font-size: 11.5px; font-weight: 500; cursor: pointer;
  }
  .seg-btn.sel { background: var(--accent); color: rgb(8,12,16); font-weight: 600; }

  /* LiquidToggleView replica */
  .toggle-row {
    display: flex; align-items: center; justify-content: space-between;
    padding: 7px 0 3px; font-size: 13px; color: var(--ink);
  }
  .liq-switch {
    position: relative; width: 50px; height: 30px; border-radius: 99px;
    background: rgba(236, 240, 248, 0.29);
    border: 1px solid rgba(0, 0, 0, 0.12);
    transition: background 0.25s ease; cursor: pointer; flex-shrink: 0;
  }
  body.light-surface .liq-switch { background: rgba(22, 26, 34, 0.18); }
  .liq-switch.on { background: var(--accent); }
  .liq-switch .knob {
    position: absolute; top: 2px; left: 2px; width: 24px; height: 24px; border-radius: 50%;
    background: #fff; border: 1px solid rgba(255,255,255,0.7);
    box-shadow: 0 2px 5px rgba(0,0,0,0.22);
    transition: transform 0.25s cubic-bezier(0.22, 1, 0.36, 1);
  }
  .liq-switch.on .knob { transform: translateX(20px); }

  /* APPS TAB */
  .apps-hdr { display: flex; align-items: center; justify-content: space-between; margin-bottom: 12px; }
  .apps-hdr-title { font-size: 15px; font-weight: 600; }
  .pill-mini {
    height: 36px; padding: 0 11px; border-radius: 14px;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim);
    color: var(--ink); display: inline-flex; align-items: center; gap: 6px;
    font-size: 11px; font-weight: 500;
  }
  .deck-split { display: flex; gap: 10px; align-items: center; }
  .apps-grid { flex: 1; display: grid; grid-template-columns: repeat(3, 1fr); gap: 9px; }
  .deck-key {
    height: 100px; border-radius: 18px; padding: 10px 6px;
    background: rgba(255,255,255,0.08); border: 1px solid rgba(255,255,255,0.13);
    display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 7px;
    color: var(--muted);
  }
  .deck-key.cfg {
    background: var(--neutral-fill); color: var(--ink);
  }
  body.deck-landscape .deck-key { height: 86px; }
  .deck-badge {
    width: 44px; height: 44px; border-radius: 12px;
    border: 1px solid rgba(255,255,255,0.22);
    display: flex; align-items: center; justify-content: center; color: #fff;
    overflow: hidden;
  }
  .deck-badge img { width: 100%; height: 100%; object-fit: cover; border-radius: 10px; }
  .deck-lbl {
    width: 100%; text-align: center; font-size: 11px; font-weight: 500;
    white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  }
  .deck-sidebar { display: none; width: 138px; flex-direction: column; gap: 7px; }
  body.deck-landscape .top-pill-wrap,
  body.deck-landscape .bottom-dock-wrap,
  body.deck-landscape .apps-hdr,
  body.deck-landscape #btnPinApp { display: none; }
  body.deck-landscape .deck-sidebar { display: flex; }
  .side-btn {
    height: 44px; border-radius: 14px; border: 1px solid var(--neutral-rim);
    background: var(--neutral-fill); color: var(--ink); padding: 0 10px;
    display: flex; align-items: center; gap: 7px; font-size: 11px; font-weight: 500;
  }
  .btn-primary-full {
    width: 100%; height: 44px; border-radius: 14px; margin-top: 14px; border: none;
    background: var(--accent); color: rgb(9,11,14);
    display: flex; align-items: center; justify-content: center; gap: 8px;
    font-size: 12.5px; font-weight: 600;
  }

  /* MODES TAB */
  .mode-seg {
    display: grid; grid-template-columns: repeat(4, 1fr); gap: 4px; padding: 4px;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim);
    border-radius: 16px; margin-bottom: 14px;
  }
  .mode-seg button {
    padding: 9px 4px; border-radius: 12px; border: none;
    background: transparent; color: var(--muted);
    font-size: 12.5px; font-weight: 500; cursor: pointer;
  }
  .mode-seg button.sel {
    background: rgba(255,255,255,0.26); color: #fff;
  }
  body.light-surface .mode-seg button.sel { background: rgb(18,20,26); color: #fff; }
  .grid3 { display: grid; grid-template-columns: repeat(3, 1fr); gap: 9px; }
  .grid2 { display: grid; grid-template-columns: repeat(2, 1fr); gap: 9px; }
  .deck-tile {
    height: 92px; border-radius: 18px; padding: 8px;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim);
    color: var(--ink); display: flex; flex-direction: column;
    align-items: center; justify-content: center; gap: 8px;
    font-size: 11.5px; font-weight: 500;
  }
  .deck-tile.rec-on {
    background: rgba(212,66,66,0.48); border-color: rgba(255,130,130,0.4); color: rgb(255,138,132);
  }
  .deck-tile.danger {
    background: var(--danger-bg); border-color: var(--danger-rim); color: var(--danger-ink);
  }
  .present-clock {
    text-align: center; font-size: 42px; font-weight: 600;
    letter-spacing: -0.025em; padding: 10px 0 16px;
  }
  .present-hero {
    height: 168px; width: 100%; border-radius: 22px; margin-bottom: 12px;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim);
    color: var(--ink); display: flex; flex-direction: column;
    align-items: center; justify-content: center; gap: 16px;
    font-size: 13.5px; font-weight: 500;
  }
  .present-row4 { display: grid; grid-template-columns: repeat(4, 1fr); gap: 8px; }
  .present-row4 .deck-tile { height: 84px; font-size: 10.5px; }

  /* PC TAB */
  .pc-heading {
    font-size: 22px; font-weight: 600; letter-spacing: -0.022em;
    padding: 2px 2px 10px;
  }
  .power-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; }
  .hold-tile {
    position: relative; height: 88px; border-radius: 18px; overflow: hidden;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim);
    display: flex; flex-direction: column; align-items: center; justify-content: center;
    gap: 10px; font-size: 12px; font-weight: 500; cursor: pointer; touch-action: manipulation;
  }
  .hold-tile .hold-bar {
    position: absolute; left: 14px; right: 14px; bottom: 7px; height: 2.5px;
    border-radius: 99px; background: rgba(255,255,255,0.08); overflow: hidden;
  }
  body.light-surface .hold-tile .hold-bar { background: rgba(18,24,32,0.09); }
  .hold-tile .hold-fill { height: 100%; width: 0%; border-radius: 99px; transition: none; }
  .hint-cap { font-size: 11.5px; color: var(--muted); line-height: 1.38; padding: 8px 2px 14px; }

  .look-pill {
    display: grid; grid-template-columns: repeat(4, 1fr); gap: 4px; padding: 4px;
    background: var(--neutral-fill); border: 1px solid var(--neutral-rim); border-radius: 16px;
  }
  .look-pill button {
    padding: 9px 4px; border-radius: 12px; border: none;
    background: transparent; color: var(--muted); font-size: 12px; font-weight: 500; cursor: pointer;
  }
  .look-pill button.sel { background: rgba(255,255,255,0.26); color: #fff; }
  body.light-surface .look-pill button.sel { background: rgb(16,18,22); color: #fff; }

  .forget-btn {
    width: 100%; height: 48px; border-radius: 16px; margin-bottom: 16px;
    background: var(--danger-bg); border: 1px solid var(--danger-rim); color: var(--danger-ink);
    display: flex; align-items: center; justify-content: center; gap: 8px;
    font-size: 12.5px; font-weight: 500;
  }
  .card-hdr { font-size: 14px; font-weight: 600; letter-spacing: -0.01em; margin: 12px 0 8px; }
  .card-hdr-row { display: flex; align-items: center; justify-content: space-between; margin: 12px 0 6px; }
  .grad5 { display: grid; grid-template-columns: repeat(5, 1fr); gap: 4px; margin: 6px 0 10px; }
  .grad5 button {
    padding: 8px 2px; border-radius: 10px; border: none;
    background: var(--row-fill); color: var(--muted); font-size: 10.5px; font-weight: 500;
  }
  .grad5 button.sel { background: var(--accent); color: rgb(10,12,16); font-weight: 600; }
  .summary-text { font-size: 11.5px; color: var(--muted); line-height: 1.45; margin-top: 10px; }
  .otp-in {
    width: 100%; border-radius: 12px; border: 1px solid var(--neutral-rim);
    background: var(--row-fill); color: var(--ink);
    padding: 10px 12px; font-size: 16px; outline: none; margin-bottom: 9px;
  }
  .otp-btns { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; }
  .otp-btn {
    padding: 10px; border-radius: 14px; border: 1px solid var(--neutral-rim);
    background: var(--neutral-fill); color: var(--ink); font-size: 12.5px; font-weight: 600; text-align: center;
  }
  .otp-btn.primary { background: rgb(239,237,232); color: rgb(12,12,14); border-color: transparent; }
  .code-snippet {
    font-family: ui-monospace, Menlo, monospace; font-size: 10.5px; color: var(--muted);
    background: rgba(0,0,0,0.24); border-radius: 10px; padding: 8px 10px;
    margin-top: 8px; word-break: break-all;
  }
  .ver-footer {
    text-align: center; font-size: 11.5px; font-weight: 500; letter-spacing: 0.02em;
    color: var(--muted); padding: 14px 0 22px;
  }

  /* Kyant0-style Sliding Liquid Glass Bottom Bar */
  .bottom-dock-wrap { flex-shrink: 0; padding-top: 8px; }
  .bottom-dock {
    position: relative; width: 100%; height: 62px; border-radius: 31px;
    background: var(--dock-bg);
    backdrop-filter: blur(var(--blur)); -webkit-backdrop-filter: blur(var(--blur));
    border: 1px solid var(--dock-rim);
    box-shadow: 0 10px 28px rgba(0,0,0,0.34), inset 0 1px 0 rgba(255,255,255,0.28);
    padding: 5px 6px;
    display: grid; grid-template-columns: repeat(5, 1fr);
    touch-action: none; user-select: none; overflow: hidden;
  }
  .dock-pill {
    position: absolute; top: 5px; bottom: 5px; left: 6px;
    border-radius: 26px;
    background: var(--dock-pill-bg);
    border: 1px solid var(--dock-pill-rim);
    box-shadow: 0 2px 10px rgba(0,0,0,0.16);
    pointer-events: none;
    will-change: transform;
  }
  .dock-item {
    position: relative; z-index: 1;
    display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 3px;
    color: var(--muted); font-size: 9.5px; font-weight: 500; letter-spacing: 0.04em;
    cursor: pointer; pointer-events: none;
  }
  .dock-item.active { color: var(--ink); }
  .dock-item.active svg.ico { color: var(--accent); stroke-width: 2.15; transform: scale(1.06); }

  /* PIN Screen & Modals */
  .pin-overlay {
    position: fixed; inset: 0; z-index: 50; background: rgba(9,10,14,0.88);
    backdrop-filter: blur(22px); -webkit-backdrop-filter: blur(22px);
    display: none; align-items: center; justify-content: center; padding: 20px;
  }
  .pin-overlay.open { display: flex; }
  .modal-back {
    position: fixed; inset: 0; z-index: 60; background: rgba(0,0,0,0.58);
    backdrop-filter: blur(12px); -webkit-backdrop-filter: blur(12px);
    display: none; align-items: flex-end; justify-content: center; padding: 14px;
  }
  .modal-back.open { display: flex; }
  .modal-sheet {
    width: 100%; max-width: 440px; border-radius: 24px;
    background: rgb(22, 25, 32); border: 1px solid rgba(255,255,255,0.2);
    padding: 18px; color: #f5f7fa;
    box-shadow: 0 20px 50px rgba(0,0,0,0.6);
  }
  body.light-surface .modal-sheet { background: #fff; color: #121318; }
  .toast {
    position: fixed; left: 50%; bottom: calc(env(safe-area-inset-bottom) + 86px);
    transform: translate(-50%, 10px); opacity: 0; pointer-events: none;
    background: rgba(16,18,24,0.92); color: #fff; border: 1px solid rgba(255,255,255,0.18);
    padding: 9px 16px; border-radius: 99px; font-size: 12.5px; font-weight: 500;
    z-index: 80; transition: opacity 0.18s, transform 0.18s;
  }
  .toast.show { opacity: 1; transform: translate(-50%, 0); }
</style>
</head>
<body>
<div id="ambientBackdrop"></div>
<canvas id="waveCanvas"></canvas>

<div class="app-shell">
  <!-- Top Dynamic-Island Pill -->
  <div class="top-pill-wrap">
    <div class="top-pill" id="topPill" onclick="onTopPillClick()">
      <span class="status-dot" id="topDot"></span>
      <span id="topStatus">{{safePc}}</span>
    </div>
  </div>

  <div class="ios-install-bar" id="iosTip">
    Install as an App: tap Safari <strong>Share</strong> &rarr; <strong>Add to Home Screen</strong>
  </div>
  <div class="banner-notice" id="bannerNotice"></div>

  <div class="scroll-host">
    <!-- TAB 0: NOW -->
    <div class="tab-pane active" id="tab-0">
      <div class="now-wrap">
        <div class="art-card" id="nowArtCard">
          <img id="nowArtImg" alt="">
          <div class="art-fallback" id="nowArtIcon"></div>
        </div>
        <div class="media-title" id="mediaTitle">Nothing playing</div>
        <div class="media-artist" id="mediaArtist">Play music or video on your PC</div>

        <div class="liq-slider" id="seekSlider" style="margin-top:16px">
          <div class="liq-track"><div class="liq-fill" id="seekFill" style="width:0%"></div><div class="liq-thumb" id="seekThumb" style="left:0%"></div></div>
        </div>
        <div class="time-row tnum"><span id="mediaTime">0:00</span><span id="mediaDur">0:00</span></div>

        <div class="transport">
          <div class="circle-btn circle-side pressable" id="btnPrev" onclick="act('prev')"></div>
          <div class="circle-btn circle-play pressable" id="btnPlayPause" onclick="togglePlay()"></div>
          <div class="circle-btn circle-side pressable" id="btnNext" onclick="act('next')"></div>
        </div>

        <div class="vol-row">
          <div class="circle-btn vol-btn pressable" id="btnMuteVol" onclick="toggleMuteOut()"></div>
          <div class="liq-slider" id="volSlider" style="flex:1">
            <div class="liq-track"><div class="liq-fill" id="volFill" style="width:50%"></div><div class="liq-thumb" id="volThumb" style="left:50%"></div></div>
          </div>
          <div class="vol-val tnum" id="volLabel">--</div>
        </div>

        <div class="stats-row">
          <div class="stat-card"><div class="stat-val tnum" id="nowCpu">0%</div><div class="stat-sub" id="nowCpuSub">CPU</div></div>
          <div class="stat-card"><div class="stat-val tnum" id="nowGpu">0%</div><div class="stat-sub" id="nowGpuSub">GPU</div></div>
          <div class="stat-card"><div class="stat-val tnum" id="nowRam">0%</div><div class="stat-sub">RAM</div></div>
        </div>

        <div class="glass-card" style="width:100%">
          <div class="w-tabs" id="nowWidgetTabs"></div>
          <div id="nowWidgetContent"></div>
        </div>
      </div>
    </div>

    <!-- TAB 1: PAD -->
    <div class="tab-pane" id="tab-1">
      <div class="pad-wrap" id="padWrap"><canvas id="padCanvas"></canvas></div>

      <div class="pad-actions">
        <div class="pad-btn pressable" onclick="padCmd('lclick')">Left</div>
        <div class="pad-btn pressable" onclick="padCmd('rclick')">Right</div>
        <div class="pad-btn pressable" id="btnKbToggle" onclick="toggleKbRow()"></div>
      </div>

      <div class="kb-bar" id="kbBar">
        <div class="kb-pill">
          <input id="padTypeIn" placeholder="Type to PC" onkeydown="if(event.key==='Enter')sendPadText()">
          <span class="kb-clear" onclick="document.getElementById('padTypeIn').value=''">&times;</span>
        </div>
        <button class="kb-send pressable" onclick="sendPadText()">Send</button>
      </div>

      <div class="glass-card">
        <div class="clip3" id="padClipRow"></div>
        <div class="sec-cap">Pointer speed</div>
        <div class="seg4" id="padSpeedRow"></div>
        <div class="sec-cap">Two-finger scroll speed</div>
        <div class="seg4" id="scrollSpeedRow"></div>
        <div class="toggle-row"><span>Dot-matrix pointer trail</span><div class="liq-switch" id="swTrail" onclick="togglePref('trail')"><div class="knob"></div></div></div>
        <div class="toggle-row"><span>Subtle touch haptics</span><div class="liq-switch" id="swHaptics" onclick="togglePref('haptics')"><div class="knob"></div></div></div>
      </div>
    </div>

    <!-- TAB 2: APPS -->
    <div class="tab-pane" id="tab-2">
      <div class="glass-card">
        <div class="apps-hdr">
          <div class="apps-hdr-title">Stream Deck</div>
          <div class="pill-mini pressable" id="btnLandscape" onclick="toggleDeckFullscreen()"></div>
        </div>
        <div class="deck-split">
          <div class="apps-grid" id="appsGrid"></div>
          <div class="deck-sidebar" id="deckSidebar"></div>
        </div>
        <button class="btn-primary-full pressable" id="btnPinApp" onclick="openPinAppModal()"></button>
      </div>
    </div>

    <!-- TAB 3: MODES -->
    <div class="tab-pane" id="tab-3">
      <div class="mode-seg" id="modeSeg">
        <button class="sel" onclick="switchModeSub(0)">Game</button>
        <button onclick="switchModeSub(1)">Present</button>
        <button onclick="switchModeSub(2)">Movie</button>
        <button onclick="switchModeSub(3)">Work</button>
      </div>
      <div id="modeSubHost"></div>
    </div>

    <!-- TAB 4: PC -->
    <div class="tab-pane" id="tab-4">
      <div class="pc-heading" id="pcHeading">{{safePc}}</div>

      <div class="stats-row" style="margin-top:0;margin-bottom:14px">
        <div class="stat-card"><div class="stat-val tnum" id="pcCpu">0%</div><div class="stat-sub" id="pcCpuSub">CPU</div></div>
        <div class="stat-card"><div class="stat-val tnum" id="pcGpu">0%</div><div class="stat-sub" id="pcGpuSub">GPU</div></div>
        <div class="stat-card"><div class="stat-val tnum" id="pcRam">0%</div><div class="stat-sub">RAM</div></div>
      </div>

      <div class="sec-cap">Power</div>
      <div class="power-grid" id="powerGrid"></div>
      <div class="hint-cap">
        Restart and Shut down wait 30 seconds on the PC, so you can save your work. Hold to use them.
        <span id="abortShutdownLink" style="display:inline-block;margin-left:6px;color:var(--accent);text-decoration:underline;cursor:pointer" onclick="act('power_abort');toast('Shutdown / Restart cancelled')">Abort timer</span>
      </div>

      <div class="sec-cap">Look</div>
      <div class="look-pill" id="lookPill">
        <button onclick="setLookMode('Frosted')">Frosted</button>
        <button onclick="setLookMode('Auto')">Auto</button>
        <button onclick="setLookMode('Dark')">Dark</button>
        <button onclick="setLookMode('Light')">Light</button>
      </div>
      <div class="hint-cap">Frosted shows what's playing behind the deck. Auto follows your phone's dark mode.</div>

      <div class="forget-btn pressable" id="btnForgetPc" onclick="confirmForgetPc()"></div>

      <div class="glass-card">
        <div style="display:flex;gap:8px;margin-bottom:8px">
          <button class="btn-primary-full pressable" style="margin-top:0;flex:1;background:linear-gradient(135deg,#38bdf8,#6366f1);color:#fff" onclick="window.location.href='/ios/monitor?tok='+encodeURIComponent(tok)">Use Phone as Second Monitor</button>
        </div>
        <div style="display:flex;gap:8px;margin-bottom:8px">
          <button class="btn-primary-full pressable" style="margin-top:0;flex:1" id="btnWakePc" onclick="wakePcInfo()"></button>
        </div>
        <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-bottom:8px">
          <div class="h-btn pressable" onclick="act('clean_ram');toast('Cleaning PC RAM...')">Clean RAM <span id="ramFreePill" style="color:var(--muted)"></span></div>
          <div class="h-btn pressable" onclick="act('clean_storage');toast('Cleaning PC Temp files...')">Clean Temp</div>
        </div>

        <div class="card-hdr">PC Shelf</div>
        <div id="pcShelfBox"></div>

        <div class="card-hdr">PC Clipboard &middot; tap to copy</div>
        <div id="pcClipBox"></div>
        <div style="display:flex;gap:8px;margin-top:6px">
          <input class="otp-in" id="pcClipIn" style="margin:0;flex:1" placeholder="Send text to PC clipboard..." onkeydown="if(event.key==='Enter')sendPcClip()">
          <button class="h-btn pressable" style="padding:0 14px;width:auto" onclick="sendPcClip()">Send</button>
        </div>

        <div class="card-hdr-row">
          <span class="card-hdr" style="margin:0">PC To-Do</span>
          <span class="pill-mini pressable" style="height:30px" id="btnAddTodo" onclick="openAddTodoModal()"></span>
        </div>
        <div id="pcTodoBox"></div>
      </div>

      <div class="glass-card">
        <div class="sec-cap">Background tint</div>
        <div class="grad5" id="grad5"></div>
        <div class="toggle-row"><span>Lock-screen media notification</span><div class="liq-switch" id="swMediaNotif" onclick="togglePref('mediaNotif')"><div class="knob"></div></div></div>
        <div class="toggle-row"><span>Smooth audio wave backdrop (Now)</span><div class="liq-switch" id="swAudioWave" onclick="togglePref('audioWave')"><div class="knob"></div></div></div>
        <div class="toggle-row"><span>Reflect playing music color</span><div class="liq-switch" id="swSyncColor" onclick="togglePref('syncColor')"><div class="knob"></div></div></div>
        <div class="toggle-row"><span>Mirror phone notifications to PC notch</span><div class="liq-switch" id="swNotifMirror" onclick="togglePref('notifMirror')"><div class="knob"></div></div></div>
        <div class="hint-cap" style="padding:2px 0 4px">Verification codes always appear on your PC notch even when phone notification mirroring is off.</div>
        <div class="summary-text" id="pairedSummary">Connecting to Windows PC...</div>
      </div>

      <div class="glass-card">
        <div style="font-size:14px;font-weight:600;margin-bottom:6px">Verification Codes (SMS &amp; All Emails)</div>
        <div style="font-size:12px;color:var(--muted);line-height:1.4;margin-bottom:10px" id="otpStatusLine">
          Send an SMS/Email code straight to your PC notch (auto-copied on PC), or automate it with Apple Shortcuts.
        </div>
        <input class="otp-in" id="otpIn" placeholder="Paste code or message (e.g. 482910)...">
        <div class="otp-btns">
          <div class="otp-btn primary pressable" onclick="sendManualOtp(true)">Sync Now / Copy</div>
          <div class="otp-btn pressable" onclick="sendTestCode()">Send Test Code</div>
        </div>
        <div class="otp-btn pressable" style="margin-top:8px" onclick="sendManualOtp(false)">Mirror as Phone Notification</div>
        <div class="code-snippet" id="shortcutUrl">Shortcut Webhook: loading...</div>
        <div style="margin-top:6px;display:flex;justify-content:flex-end">
          <span class="pill-mini pressable" style="height:28px;font-size:11px" onclick="copyShortcutUrl()">Copy Shortcuts URL</span>
        </div>
      </div>

      <div class="ver-footer">OpenPixel Deck &middot; iOS Beta</div>
    </div>
  </div>

  <!-- Kyant0-style Sliding Liquid Glass Bottom Dock -->
  <div class="bottom-dock-wrap">
    <div class="bottom-dock" id="bottomDock">
      <div class="dock-pill" id="dockPill"></div>
    </div>
  </div>
</div>

<!-- Pairing PIN Overlay -->
<div class="pin-overlay" id="pinOverlay">
  <div class="glass-card" style="width:100%;max-width:340px;text-align:center;padding:24px 18px">
    <div style="font-size:18px;font-weight:600;margin-bottom:6px">Pair with Windows PC</div>
    <div style="font-size:12.5px;color:var(--muted);margin-bottom:14px">Enter the 6-digit code shown in OpenPixel's Phone tab</div>
    <input id="pinInput" type="tel" maxlength="6" placeholder="000000" style="width:180px;text-align:center;font-size:26px;letter-spacing:6px;padding:10px;border-radius:14px;border:1px solid var(--card-rim);background:rgba(0,0,0,0.35);color:#fff;margin-bottom:12px">
    <button class="btn-primary-full pressable" style="margin-top:0" onclick="submitPin()">Connect</button>
    <div id="pinErr" style="color:var(--danger-ink);font-size:12px;margin-top:8px"></div>
  </div>
</div>

<!-- Reusable Frosted Action Modal -->
<div class="modal-back" id="modalBack" onclick="if(event.target===this)closeModal()">
  <div class="modal-sheet" id="modalSheet"></div>
</div>

<div class="toast" id="toastEl"></div>

<script>
const IS_LOCAL = {{localFlag}};
let tok = '{{safeTok}}' || new URLSearchParams(location.search).get('tok') || localStorage.getItem('op_ios_tok') || '';
if (tok) {
  localStorage.setItem('op_ios_tok', tok);
  const ml = document.getElementById('manifestLink');
  if (ml) ml.href = '/ios/manifest.json?tok=' + encodeURIComponent(tok);
}
if (location.search.includes('pin=') || location.search.includes('tok=')) history.replaceState(null, '', '/ios');

const isIosSafari = /iPhone|iPad|iPod/i.test(navigator.userAgent) && !window.navigator.standalone;
if (isIosSafari) document.getElementById('iosTip').style.display = 'block';

/* Exact 24x24 vector SVG paths from Android Icons.java */
const ICONS = {
  'play': '<polygon class="f" points="7.8,5.1 19,12 7.8,18.9"/>',
  'pause': '<rect class="f" x="7.4" y="5.2" width="3.6" height="13.6" rx="1.4"/><rect class="f" x="13" y="5.2" width="3.6" height="13.6" rx="1.4"/>',
  'prev': '<rect class="f" x="5.8" y="5.6" width="2.1" height="12.8" rx="1"/><polygon class="f" points="18.4,5.7 9.9,12 18.4,18.3"/>',
  'next': '<rect class="f" x="16.1" y="5.6" width="2.1" height="12.8" rx="1"/><polygon class="f" points="5.6,5.7 14.1,12 5.6,18.3"/>',
  'volume': '<polygon points="4,9.2 7.2,9.2 11.2,5.2 11.2,18.8 7.2,14.8 4,14.8"/><path d="M13.6 8.3a5 5 0 0 1 0 7.4"/><path d="M16.4 5.5a8.8 8.8 0 0 1 0 13"/>',
  'volume-off': '<polygon points="4,9.2 7.2,9.2 11.2,5.2 11.2,18.8 7.2,14.8 4,14.8"/><line x1="15" y1="9.4" x2="19.4" y2="13.8"/><line x1="19.4" y1="9.4" x2="15" y2="13.8"/>',
  'mic': '<rect x="9" y="2.6" width="6" height="9.8" rx="3"/><path d="M6.2 11.5a5.8 5.8 0 0 0 11.6 0"/><line x1="12" y1="16.4" x2="12" y2="20.2"/><line x1="8.8" y1="20.2" x2="15.2" y2="20.2"/>',
  'mic-off': '<rect x="9" y="2.6" width="6" height="9.8" rx="3"/><path d="M6.2 11.5a5.8 5.8 0 0 0 11.6 0"/><line x1="12" y1="16.4" x2="12" y2="20.2"/><line x1="8.8" y1="20.2" x2="15.2" y2="20.2"/><line x1="4.4" y1="3.4" x2="19.6" y2="20.6"/>',
  'music': '<line x1="5" y1="10" x2="5" y2="14"/><line x1="8.5" y1="6.4" x2="8.5" y2="17.6"/><line x1="12" y1="8.8" x2="12" y2="15.2"/><line x1="15.5" y1="4.8" x2="15.5" y2="19.2"/><line x1="19" y1="10.6" x2="19" y2="13.4"/>',
  'trackpad': '<rect x="3.4" y="5.4" width="17.2" height="13.2" rx="3.4"/><circle class="f" cx="12" cy="13.4" r="2.2"/>',
  'grid': '<rect x="4" y="4" width="6.8" height="6.8" rx="2.2"/><rect x="13.2" y="4" width="6.8" height="6.8" rx="2.2"/><rect x="4" y="13.2" width="6.8" height="6.8" rx="2.2"/><rect x="13.2" y="13.2" width="6.8" height="6.8" rx="2.2"/>',
  'layers': '<rect x="3.4" y="4.6" width="17.2" height="3.8" rx="1.9"/><rect x="3.4" y="10.1" width="13.8" height="3.8" rx="1.9"/><rect x="3.4" y="15.6" width="17.2" height="3.8" rx="1.9"/>',
  'monitor': '<rect x="3.2" y="4.6" width="17.6" height="11.8" rx="2.4"/><line x1="12" y1="16.4" x2="12" y2="19.8"/><line x1="8.6" y1="19.8" x2="15.4" y2="19.8"/>',
  'clipboard': '<rect x="5.8" y="4.6" width="12.4" height="15.8" rx="2.8"/><rect x="9.4" y="2.8" width="5.2" height="3.6" rx="1.4"/><line x1="9.2" y1="11.2" x2="14.8" y2="11.2"/><line x1="9.2" y1="14.8" x2="14.8" y2="14.8"/>',
  'file': '<polygon points="6.4,3.6 13.6,3.6 17.8,7.8 17.8,20.4 6.4,20.4"/><polyline points="13.6,3.6 13.6,7.8 17.8,7.8"/>',
  'square': '<rect x="4" y="4" width="16" height="16" rx="4.6"/>',
  'check-square': '<rect x="3.8" y="3.8" width="16.4" height="16.4" rx="4.8"/><polyline points="8,12.2 11,15.2 16.2,9.4"/>',
  'bookmark': '<polygon points="7,4.2 17,4.2 17,20.2 12,16.2 7,20.2"/>',
  'expand': '<polyline points="4,9.5 4,4 9.5,4"/><polyline points="14.5,4 20,4 20,9.5"/><polyline points="20,14.5 20,20 14.5,20"/><polyline points="9.5,20 4,20 4,14.5"/>',
  'collapse': '<polyline points="9.5,4 9.5,9.5 4,9.5"/><polyline points="14.5,4 14.5,9.5 20,9.5"/><polyline points="9.5,20 9.5,14.5 4,14.5"/><polyline points="14.5,20 14.5,14.5 20,14.5"/>',
  'close': '<line x1="6.4" y1="6.4" x2="17.6" y2="17.6"/><line x1="17.6" y1="6.4" x2="6.4" y2="17.6"/>',
  'plus': '<line x1="12" y1="5.6" x2="12" y2="18.4"/><line x1="5.6" y1="12" x2="18.4" y2="12"/>',
  'camera': '<rect x="3.2" y="7" width="17.6" height="13" rx="3.2"/><polyline points="8.6,7 10,4.2 14,4.2 15.4,7"/><circle cx="12" cy="13.4" r="3.4"/>',
  'gamepad': '<rect x="2.6" y="8.2" width="18.8" height="10.2" rx="5"/><line x1="6.8" y1="13.3" x2="10.6" y2="13.3"/><line x1="8.7" y1="11.4" x2="8.7" y2="15.2"/><circle cx="15.7" cy="12.5" r="1.2"/><circle cx="18.3" cy="14.5" r="1.1"/>',
  'record': '<circle cx="12" cy="12" r="8"/><circle class="f" cx="12" cy="12" r="3.9"/>',
  'present': '<rect x="3.2" y="4.4" width="17.6" height="11.2" rx="2.2"/><line x1="12" y1="15.6" x2="12" y2="19.4"/><line x1="8.8" y1="19.4" x2="15.2" y2="19.4"/><line x1="7.6" y1="13" x2="7.6" y2="10.6"/><line x1="12" y1="13" x2="12" y2="8.6"/><line x1="16.4" y1="13" x2="16.4" y2="11.2"/>',
  'film': '<rect x="2.8" y="5.2" width="18.4" height="13.6" rx="2.6"/><line x1="7.6" y1="5.2" x2="7.6" y2="18.8"/><line x1="16.4" y1="5.2" x2="16.4" y2="18.8"/>',
  'lock': '<rect x="5" y="10.4" width="14" height="9.8" rx="3"/><path d="M7.6 10.4V7.8a4.4 4.4 0 0 1 8.8 0v2.6"/><circle class="f" cx="12" cy="15" r="1.3"/><line x1="12" y1="15.4" x2="12" y2="17.4"/>',
  'moon': '<path class="f" d="M19.2 14.3A7.8 7.8 0 0 1 9.7 4.8a8 8 0 1 0 9.5 9.5z"/>',
  'restart': '<path d="M19.4 12a7.4 7.4 0 1 1-2.2-5.2"/><polygon class="f" points="14,2.8 19.6,5.6 14.4,8.6"/>',
  'power': '<path d="M17.2 6.8a7.2 7.2 0 1 1-10.4 0"/><line x1="12" y1="3.2" x2="12" y2="11.4"/>',
  'copy': '<path d="M15.6 3.4H5.4a2 2 0 0 0-2 2v10.2"/><rect x="8.4" y="8.4" width="12" height="12" rx="2.6"/>',
  'paste': '<rect x="5.8" y="4.6" width="12.4" height="15.8" rx="2.8"/><rect x="9.4" y="2.8" width="5.2" height="3.6" rx="1.4"/><rect x="8.8" y="9.6" width="6.4" height="7.8" rx="1.4"/>',
  'undo': '<line x1="19" y1="12" x2="5.2" y2="12"/><polyline points="10.8,5.8 5,12 10.8,18.2"/>',
  'keyboard': '<rect x="2.6" y="6.2" width="18.8" height="11.6" rx="2.6"/><circle class="f" cx="6" cy="9.6" r="1"/><circle class="f" cx="9.2" cy="9.6" r="1"/><circle class="f" cx="12.4" cy="9.6" r="1"/><circle class="f" cx="15.6" cy="9.6" r="1"/><circle class="f" cx="18.8" cy="9.6" r="1"/><line x1="9.2" y1="13.4" x2="14.8" y2="13.4"/>',
  'chevron-left': '<polyline points="14.4,5.6 9,12 14.4,18.4"/>',
  'chevron-right': '<polyline points="9.6,5.6 15,12 9.6,18.4"/>'
};
function ico(name, sz = 20) {
  return `<svg class="ico" width="${sz}" height="${sz}" viewBox="0 0 24 24">${ICONS[name] || ''}</svg>`;
}

/* Preferences matching Android SecurePairingStore */
const prefs = {
  look: localStorage.getItem('op_look') || 'Frosted',
  grad: localStorage.getItem('op_grad') || 'None',
  padSpeed: parseInt(localStorage.getItem('op_pad_spd') || '1', 10),
  scrollSpeed: parseInt(localStorage.getItem('op_scr_spd') || '1', 10),
  trail: localStorage.getItem('op_trail') !== '0',
  haptics: localStorage.getItem('op_haptics') !== '0',
  mediaNotif: localStorage.getItem('op_mnotif') !== '0',
  audioWave: localStorage.getItem('op_wave') !== '0',
  syncColor: localStorage.getItem('op_sync') !== '0',
  notifMirror: localStorage.getItem('op_nmirror') !== '0'
};
function savePrefs() {
  localStorage.setItem('op_look', prefs.look);
  localStorage.setItem('op_grad', prefs.grad);
  localStorage.setItem('op_pad_spd', prefs.padSpeed);
  localStorage.setItem('op_scr_spd', prefs.scrollSpeed);
  localStorage.setItem('op_trail', prefs.trail ? '1' : '0');
  localStorage.setItem('op_haptics', prefs.haptics ? '1' : '0');
  localStorage.setItem('op_mnotif', prefs.mediaNotif ? '1' : '0');
  localStorage.setItem('op_wave', prefs.audioWave ? '1' : '0');
  localStorage.setItem('op_sync', prefs.syncColor ? '1' : '0');
  localStorage.setItem('op_nmirror', prefs.notifMirror ? '1' : '0');
}

/* App State */
let activeTab = 0; // 0=Now, 1=Pad, 2=Apps, 3=Modes, 4=PC
let activeNowWidget = 0; // 0=Clipboard, 1=Files, 2=To-Do
let activeModeSub = 0; // 0=Game, 1=Present, 2=Movie, 3=Work
let deckFullscreen = false;
let presentingActive = false;
let presentStartMs = 0;
let lastState = null;
let isSeeking = false;
let isDraggingVol = false;
let activeAccent = '#2BE4EA';
let lastScSig = '';
let lastAppsSig = '';
let lastModeRec = null;

function toast(msg) {
  const el = document.getElementById('toastEl');
  el.textContent = msg;
  el.classList.add('show');
  clearTimeout(window._tTimer);
  window._tTimer = setTimeout(() => el.classList.remove('show'), 2200);
}
function fmtSec(s) {
  const n = Math.max(0, Math.round(s || 0));
  return `${Math.floor(n / 60)}:${String(n % 60).padStart(2, '0')}`;
}
function esc(str) {
  return String(str || '').replace(/[&<>"']/g, m => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[m]));
}
function haptic() {
  if (prefs.haptics && navigator.vibrate) try { navigator.vibrate(10); } catch {}
}

/* Inject static SVG icons */
document.getElementById('nowArtIcon').innerHTML = ico('music', 46);
document.getElementById('btnPrev').innerHTML = ico('prev', 18);
document.getElementById('btnPlayPause').innerHTML = ico('play', 22);
document.getElementById('btnNext').innerHTML = ico('next', 18);
document.getElementById('btnMuteVol').innerHTML = ico('volume', 16);
document.getElementById('btnKbToggle').innerHTML = ico('keyboard', 19);
document.getElementById('btnPinApp').innerHTML = `${ico('plus', 15)} Pin app to deck`;
document.getElementById('btnForgetPc').innerHTML = `${ico('close', 14)} Forget this PC on this phone`;
document.getElementById('btnWakePc').innerHTML = `${ico('power', 16)} Wake PC (Wake-on-LAN)`;
document.getElementById('btnAddTodo').innerHTML = `${ico('plus', 13)} Add`;
document.getElementById('btnLandscape').innerHTML = `${ico('expand', 14)} Landscape`;

/* 1:1 Interactive Kyant0-style Sliding Liquid Glass Bottom Bar */
const DOCK_ITEMS = [
  { icon: 'music', label: 'Now' },
  { icon: 'trackpad', label: 'Pad' },
  { icon: 'grid', label: 'Apps' },
  { icon: 'layers', label: 'Modes' },
  { icon: 'monitor', label: 'PC' }
];
const dockEl = document.getElementById('bottomDock');
const dockPill = document.getElementById('dockPill');
let dockPos = 0, dockVel = 0, dockTarget = 0, dockDragging = false, dockDragMoved = false, dockDownX = 0, dockLastX = 0, dockLastVx = 0, dockAnimId = 0;

DOCK_ITEMS.forEach((it, idx) => {
  const div = document.createElement('div');
  div.className = 'dock-item' + (idx === 0 ? ' active' : '');
  div.dataset.idx = idx;
  div.innerHTML = `${ico(it.icon, 21)}<span>${it.label}</span>`;
  dockEl.appendChild(div);
});
function layoutDockPill() {
  const pad = 6;
  const w = dockEl.clientWidth - pad * 2;
  const slot = w / 5;
  dockPill.style.width = Math.max(40, slot - 4) + 'px';
  const cx = pad + (dockPos + 0.5) * slot;
  const left = Math.max(pad + 2, Math.min(dockEl.clientWidth - pad - (slot - 4) - 2, cx - (slot - 4) / 2));
  dockPill.style.transform = `translate3d(${left - pad}px, 0, 0) scale(${dockDragging ? 1.015 : 1})`;
  const nearest = Math.max(0, Math.min(4, Math.round(dockPos)));
  dockEl.querySelectorAll('.dock-item').forEach((el, i) => el.classList.toggle('active', i === nearest));
}
function tickDockSpring() {
  if (!dockDragging) {
    const k = 280, d = 26, dt = 0.016;
    const f = -k * (dockPos - dockTarget) - d * dockVel;
    dockVel += f * dt;
    dockPos += dockVel * dt;
    layoutDockPill();
    if (Math.abs(dockPos - dockTarget) > 0.002 || Math.abs(dockVel) > 0.01) {
      dockAnimId = requestAnimationFrame(tickDockSpring);
    } else {
      dockPos = dockTarget; dockVel = 0; layoutDockPill(); dockAnimId = 0;
    }
  }
}
dockEl.addEventListener('pointerdown', e => {
  dockEl.setPointerCapture(e.pointerId);
  dockDragging = true; dockDragMoved = false; dockDownX = dockLastX = e.clientX; dockLastVx = 0;
  cancelAnimationFrame(dockAnimId); dockAnimId = 0;
});
dockEl.addEventListener('pointermove', e => {
  if (!dockDragging) return;
  const rect = dockEl.getBoundingClientRect();
  const pad = 6, slot = (rect.width - pad * 2) / 5;
  if (Math.abs(e.clientX - dockDownX) > 7) dockDragMoved = true;
  dockLastVx = (e.clientX - dockLastX) * 45;
  dockLastX = e.clientX;
  if (dockDragMoved) {
    dockPos = Math.max(0, Math.min(4, (e.clientX - rect.left - pad - slot * 0.5) / slot));
    layoutDockPill();
  }
});
dockEl.addEventListener('pointerup', e => {
  if (!dockDragging) return;
  dockDragging = false;
  const rect = dockEl.getBoundingClientRect();
  const pad = 6, slot = (rect.width - pad * 2) / 5;
  let tgt;
  if (!dockDragMoved) {
    tgt = Math.max(0, Math.min(4, Math.floor((e.clientX - rect.left - pad) / slot)));
  } else {
    const projected = dockPos + (dockLastVx * 0.12) / slot;
    tgt = Math.max(0, Math.min(4, Math.round(projected)));
    dockVel = dockLastVx / slot;
  }
  switchTab(tgt);
});
window.addEventListener('resize', layoutDockPill);
setTimeout(layoutDockPill, 30);

function switchTab(idx) {
  activeTab = idx; dockTarget = idx;
  if (!dockAnimId) dockAnimId = requestAnimationFrame(tickDockSpring);
  for (let i = 0; i < 5; i++) document.getElementById('tab-' + i).classList.toggle('active', i === idx);
  haptic();
}

function onTopPillClick() {
  if (!tok && !IS_LOCAL) {
    document.getElementById('pinOverlay').classList.add('open');
  } else {
    switchTab(4);
  }
}

/* LiquidSliderView bindings for Seek & Volume */
function attachLiquidSlider(el, fillEl, thumbEl, onStart, onMove, onEnd) {
  let active = false;
  const setPct = clientX => {
    const r = el.getBoundingClientRect();
    const pad = 12;
    const p = Math.max(0, Math.min(1, (clientX - r.left - pad) / Math.max(1, r.width - pad * 2)));
    const pct = Math.round(p * 100);
    fillEl.style.width = pct + '%';
    thumbEl.style.left = pct + '%';
    return pct;
  };
  el.addEventListener('pointerdown', e => {
    el.setPointerCapture(e.pointerId);
    active = true; el.classList.add('dragging');
    onStart();
    onMove(setPct(e.clientX));
  });
  el.addEventListener('pointermove', e => {
    if (!active) return;
    onMove(setPct(e.clientX));
  });
  const finish = e => {
    if (!active) return;
    active = false; el.classList.remove('dragging');
    onEnd(setPct(e.clientX));
  };
  el.addEventListener('pointerup', finish);
  el.addEventListener('pointercancel', finish);
}

let lastSeekMs = 0, lastVolMs = 0;
attachLiquidSlider(
  document.getElementById('seekSlider'),
  document.getElementById('seekFill'),
  document.getElementById('seekThumb'),
  () => { isSeeking = true; },
  pct => {
    const dur = lastState?.media?.durSec || 0;
    if (dur > 0) {
      const sec = Math.round(dur * pct / 100);
      document.getElementById('mediaTime').textContent = fmtSec(sec);
      if (performance.now() - lastSeekMs > 120) { lastSeekMs = performance.now(); act('seek', sec); }
    }
  },
  pct => {
    const dur = lastState?.media?.durSec || 0;
    if (dur > 0) act('seek', Math.round(dur * pct / 100));
    isSeeking = false;
  }
);
attachLiquidSlider(
  document.getElementById('volSlider'),
  document.getElementById('volFill'),
  document.getElementById('volThumb'),
  () => { isDraggingVol = true; },
  pct => {
    document.getElementById('volLabel').textContent = pct;
    if (performance.now() - lastVolMs > 85) { lastVolMs = performance.now(); act('vol', pct); }
  },
  pct => {
    document.getElementById('volLabel').textContent = pct;
    act('vol', pct);
    isDraggingVol = false;
  }
);

function togglePlay() {
  haptic();
  if (lastState) {
    lastState.media.isPlaying = !lastState.media.isPlaying;
    document.getElementById('btnPlayPause').innerHTML = ico(lastState.media.isPlaying ? 'pause' : 'play', 22);
  }
  act('playpause');
}
function toggleMuteOut() {
  haptic();
  if (lastState) {
    lastState.muted = !lastState.muted;
    document.getElementById('btnMuteVol').innerHTML = ico(lastState.muted ? 'volume-off' : 'volume', 16);
    document.getElementById('volLabel').textContent = lastState.muted ? '0' : lastState.volume;
  }
  act('mute_out');
}

/* NOW TAB WIDGETS (Clipboard | Files | To-Do) */
const NOW_W_TABS = [
  { label: 'Clipboard', icon: 'clipboard' },
  { label: 'Files', icon: 'file' },
  { label: 'To-Do', icon: 'check-square' }
];
function rebuildNowWidgetTabs() {
  document.getElementById('nowWidgetTabs').innerHTML = NOW_W_TABS.map((t, i) =>
    `<button class="w-tab-btn pressable ${activeNowWidget === i ? 'active' : ''}" onclick="activeNowWidget=${i};rebuildNowWidgetTabs();renderNowWidgetBody()">${ico(t.icon, 14)}<span>${t.label}</span></button>`
  ).join('');
}
function renderNowWidgetBody() {
  const host = document.getElementById('nowWidgetContent');
  if (!lastState) { host.innerHTML = `<div class="w-empty">Connecting to PC...</div>`; return; }
  if (activeNowWidget === 0) {
    const items = (lastState.clipboard || []).slice(0, 4);
    host.innerHTML = items.length ? items.map((c, idx) =>
      `<div class="w-row pressable" onclick="copyClipIdx(${idx})">${ico(c.pinned ? 'bookmark' : 'clipboard', 15)}<span>${esc(c.text.replace(/\n/g,' '))}</span></div>`
    ).join('') : `<div class="w-empty">No PC clipboard items yet</div>`;
  } else if (activeNowWidget === 1) {
    const items = (lastState.shelf || []).slice(0, 4);
    host.innerHTML = items.length ? items.map((s, idx) => renderShelfRowHtml(s, idx)).join('')
      : `<div class="w-empty">Drop files onto your PC Notch Shelf</div>`;
  } else {
    const items = (lastState.todos || []).slice(0, 5);
    host.innerHTML = items.length ? items.map(t =>
      `<div class="w-row pressable ${t.done ? 'done' : ''}" onclick="act('todo_toggle',${t.index})">${ico(t.done ? 'check-square' : 'square', 15)}<span>${esc(t.text)}</span></div>`
    ).join('') : `<div class="w-empty">No PC To-Do tasks yet (add in PC tab)</div>`;
  }
}
function renderShelfRowHtml(s) {
  const kb = Math.max(1, Math.round((s.sizeBytes || 1024) / 1024));
  const thumb = (s.isImage && s.thumbB64)
    ? `<img class="shelf-thumb" src="data:image/jpeg;base64,${s.thumbB64}">`
    : `<div class="shelf-badge">${esc((s.ext || 'FILE').slice(0,4))}</div>`;
  return `<div class="shelf-row pressable" onclick="openShelfModal(${s.index})">${thumb}<div class="shelf-meta"><div class="shelf-name">${esc(s.name)}</div><div class="shelf-sub">${s.isImage ? 'Image &middot; ' : ''}${kb} KB &middot; Tap to download or copy</div></div></div>`;
}
function openShelfModal(idx) {
  const s = (lastState?.shelf || []).find(x => x.index === idx);
  if (!s) return;
  const kb = Math.max(1, Math.round((s.sizeBytes || 1024) / 1024));
  const preview = (s.isImage && s.thumbB64)
    ? `<img src="data:image/jpeg;base64,${s.thumbB64}" style="width:160px;height:130px;object-fit:contain;border-radius:14px;display:block;margin:0 auto 12px">`
    : '';
  openModal(`
    <div style="font-size:17px;font-weight:600;margin-bottom:10px;text-align:center">PC Shelf File</div>
    ${preview}
    <div style="font-size:13px;color:var(--muted);text-align:center;margin-bottom:16px;word-break:break-word">${esc(s.name)} (${kb} KB)</div>
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-bottom:8px">
      <a class="otp-btn primary pressable" style="text-decoration:none" href="/download/${s.index}" download="${esc(s.name)}">Download</a>
      <div class="otp-btn pressable" onclick="copyText('${esc(s.name).replace(/'/g,"\\'")}');closeModal()">Copy Name</div>
    </div>
    <div class="otp-btn pressable" onclick="closeModal()">Cancel</div>
  `);
}
function copyClipIdx(idx) {
  const item = (lastState?.clipboard || [])[idx];
  if (item) copyText(item.text);
}
function copyText(txt) {
  if (navigator.clipboard) navigator.clipboard.writeText(txt).catch(()=>{});
  toast('Copied to phone clipboard');
}
rebuildNowWidgetTabs();

/* PAD TAB: Exact PadCanvasView Dot-Matrix + Tapered Cyan Trail + Multi-Touch */
const padWrap = document.getElementById('padWrap');
const padCanvas = document.getElementById('padCanvas');
const padCtx = padCanvas.getContext('2d');
let padCurX = -1, padCurY = -1, padLastX = 0, padLastY = 0, padDownMs = 0, padTotalDist = 0;
let padAccumX = 0, padAccumY = 0, padAccumScr = 0, padFlushAt = 0;
let padDragLock = false, padHoldTimer = null, padTrail = [];
const padPointers = new Map();
let twoFingerStartMs = 0, twoFingerLastY = 0;
const PAD_MULTS = [0.65, 1.0, 1.55, 2.25];
const SCR_MULTS = [0.55, 1.0, 1.45, 2.10];

function padCmd(a, dx = 0, dy = 0, text = '') {
  const q = new URLSearchParams({ a, dx, dy, text, tok });
  fetch('/ios/api/pad?' + q.toString(), { method: 'POST' }).catch(() => {});
}
function hexToRgb(hex) {
  const h = (hex || '#2BE4EA').replace('#', '');
  const n = parseInt(h.length === 6 ? h : '2BE4EA', 16);
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
}
function drawPadCanvas() {
  const w = padWrap.clientWidth, h = padWrap.clientHeight;
  if (w > 0 && h > 0 && (padCanvas.width !== w || padCanvas.height !== h)) {
    padCanvas.width = w; padCanvas.height = h;
  }
  padCtx.clearRect(0, 0, padCanvas.width, padCanvas.height);
  const [ar, ag, ab] = hexToRgb(activeAccent);
  const touching = padCurX >= 0 && padCurY >= 0;
  const cx = touching ? padCurX : padCanvas.width * 0.62;
  const cy = touching ? padCurY : padCanvas.height * 0.54;
  const [cr, cg, cb] = padDragLock ? [255, 198, 60] : (touching ? [ar, ag, ab] : [77, 232, 244]);
  const dotStep = 8.5, maxDist = dotStep * 3.1;

  for (let gy = -3; gy <= 3; gy++) {
    for (let gx = -3; gx <= 3; gx++) {
      const dx = gx * dotStep, dy = gy * dotStep;
      const dist = Math.hypot(dx, dy);
      if (dist > maxDist) continue;
      const falloff = Math.max(0, 1 - dist / maxDist);
      const a = Math.round(falloff * falloff * 235 * (touching ? 1 : 0.68)) / 255;
      if (a < 0.03) continue;
      const dotR = 1.15 + 1.15 * falloff;
      const dr = Math.round(255 + (cr - 255) * falloff);
      const dg = Math.round(255 + (cg - 255) * falloff);
      const db = Math.round(255 + (cb - 255) * falloff);
      padCtx.fillStyle = `rgba(${dr},${dg},${db},${a})`;
      padCtx.beginPath(); padCtx.arc(cx + dx, cy + dy, dotR, 0, Math.PI * 2); padCtx.fill();
    }
  }
  const now = performance.now();
  padTrail = padTrail.filter(p => now - p.t < 320);
  if (prefs.trail && padTrail.length >= 2) {
    padCtx.lineCap = 'round'; padCtx.lineJoin = 'round';
    for (let i = 1; i < padTrail.length; i++) {
      const p0 = padTrail[i - 1], p1 = padTrail[i];
      const age = (now - p1.t) / 280;
      if (age >= 1) continue;
      const fade = (1 - age) * (0.25 + 0.75 * (i / (padTrail.length - 1)));
      padCtx.strokeStyle = `rgba(${cr},${cg},${cb},${fade * 0.68})`;
      padCtx.lineWidth = 1.4 + 2.8 * fade;
      padCtx.beginPath(); padCtx.moveTo(p0.x, p0.y); padCtx.lineTo(p1.x, p1.y); padCtx.stroke();
    }
  }
  requestAnimationFrame(drawPadCanvas);
}
requestAnimationFrame(drawPadCanvas);

padCanvas.addEventListener('pointerdown', e => {
  padCanvas.setPointerCapture(e.pointerId);
  const r = padCanvas.getBoundingClientRect();
  const x = e.clientX - r.left, y = e.clientY - r.top;
  padPointers.set(e.pointerId, { x, y });
  if (padPointers.size === 1) {
    padCurX = padLastX = x; padCurY = padLastY = y;
    padDownMs = performance.now(); padTotalDist = 0; padDragLock = false;
    padWrap.classList.remove('drag-lock');
    padTrail.push({ x, y, t: performance.now() });
    clearTimeout(padHoldTimer);
    padHoldTimer = setTimeout(() => {
      if (padPointers.size === 1 && padTotalDist < 18) {
        padDragLock = true; padWrap.classList.add('drag-lock');
        haptic(); padCmd('drag_start');
      }
    }, 520);
  } else if (padPointers.size >= 2) {
    clearTimeout(padHoldTimer);
    twoFingerStartMs = performance.now();
    const pts = [...padPointers.values()];
    twoFingerLastY = (pts[0].y + pts[1].y) * 0.5;
  }
});
padCanvas.addEventListener('pointermove', e => {
  if (!padPointers.has(e.pointerId)) return;
  const r = padCanvas.getBoundingClientRect();
  const x = e.clientX - r.left, y = e.clientY - r.top;
  padPointers.set(e.pointerId, { x, y });

  if (padPointers.size >= 2) {
    const pts = [...padPointers.values()];
    const midY = (pts[0].y + pts[1].y) * 0.5;
    const dy = (midY - twoFingerLastY) * SCR_MULTS[prefs.scrollSpeed];
    twoFingerLastY = midY;
    padAccumScr += dy;
    const steps = Math.trunc(padAccumScr / 18);
    if (steps !== 0) { padAccumScr -= steps * 18; padCmd('scroll', 0, -steps); }
    padCurX = (pts[0].x + pts[1].x) * 0.5; padCurY = midY;
    padTrail.push({ x: padCurX, y: padCurY, t: performance.now() });
    return;
  }
  const dx = x - padLastX, dy = y - padLastY;
  padLastX = x; padLastY = y; padCurX = x; padCurY = y;
  padTotalDist += Math.hypot(dx, dy);
  if (padTotalDist > 18) clearTimeout(padHoldTimer);
  const mult = PAD_MULTS[prefs.padSpeed] * 1.45;
  padAccumX += dx * mult; padAccumY += dy * mult;
  const now = performance.now();
  if (now - padFlushAt > 20) {
    padFlushAt = now;
    const sx = Math.trunc(padAccumX), sy = Math.trunc(padAccumY);
    if (sx || sy) { padAccumX -= sx; padAccumY -= sy; padCmd('move', sx, sy); }
  }
  padTrail.push({ x, y, t: now });
});
function endPadPointer(e) {
  padPointers.delete(e.pointerId);
  clearTimeout(padHoldTimer);
  if (padPointers.size === 1) {
    if (performance.now() - twoFingerStartMs < 260 && padTotalDist < 24) {
      haptic(); padCmd('rclick');
    }
    const [rem] = padPointers.values();
    padLastX = padCurX = rem.x; padLastY = padCurY = rem.y;
    return;
  }
  if (padPointers.size === 0) {
    padCurX = -1; padCurY = -1;
    if (padDragLock) {
      padDragLock = false; padWrap.classList.remove('drag-lock');
      haptic(); padCmd('drag_end');
    } else if (performance.now() - padDownMs < 250 && padTotalDist < 16) {
      haptic(); padCmd('lclick');
    }
    padAccumX = padAccumY = padAccumScr = 0;
  }
}
padCanvas.addEventListener('pointerup', endPadPointer);
padCanvas.addEventListener('pointercancel', endPadPointer);

function toggleKbRow() {
  const bar = document.getElementById('kbBar');
  bar.classList.toggle('open');
  if (bar.classList.contains('open')) document.getElementById('padTypeIn').focus();
}
function sendPadText() {
  const inp = document.getElementById('padTypeIn');
  const txt = inp.value;
  if (!txt) return;
  inp.value = '';
  padCmd('type', 0, 0, txt);
}

/* Pad Copy/Paste/Undo + Speed controls */
document.getElementById('padClipRow').innerHTML = [
  ['copy', 'Copy'], ['paste', 'Paste'], ['undo', 'Undo']
].map(([ic, lb]) => `<div class="h-btn pressable" onclick="padCmd('${ic}');toast('${lb}')">${ico(ic, 14)}<span>${lb}</span></div>`).join('');

function refreshPadPrefUi() {
  const sp = ['Slow', 'Normal', 'Fast', 'Faster'];
  document.getElementById('padSpeedRow').innerHTML = sp.map((n, i) =>
    `<button class="seg-btn ${prefs.padSpeed === i ? 'sel' : ''}" onclick="prefs.padSpeed=${i};savePrefs();refreshPadPrefUi()">${n}</button>`
  ).join('');
  document.getElementById('scrollSpeedRow').innerHTML = sp.map((n, i) =>
    `<button class="seg-btn ${prefs.scrollSpeed === i ? 'sel' : ''}" onclick="prefs.scrollSpeed=${i};savePrefs();refreshPadPrefUi()">${n}</button>`
  ).join('');
  document.getElementById('swTrail').classList.toggle('on', prefs.trail);
  document.getElementById('swHaptics').classList.toggle('on', prefs.haptics);
}
refreshPadPrefUi();

/* APPS TAB: Stream Deck */
const DECK_PALETTE = ['#2BB4EA','#7A5CF5','#30D158','#FF9500','#FF4562','#0A84FF'];
const DECK_GLYPHS = ['gamepad','grid','film','music','present','monitor'];
function toggleDeckFullscreen() {
  deckFullscreen = !deckFullscreen;
  document.body.classList.toggle('deck-landscape', deckFullscreen);
  rebuildAppsTab(lastState);
}
function rebuildAppsTab(st) {
  const grid = document.getElementById('appsGrid');
  const slots = st?.apps || [];
  let html = '';
  for (let i = 0; i < 6; i++) {
    const s = slots[i];
    const cfg = !!(s && s.configured);
    const lbl = cfg ? s.label : `Slot ${i + 1}`;
    const col = DECK_PALETTE[i % DECK_PALETTE.length];
    const badge = (cfg && s.iconB64)
      ? `<div class="deck-badge" style="border-color:${col}88"><img src="data:image/png;base64,${s.iconB64}"></div>`
      : `<div class="deck-badge" style="background:${cfg ? col : 'rgba(150,160,176,0.2)'}">${ico(DECK_GLYPHS[i], 22)}</div>`;
    html += `<div class="deck-key pressable ${cfg ? 'cfg' : ''}" style="${cfg ? `border-color:${col}66` : ''}" onclick="${cfg ? `act('launch_app',${i})` : 'openPinAppModal()'}">${badge}<div class="deck-lbl">${esc(lbl)}</div></div>`;
  }
  if (!deckFullscreen) {
    const micOff = !(st?.micMuted);
    const muted = !!(st?.muted);
    html += `
      <div class="deck-key cfg pressable" style="border-color:rgba(214,66,82,0.55)" onclick="act('mute_mic')"><div class="deck-badge" style="background:rgb(214,66,82)">${ico(micOff ? 'mic-off' : 'mic', 22)}</div><div class="deck-lbl">${st?.micMuted ? 'Unmute mic' : 'Mute mic'}</div></div>
      <div class="deck-key cfg pressable" style="border-color:rgba(56,148,226,0.55)" onclick="act('screenshot')"><div class="deck-badge" style="background:rgb(56,148,226)">${ico('camera', 22)}</div><div class="deck-lbl">Screenshot</div></div>
      <div class="deck-key cfg pressable" style="border-color:rgba(230,156,48,0.55)" onclick="act('mute_out')"><div class="deck-badge" style="background:rgb(230,156,48)">${ico(muted ? 'volume' : 'volume-off', 22)}</div><div class="deck-lbl">${muted ? 'Unmute audio' : 'Mute audio'}</div></div>`;
  }
  grid.innerHTML = html;

  document.getElementById('deckSidebar').innerHTML = `
    <div class="side-btn pressable" onclick="act('mute_out')">${ico(st?.muted ? 'volume-off' : 'volume', 15)}<span>${st?.muted ? 'Unmute audio' : 'Mute audio'}</span></div>
    <div class="side-btn pressable" onclick="act('mute_mic')">${ico(st?.micMuted ? 'mic' : 'mic-off', 15)}<span>${st?.micMuted ? 'Unmute mic' : 'Mute mic'}</span></div>
    <div class="side-btn pressable" onclick="act('test_audio')">${ico('music', 15)}<span>Test audio</span></div>
    <div class="side-btn pressable" onclick="toggleDeckFullscreen()">${ico('close', 15)}<span>Exit deck</span></div>`;
}
rebuildAppsTab(null);

function openPinAppModal() {
  openModal(`
    <div style="font-size:17px;font-weight:600;margin-bottom:12px">Pin App to PC Launcher</div>
    <input class="otp-in" id="pinAppName" placeholder="Display Name (e.g. VS Code)">
    <input class="otp-in" id="pinAppPath" placeholder="Executable or URL (e.g. notepad.exe)">
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
      <div class="otp-btn pressable" onclick="closeModal()">Cancel</div>
      <div class="otp-btn primary pressable" onclick="submitPinApp()">Add</div>
    </div>
  `);
}
async function submitPinApp() {
  const lbl = document.getElementById('pinAppName').value.trim();
  const pth = document.getElementById('pinAppPath').value.trim();
  if (!pth) return;
  closeModal();
  const r = await act('add_app', lbl, pth);
  toast(r?.ok ? 'Pinned to Stream Deck' : (r?.error || 'Slots full'));
}

/* MODES TAB: Game | Present | Movie | Work */
function switchModeSub(idx) {
  activeModeSub = idx;
  document.querySelectorAll('#modeSeg button').forEach((b, i) => b.classList.toggle('sel', i === idx));
  renderModeSub();
}
function renderModeSub() {
  const host = document.getElementById('modeSubHost');
  const recOn = !!(lastState?.recording);
  const recSec = lastState?.recordingSec || 0;
  if (activeModeSub === 0) {
    host.innerHTML = `<div class="grid3">
      <div class="deck-tile pressable" onclick="act('gamebar')">${ico('gamepad', 21)}<span>Game Bar</span></div>
      <div class="deck-tile pressable" onclick="act('screenshot')">${ico('camera', 21)}<span>Screenshot</span></div>
      <div class="deck-tile pressable" onclick="act('clip')">${ico('file', 21)}<span>Save clip</span></div>
      <div class="deck-tile pressable ${recOn ? 'rec-on' : ''}" id="recTile" onclick="act('record')">${ico('record', 21)}<span id="recTileLbl">${recOn ? 'Stop ' + fmtSec(recSec) : 'Record'}</span></div>
      <div class="deck-tile pressable" onclick="act('switch')">${ico('monitor', 21)}<span>Switch</span></div>
      <div class="deck-tile pressable" onclick="act('mic')">${ico('mic-off', 21)}<span>Mic</span></div>
    </div>`;
  } else if (activeModeSub === 1) {
    const el = presentingActive ? Math.floor((Date.now() - presentStartMs) / 1000) : 0;
    const clockTxt = presentingActive ? `Elapsed  ${fmtSec(el)}` : `${String(Math.floor(el/60)).padStart(2,'0')}:${String(el%60).padStart(2,'0')}`;
    host.innerHTML = `
      <div class="present-clock tnum" id="presentClock">${clockTxt}</div>
      <div class="present-hero pressable" onclick="act('slide_next')">${ico('chevron-right', 30)}<span>Next slide</span></div>
      <div class="present-row4">
        <div class="deck-tile pressable" onclick="presentingActive=true;presentStartMs=Date.now();act('slide_start');renderModeSub()">${ico('play', 20)}<span>Start</span></div>
        <div class="deck-tile pressable" onclick="act('slide_prev')">${ico('chevron-left', 20)}<span>Back</span></div>
        <div class="deck-tile pressable" onclick="act('slide_black')">${ico('moon', 20)}<span>Black screen</span></div>
        <div class="deck-tile danger pressable" onclick="presentingActive=false;act('slide_end');renderModeSub()">${ico('close', 20)}<span>End</span></div>
      </div>`;
  } else if (activeModeSub === 2) {
    host.innerHTML = `<div class="grid2">
      <div class="deck-tile pressable" onclick="act('movie_play')">${ico('play', 21)}<span>Play / pause</span></div>
      <div class="deck-tile pressable" onclick="act('movie_full')">${ico('expand', 21)}<span>Fullscreen</span></div>
      <div class="deck-tile pressable" onclick="act('movie_back')">${ico('prev', 21)}<span>Back 10s</span></div>
      <div class="deck-tile pressable" onclick="act('movie_fwd')">${ico('next', 21)}<span>Forward 10s</span></div>
      <div class="deck-tile pressable" onclick="act('movie_mute')">${ico('volume-off', 21)}<span>Mute audio</span></div>
    </div>`;
  } else {
    host.innerHTML = `<div class="grid2">
      <div class="deck-tile pressable" onclick="act('work_copy')">${ico('copy', 21)}<span>Copy</span></div>
      <div class="deck-tile pressable" onclick="act('work_paste')">${ico('paste', 21)}<span>Paste</span></div>
      <div class="deck-tile pressable" onclick="act('work_undo')">${ico('undo', 21)}<span>Undo</span></div>
      <div class="deck-tile pressable" onclick="act('screenshot')">${ico('camera', 21)}<span>Screenshot</span></div>
      <div class="deck-tile pressable" onclick="act('mic')">${ico('mic-off', 21)}<span>Mute mic</span></div>
    </div>`;
  }
}
renderModeSub();
setInterval(() => {
  if (activeTab === 3 && activeModeSub === 1 && presentingActive) {
    const el = Math.floor((Date.now() - presentStartMs) / 1000);
    const c = document.getElementById('presentClock');
    if (c) c.textContent = `Elapsed  ${fmtSec(el)}`;
  }
}, 500);

/* PC TAB: Power 2x2 HoldPowerButtons + Look + Grad + Synced Shelf/Clip/ToDo + OTP */
const POWER_DEFS = [
  { id: 'lock', label: 'Lock', icon: 'lock', color: '', hold: false },
  { id: 'sleep', label: 'Sleep', icon: 'moon', color: '#ffffff', hold: true },
  { id: 'restart', label: 'Restart', icon: 'restart', color: 'rgb(245,158,11)', hold: true },
  { id: 'shutdown', label: 'Shut down', icon: 'power', color: 'rgb(248,113,113)', hold: true }
];
const pGrid = document.getElementById('powerGrid');
POWER_DEFS.forEach(p => {
  const el = document.createElement('div');
  el.className = 'hold-tile pressable';
  if (p.color && p.color !== '#ffffff') el.style.color = p.color;
  const barColor = p.color || '#ffffff';
  el.innerHTML = `${ico(p.icon, 20)}<span class="hold-lbl">${p.label}</span><div class="hold-bar"><div class="hold-fill" style="background:${barColor}"></div></div>`;
  if (!p.hold) {
    el.onclick = () => { haptic(); act('power_lock'); toast('PC Locked'); };
  } else {
    const fill = el.querySelector('.hold-fill'), lbl = el.querySelector('.hold-lbl');
    let raf = 0, downAt = 0, holding = false, fired = false;
    const tick = () => {
      if (!holding) return;
      const pct = Math.min(1, (performance.now() - downAt) / 900);
      fill.style.width = (pct * 100) + '%';
      if (pct >= 1 && !fired) {
        fired = true; holding = false; haptic();
        act('power_' + p.id);
        toast(p.id === 'sleep' ? 'PC going to sleep' : `${p.label} scheduled (30s)`);
        setTimeout(() => { fill.style.width = '0%'; lbl.textContent = p.label; }, 280);
        return;
      }
      raf = requestAnimationFrame(tick);
    };
    el.addEventListener('pointerdown', e => {
      el.setPointerCapture(e.pointerId);
      holding = true; fired = false; downAt = performance.now();
      lbl.textContent = 'Hold to ' + p.label.toLowerCase();
      haptic(); raf = requestAnimationFrame(tick);
    });
    const cancelHold = () => {
      holding = false; cancelAnimationFrame(raf);
      fill.style.width = '0%'; lbl.textContent = p.label;
    };
    el.addEventListener('pointerup', cancelHold);
    el.addEventListener('pointercancel', cancelHold);
  }
  pGrid.appendChild(el);
});

/* Background tint 5-way selector */
const GRADS = ['None', 'Midnight', 'Crimson', 'Aurora', 'Emerald'];
function rebuildGrad5() {
  document.getElementById('grad5').innerHTML = GRADS.map(g =>
    `<button class="${prefs.grad === g ? 'sel' : ''}" onclick="prefs.grad='${g}';savePrefs();rebuildGrad5();applyLookTheme()">${g}</button>`
  ).join('');
}
rebuildGrad5();

function togglePref(k) {
  prefs[k] = !prefs[k]; savePrefs(); haptic();
  refreshPcToggleUi();
  if (k === 'audioWave' || k === 'syncColor') applyLookTheme();
}
function refreshPcToggleUi() {
  document.getElementById('swMediaNotif').classList.toggle('on', prefs.mediaNotif);
  document.getElementById('swAudioWave').classList.toggle('on', prefs.audioWave);
  document.getElementById('swSyncColor').classList.toggle('on', prefs.syncColor);
  document.getElementById('swNotifMirror').classList.toggle('on', prefs.notifMirror);
  document.querySelectorAll('#lookPill button').forEach(b => b.classList.toggle('sel', b.textContent === prefs.look));
}
function setLookMode(m) { prefs.look = m; savePrefs(); refreshPcToggleUi(); applyLookTheme(); }

/* Exact applyLookTheme() gradient + light/dark + glass sync from MainActivity.java */
function applyLookTheme() {
  let light = false, glass = true, accent = '#2BE4EA';
  const th = lastState?.theme;
  if ((prefs.look === 'Frosted' || prefs.look === 'Auto') && th && th.name) {
    light = !!th.isLight;
    glass = prefs.look === 'Frosted' || !!th.isGlass;
    accent = th.accentHex || '#2BE4EA';
  } else if (prefs.look === 'Auto') {
    light = window.matchMedia('(prefers-color-scheme: light)').matches;
    glass = true;
  } else {
    light = prefs.look === 'Light';
    glass = prefs.look === 'Frosted';
  }
  const hasMusic = prefs.syncColor && lastState?.media?.hasSession && lastState?.media?.accentHex;
  if (hasMusic) accent = lastState.media.accentHex;
  activeAccent = accent;
  document.documentElement.style.setProperty('--accent', accent);
  document.body.classList.toggle('light-surface', light);
  document.body.classList.toggle('flat-surface', !glass);

  const [r, g, b] = hexToRgb(hasMusic ? lastState.media.accentHex : accent);
  let bgCss;
  if (prefs.grad === 'Midnight') bgCss = 'linear-gradient(155deg, rgb(14,24,58) 0%, rgb(22,16,48) 55%, rgb(8,10,18) 100%)';
  else if (prefs.grad === 'Crimson') bgCss = 'linear-gradient(155deg, rgb(62,14,26) 0%, rgb(36,12,24) 55%, rgb(12,8,12) 100%)';
  else if (prefs.grad === 'Aurora') bgCss = 'linear-gradient(155deg, rgb(14,48,56) 0%, rgb(36,18,62) 55%, rgb(10,12,20) 100%)';
  else if (prefs.grad === 'Emerald') bgCss = 'linear-gradient(155deg, rgb(12,52,38) 0%, rgb(14,34,42) 55%, rgb(8,12,14) 100%)';
  else if (light) bgCss = `linear-gradient(180deg, rgb(${Math.min(255,226+Math.round(r/10))},${Math.min(255,228+Math.round(g/10))},${Math.min(255,234+Math.round(b/10))}) 0%, rgb(244,246,250) 50%, rgb(233,236,243) 100%)`;
  else if (hasMusic) bgCss = `linear-gradient(145deg, rgb(${18+Math.round(r*0.42)},${20+Math.round(g*0.42)},${24+Math.round(b*0.42)}) 0%, rgb(${13+Math.round(r*0.24)},${15+Math.round(g*0.24)},${19+Math.round(b*0.24)}) 55%, rgb(${9+Math.round(r*0.10)},${10+Math.round(g*0.10)},${14+Math.round(b*0.10)}) 100%)`;
  else if (glass) bgCss = `linear-gradient(180deg, rgb(${15+Math.round(r/9)},${17+Math.round(g/9)},${23+Math.round(b/9)}) 0%, rgb(${11+Math.round(r/14)},${13+Math.round(g/14)},${18+Math.round(b/14)}) 55%, rgb(9,10,13) 100%)`;
  else bgCss = 'rgb(10,11,14)';
  document.documentElement.style.setProperty('--bg', bgCss);
}
refreshPcToggleUi();
applyLookTheme();

/* Exact AudioWaveBackgroundView.java 2-layer smooth bottom waveform (Now tab only) */
const waveCv = document.getElementById('waveCanvas');
const waveCtx = waveCv.getContext('2d');
let wavePhase = 0, waveLevel = 0, waveLastMs = 0;
function drawAudioWave() {
  const show = activeTab === 0 && !deckFullscreen && prefs.audioWave;
  if (waveCv.width !== innerWidth || waveCv.height !== innerHeight) {
    waveCv.width = innerWidth; waveCv.height = innerHeight;
  }
  const w = waveCv.width, h = waveCv.height;
  waveCtx.clearRect(0, 0, w, h);
  if (show) {
    const now = performance.now();
    const dt = waveLastMs ? Math.min(0.05, Math.max(0.004, (now - waveLastMs) / 1000)) : 0.016;
    waveLastMs = now;
    const lvl0 = lastState?.media?.audioLevel || 0;
    const isPlaying = !!(lastState?.media?.isPlaying || lvl0 > 8);
    const target = isPlaying ? Math.max(0.22, Math.min(1, lvl0 / 100)) : 0;
    waveLevel += (target - waveLevel) * (1 - Math.exp(-dt * (isPlaying ? 7 : 5.5)));

    if (waveLevel > 0.006) {
      wavePhase += dt * (0.55 + 0.35 * waveLevel);
      const colHex = (lastState?.media?.hasSession && lastState?.media?.accentHex) ? lastState.media.accentHex : activeAccent;
      const [r, g, b] = hexToRgb(colHex);
      const vis = Math.min(1, waveLevel / 0.14);
      const baseY = [0.80, 0.90], speed = [1, -1.35], alphas = [46/255, 28/255], tops = [0.62, 0.74];
      const steps = 16, stepX = w / steps;
      for (let layer = 0; layer < 2; layer++) {
        const amp = h * (0.018 + 0.05 * waveLevel) * (1 - layer * 0.22);
        const y0 = h * baseY[layer] - waveLevel * h * 0.02;
        const grad = waveCtx.createLinearGradient(0, h * tops[layer], 0, h);
        grad.addColorStop(0, `rgba(${r},${g},${b},${alphas[layer] * vis})`);
        grad.addColorStop(1, `rgba(${r},${g},${b},0)`);
        waveCtx.beginPath();
        waveCtx.moveTo(0, h);
        let prevX = 0, prevY = y0 + Math.sin(wavePhase * speed[layer] + layer) * amp;
        waveCtx.lineTo(prevX, prevY);
        for (let i = 1; i <= steps; i++) {
          const x = i * stepX, norm = i / steps, env = Math.sin(norm * Math.PI);
          const y = y0 + Math.sin(norm * Math.PI * 2 + wavePhase * speed[layer] + layer * 1.3) * amp * (0.4 + 0.6 * env);
          waveCtx.quadraticCurveTo(prevX, prevY, (prevX + x) * 0.5, (prevY + y) * 0.5);
          prevX = x; prevY = y;
        }
        waveCtx.lineTo(w, prevY); waveCtx.lineTo(w, h); waveCtx.closePath();
        waveCtx.fillStyle = grad; waveCtx.fill();
      }
    }
  }
  requestAnimationFrame(drawAudioWave);
}
requestAnimationFrame(drawAudioWave);

/* PC Modals: Add To-Do, Forget PC, Wake-on-LAN info */
function openAddTodoModal() {
  openModal(`
    <div style="font-size:17px;font-weight:600;margin-bottom:12px">Add PC To-Do</div>
    <input class="otp-in" id="todoNewIn" placeholder="New task for PC To-Do..." onkeydown="if(event.key==='Enter')submitNewTodo()">
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
      <div class="otp-btn pressable" onclick="closeModal()">Cancel</div>
      <div class="otp-btn primary pressable" onclick="submitNewTodo()">Add</div>
    </div>
  `);
  setTimeout(() => document.getElementById('todoNewIn')?.focus(), 60);
}
function submitNewTodo() {
  const v = document.getElementById('todoNewIn').value.trim();
  if (v) act('todo_add', v);
  closeModal();
}
function sendPcClip() {
  const el = document.getElementById('pcClipIn');
  const v = el.value.trim();
  if (!v) return;
  el.value = '';
  act('clip_send', v);
  toast('Sent to PC clipboard');
}
function confirmForgetPc() {
  openModal(`
    <div style="font-size:17px;font-weight:600;margin-bottom:8px">Forget paired PC?</div>
    <div style="font-size:13px;color:var(--muted);line-height:1.45;margin-bottom:16px">Removes the saved pairing token from this browser session. Rescan the PC QR code anytime to reconnect.</div>
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">
      <div class="otp-btn pressable" onclick="closeModal()">Cancel</div>
      <div class="otp-btn pressable" style="background:var(--danger-bg);color:var(--danger-ink)" onclick="localStorage.removeItem('op_ios_tok');tok='';closeModal();document.getElementById('pinOverlay').classList.add('open')">Forget PC</div>
    </div>
  `);
}
function wakePcInfo() {
  const mac = lastState?.mac || 'Unavailable';
  const ip = lastState?.ip || '';
  toast(`Your PC is awake (${mac})`);
  openModal(`
    <div style="font-size:17px;font-weight:600;margin-bottom:8px">Wake-on-LAN Ready</div>
    <div style="font-size:13px;color:var(--muted);line-height:1.5;margin-bottom:14px">
      OpenPixel PC stays reachable over Wi-Fi when you use <strong>Sleep</strong> (lid-close standby). For cold boot, your PC's Magic Packet details are:<br><br>
      <strong>MAC:</strong> <code>${esc(mac)}</code><br>
      <strong>Local IP:</strong> <code>${esc(ip)}</code>
    </div>
    <div class="otp-btn primary pressable" onclick="closeModal()">Done</div>
  `);
}
function openModal(html) {
  document.getElementById('modalSheet').innerHTML = html;
  document.getElementById('modalBack').classList.add('open');
}
function closeModal() { document.getElementById('modalBack').classList.remove('open'); }

/* OTP / SMS / Notifications */
async function sendManualOtp(isOtp) {
  const el = document.getElementById('otpIn');
  const txt = el.value.trim();
  if (!txt) { toast('Enter a code or notification first'); return; }
  const ep = isOtp ? '/ios/api/otp' : '/ios/api/notify';
  const q = new URLSearchParams(isOtp ? { text: txt, sender: 'iPhone', source: 'SMS / Mail', tok } : { title: 'iPhone', body: txt, tok });
  await fetch(ep + '?' + q.toString(), { method: 'POST' });
  el.value = '';
  toast(isOtp ? 'Code sent & copied on PC' : 'Notification sent to Notch');
}
async function sendTestCode() {
  const q = new URLSearchParams({ code: '482910', sender: 'Google', source: 'Gmail', tok });
  await fetch('/ios/api/otp?' + q.toString(), { method: 'POST' });
  toast('Test code 482910 sent to Notch!');
}
function copyShortcutUrl() {
  const url = `${location.origin}/ios/api/otp?tok=${encodeURIComponent(tok)}&sender=iPhone&text=`;
  copyText(url);
}

/* API Helper + Pairing */
async function act(cmd, val = '', extra = '') {
  try {
    const q = new URLSearchParams({ cmd, val, extra, tok });
    const r = await fetch('/ios/api/action?' + q.toString(), { method: 'POST' });
    setTimeout(pollState, 110);
    return await r.json();
  } catch { return { ok: false }; }
}
async function submitPin() {
  const pin = document.getElementById('pinInput').value.trim();
  const r = await fetch('/ios/api/pair?pin=' + encodeURIComponent(pin), { method: 'POST' });
  const j = await r.json().catch(() => ({}));
  if (j.ok && j.token) {
    tok = j.token; localStorage.setItem('op_ios_tok', tok);
    const ml = document.getElementById('manifestLink');
    if (ml) ml.href = '/ios/manifest.json?tok=' + encodeURIComponent(tok);
    document.getElementById('pinOverlay').classList.remove('open');
    pollState();
  } else {
    document.getElementById('pinErr').textContent = j.error || 'Invalid 6-digit code';
  }
}

/* Live State Sync Loop (1s matching Android, with timeout & single-flight guard) */
let lastMediaKey = '';
let pollInFlight = false;
async function pollState() {
  if (pollInFlight) return;
  pollInFlight = true;
  const ctrl = new AbortController();
  const tid = setTimeout(() => ctrl.abort(), 3500);
  try {
    const res = await fetch('/ios/api/state?tok=' + encodeURIComponent(tok), { cache: 'no-store', signal: ctrl.signal });
    if (res.status === 401) {
      document.getElementById('topDot').className = 'status-dot off';
      document.getElementById('topStatus').textContent = 'Pair PC';
      document.getElementById('pinOverlay').classList.add('open');
      return;
    }
    const st = await res.json();
    lastState = st;
    document.getElementById('bannerNotice').style.display = 'none';
    document.getElementById('pcHeading').textContent = st.pcName || 'Desk PC';

    // Top pill
    const dot = document.getElementById('topDot');
    const topTxt = document.getElementById('topStatus');
    if (st.recording) {
      dot.className = 'status-dot rec';
      topTxt.textContent = 'Recording ' + fmtSec(st.recordingSec);
    } else {
      dot.className = 'status-dot';
      topTxt.textContent = st.pcName || 'Desk PC';
    }

    applyLookTheme();

    // Now tab media
    const m = st.media || {};
    document.getElementById('mediaTitle').textContent = m.hasSession ? (m.title || 'Playing') : 'Nothing playing';
    document.getElementById('mediaArtist').textContent = m.hasSession ? (m.artist || 'Windows media session') : 'Play music or video on your PC';
    document.getElementById('btnPlayPause').innerHTML = ico((m.hasSession && m.isPlaying) ? 'pause' : 'play', 22);

    const artCard = document.getElementById('nowArtCard');
    const artImg = document.getElementById('nowArtImg');
    if (m.hasSession && m.albumArtB64) {
      artImg.src = 'data:image/jpeg;base64,' + m.albumArtB64;
      artCard.classList.add('has-art');
    } else {
      artCard.classList.remove('has-art');
    }

    if (!isSeeking) {
      const pct = m.durSec > 0 ? Math.min(100, Math.round((m.posSec || 0) * 100 / m.durSec)) : 0;
      document.getElementById('seekFill').style.width = pct + '%';
      document.getElementById('seekThumb').style.left = pct + '%';
      document.getElementById('mediaTime').textContent = fmtSec(m.posSec || 0);
      document.getElementById('mediaDur').textContent = fmtSec(m.durSec || 0);
    }
    if (!isDraggingVol) {
      document.getElementById('volFill').style.width = st.volume + '%';
      document.getElementById('volThumb').style.left = st.volume + '%';
      document.getElementById('volLabel').textContent = st.muted ? '0' : st.volume;
    }
    document.getElementById('btnMuteVol').innerHTML = ico(st.muted ? 'volume-off' : 'volume', 16);

    // Lock screen MediaSession sync
    if (prefs.mediaNotif && 'mediaSession' in navigator && m.hasSession) {
      const mk = `${m.title}|${m.artist}|${!!m.isPlaying}`;
      if (mk !== lastMediaKey) {
        lastMediaKey = mk;
        navigator.mediaSession.metadata = new MediaMetadata({
          title: m.title || 'Playing on PC',
          artist: m.artist || st.pcName,
          artwork: m.albumArtB64 ? [{ src: 'data:image/jpeg;base64,' + m.albumArtB64, type: 'image/jpeg' }] : []
        });
        navigator.mediaSession.playbackState = m.isPlaying ? 'playing' : 'paused';
        navigator.mediaSession.setActionHandler('play', togglePlay);
        navigator.mediaSession.setActionHandler('pause', togglePlay);
        navigator.mediaSession.setActionHandler('previoustrack', () => act('prev'));
        navigator.mediaSession.setActionHandler('nexttrack', () => act('next'));
      }
    }

    // Telemetry cards (both Now & PC tabs)
    const cpuSub = (st.cpuTempAvailable && st.cpuTempC > 0) ? `CPU &middot; ${st.cpuTempC}&deg;C` : 'CPU';
    const gpuSub = (st.gpuTempAvailable && st.gpuTempC > 0) ? `GPU &middot; ${st.gpuTempC}&deg;C` : 'GPU';
    document.getElementById('nowCpu').textContent = st.cpu + '%';
    document.getElementById('nowGpu').textContent = st.gpu + '%';
    document.getElementById('nowRam').textContent = st.ram + '%';
    document.getElementById('nowCpuSub').innerHTML = cpuSub;
    document.getElementById('nowGpuSub').innerHTML = gpuSub;
    document.getElementById('pcCpu').textContent = st.cpu + '%';
    document.getElementById('pcGpu').textContent = st.gpu + '%';
    document.getElementById('pcRam').textContent = st.ram + '%';
    document.getElementById('pcCpuSub').innerHTML = cpuSub;
    document.getElementById('pcGpuSub').innerHTML = gpuSub;
    document.getElementById('ramFreePill').textContent = st.ramFree ? `(${st.ramFree} free)` : '';

    // Apps tab signature check
    const appsSig = `${st.micMuted}|${st.muted}|${deckFullscreen}|` + (st.apps || []).map(a => `${a.label}:${a.configured}:${(a.iconB64||'').length}`).join('|');
    if (appsSig !== lastAppsSig) { lastAppsSig = appsSig; rebuildAppsTab(st); }

    // Recording button live update on Modes -> Game
    if (activeTab === 3 && activeModeSub === 0) {
      const rt = document.getElementById('recTile'), rl = document.getElementById('recTileLbl');
      if (rt && rl) {
        rt.classList.toggle('rec-on', !!st.recording);
        rl.textContent = st.recording ? ('Stop ' + fmtSec(st.recordingSec)) : 'Record';
      }
    }

    // Shelf / Clipboard / To-Do signature check
    const scSig = JSON.stringify({ s: st.shelf.map(x => x.name + x.sizeBytes), c: st.clipboard, t: st.todos });
    if (scSig !== lastScSig) {
      lastScSig = scSig;
      renderNowWidgetBody();
      document.getElementById('pcShelfBox').innerHTML = st.shelf.length
        ? st.shelf.map(s => renderShelfRowHtml(s)).join('')
        : `<div class="w-empty">No files on the PC shelf yet</div>`;
      document.getElementById('pcClipBox').innerHTML = st.clipboard.length
        ? st.clipboard.map((c, idx) => `<div class="w-row pressable" onclick="copyClipIdx(${idx})">${ico(c.pinned ? 'bookmark' : 'clipboard', 15)}<span>${esc(c.text.replace(/\n/g,' '))}</span></div>`).join('')
        : `<div class="w-empty">No PC clipboard history yet</div>`;
      document.getElementById('pcTodoBox').innerHTML = st.todos.length
        ? st.todos.map(t => `<div class="w-row pressable ${t.done ? 'done' : ''}" onclick="act('todo_toggle',${t.index})">${ico(t.done ? 'check-square' : 'square', 15)}<span>${esc(t.text)}</span></div>`).join('')
        : `<div class="w-empty">No PC to-do items yet &mdash; tap Add</div>`;
    }

    document.getElementById('pairedSummary').textContent = `Paired: ${st.pcName} (${st.ip}:${st.port}) · MAC ${st.mac}`;
    document.getElementById('shortcutUrl').textContent = `${location.origin}/ios/api/otp?tok=${tok}&sender=iPhone&text=`;
  } catch {
    document.getElementById('topDot').className = 'status-dot off';
    const b = document.getElementById('bannerNotice');
    b.textContent = 'Waiting for Private Wi-Fi connection...';
    b.style.display = 'block';
  } finally {
    clearTimeout(tid);
    pollInFlight = false;
  }
}
pollState();
setInterval(pollState, 1000);
</script>
</body>
</html>
""";
        }

        private static ImageCodecInfo? _jpegEncoder;

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, UIntPtr dwExtraInfo);

        private static byte[] CaptureMonitorFrameJpeg(int monitorIndex, int maxWidth, int quality)
        {
            try
            {
                Screen[] screens = Screen.AllScreens;
                if (screens.Length == 0) return Array.Empty<byte>();
                Rectangle b = screens[Math.Clamp(monitorIndex, 0, screens.Length - 1)].Bounds;
                if (b.Width <= 0 || b.Height <= 0) return Array.Empty<byte>();

                int outW = b.Width > maxWidth ? maxWidth : b.Width;
                int outH = Math.Max(1, (int)Math.Round(b.Height * (outW / (double)b.Width)));

                using var full = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb);
                using (var gf = Graphics.FromImage(full))
                {
                    gf.CopyFromScreen(b.Left, b.Top, 0, 0, new Size(b.Width, b.Height), CopyPixelOperation.SourceCopy);
                }

                Bitmap toEncode = full;
                Bitmap? scaled = null;
                try
                {
                    if (outW != b.Width || outH != b.Height)
                    {
                        scaled = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
                        using var gs = Graphics.FromImage(scaled);
                        gs.InterpolationMode = InterpolationMode.Low;
                        gs.CompositingQuality = CompositingQuality.HighSpeed;
                        gs.DrawImage(full, 0, 0, outW, outH);
                        toEncode = scaled;
                    }

                    _jpegEncoder ??= Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg");
                    using var ms = new MemoryStream(65536);
                    if (_jpegEncoder != null)
                    {
                        using var ep = new EncoderParameters(1);
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                        toEncode.Save(ms, _jpegEncoder, ep);
                    }
                    else
                    {
                        toEncode.Save(ms, ImageFormat.Jpeg);
                    }
                    return ms.ToArray();
                }
                finally
                {
                    scaled?.Dispose();
                }
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }

        private static void HandleMonitorTouch(int monitorIndex, double nx, double ny, string act)
        {
            try
            {
                Screen[] screens = Screen.AllScreens;
                if (screens.Length == 0) return;
                Rectangle b = screens[Math.Clamp(monitorIndex, 0, screens.Length - 1)].Bounds;
                int x = b.Left + (int)Math.Round(Math.Clamp(nx, 0.0, 1.0) * (b.Width - 1));
                int y = b.Top + (int)Math.Round(Math.Clamp(ny, 0.0, 1.0) * (b.Height - 1));
                SetCursorPos(x, y);
                if (act.Equals("click", StringComparison.OrdinalIgnoreCase))
                {
                    mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
                }
                else if (act.Equals("rclick", StringComparison.OrdinalIgnoreCase))
                {
                    mouse_event(0x0008, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(0x0010, 0, 0, 0, UIntPtr.Zero);
                }
            }
            catch { }
        }

        private static string BuildMonitorHtml(string tok)
        {
            string safeTok = (tok ?? "").Replace("\\", "\\\\").Replace("'", "\\'");
            return @"<!doctype html>
<html lang='en'>
<head>
<meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover'>
<meta name='apple-mobile-web-app-capable' content='yes'>
<meta name='apple-mobile-web-app-status-bar-style' content='black-translucent'>
<title>OpenPixel Second Monitor</title>
<style>
*{box-sizing:border-box;margin:0;padding:0;-webkit-tap-highlight-color:transparent}
html,body{width:100%;height:100%;background:#050608;color:#f5f5f7;font-family:-apple-system,BlinkMacSystemFont,'SF Pro Display','Segoe UI',sans-serif;overflow:hidden;user-select:none}
#stage{position:fixed;inset:0;display:flex;align-items:center;justify-content:center;background:#000}
#screenImg{max-width:100%;max-height:100%;width:100%;height:100%;object-fit:contain;touch-action:none}
#bar{position:fixed;top:max(10px,env(safe-area-inset-top));left:50%;transform:translateX(-50%);display:flex;align-items:center;gap:6px;padding:6px 10px;border-radius:999px;background:rgba(16,18,24,.78);backdrop-filter:blur(18px);-webkit-backdrop-filter:blur(18px);border:1px solid rgba(255,255,255,.16);z-index:20;transition:opacity .25s ease}
#bar.hidden{opacity:0;pointer-events:none}
.btn{background:rgba(255,255,255,.12);color:#fff;border:0;border-radius:999px;padding:6px 11px;font-size:12px;font-weight:600;cursor:pointer;white-space:nowrap}
.btn.on{background:#30d158;color:#08120c}
select.btn{appearance:none;padding-right:12px}
#fps{font-size:11px;color:rgba(255,255,255,.72);font-variant-numeric:tabular-nums;padding:0 4px}
#toggleBar{position:fixed;bottom:max(10px,env(safe-area-inset-bottom));right:12px;width:34px;height:34px;border-radius:50%;background:rgba(16,18,24,.55);color:#fff;border:1px solid rgba(255,255,255,.18);font-size:14px;z-index:21}
</style>
</head>
<body>
<div id='stage'><img id='screenImg' alt='PC Display'></div>
<div id='bar'>
  <button class='btn' onclick=""window.location.href='/ios?tok='+encodeURIComponent(TOK)"">Deck</button>
  <select class='btn' id='monSel' onchange='monIdx=+this.value;syncPhoneGeometry();'></select>
  <button class='btn' id='fitBtn' onclick='toggleFit()'>Fit</button>
  <button class='btn' id='qualBtn' onclick='toggleQual()'>Smooth</button>
  <button class='btn on' id='touchBtn' onclick='toggleTouch()'>Touch</button>
  <button class='btn' id='fsBtn' onclick='goFs()'>Full</button>
  <span id='fps'>-- fps</span>
</div>
<button id='toggleBar' onclick=""document.getElementById('bar').classList.toggle('hidden')"">&#8943;</button>
<script>
const TOK = '" + safeTok + @"' || localStorage.getItem('op_ios_tok') || '';
let monIdx = 0, sharp = false, touchOn = true, fillMode = false, running = true;
let frames = 0, lastFpsAt = performance.now(), prevObjUrl = null;
const img = document.getElementById('screenImg');
const fpsEl = document.getElementById('fps');

async function syncPhoneGeometry(){
  try{
    const dpr = Math.min(3, window.devicePixelRatio || 1);
    const pw = Math.round(window.innerWidth * dpr);
    const ph = Math.round(window.innerHeight * dpr);
    const portrait = ph > pw ? 1 : 0;
    await fetch(`/ios/api/monitor/resize?m=${monIdx}&pw=${pw}&ph=${ph}&portrait=${portrait}&tok=${encodeURIComponent(TOK)}`);
  }catch(e){}
}

async function loadMonitors(){
  try{
    const r = await fetch('/ios/api/monitor/list?tok='+encodeURIComponent(TOK));
    const d = await r.json();
    const sel = document.getElementById('monSel');
    sel.innerHTML = '';
    (d.monitors||[]).forEach(m=>{
      const o = document.createElement('option');
      o.value = m.id; o.textContent = m.name;
      sel.appendChild(o);
    });
    if(typeof d.defaultMonitor === 'number'){
      monIdx = d.defaultMonitor;
      sel.value = String(monIdx);
    }
    syncPhoneGeometry();
  }catch(e){}
}
function toggleFit(){
  fillMode = !fillMode;
  img.style.objectFit = fillMode ? 'cover' : 'contain';
  document.getElementById('fitBtn').textContent = fillMode ? 'Fill' : 'Fit';
}
function toggleQual(){ sharp=!sharp; document.getElementById('qualBtn').textContent=sharp?'Sharp':'Smooth'; }
function toggleTouch(){ touchOn=!touchOn; const b=document.getElementById('touchBtn'); b.classList.toggle('on',touchOn); }
function goFs(){
  const el = document.documentElement;
  const bar = document.getElementById('bar');
  if(!document.fullscreenElement && el.requestFullscreen){
    el.requestFullscreen().catch(()=>{});
    bar.classList.add('hidden');
  } else if(document.fullscreenElement && document.exitFullscreen){
    document.exitFullscreen().catch(()=>{});
    bar.classList.remove('hidden');
  } else {
    bar.classList.toggle('hidden');
  }
}
window.addEventListener('resize', () => { clearTimeout(window._rszT); window._rszT = setTimeout(syncPhoneGeometry, 300); });
window.addEventListener('orientationchange', () => { setTimeout(syncPhoneGeometry, 350); });
async function loop(){
  while(running){
    try{
      const w = sharp ? 1600 : 1120;
      const q = sharp ? 78 : 62;
      const resp = await fetch(`/ios/api/monitor/frame?m=${monIdx}&w=${w}&q=${q}&tok=${encodeURIComponent(TOK)}&t=${Date.now()}`);
      if(resp.ok){
        const blob = await resp.blob();
        const url = URL.createObjectURL(blob);
        img.src = url;
        if(prevObjUrl) URL.revokeObjectURL(prevObjUrl);
        prevObjUrl = url;
        frames++;
        const now = performance.now();
        if(now - lastFpsAt >= 1000){
          fpsEl.textContent = Math.round(frames * 1000 / (now - lastFpsAt)) + ' fps';
          frames = 0; lastFpsAt = now;
        }
      } else {
        await new Promise(r=>setTimeout(r,250));
      }
    }catch(e){
      await new Promise(r=>setTimeout(r,350));
    }
  }
}
function normCoords(e){
  const r = img.getBoundingClientRect();
  return {
    nx: Math.max(0, Math.min(1, (e.clientX - r.left) / Math.max(1, r.width))),
    ny: Math.max(0, Math.min(1, (e.clientY - r.top) / Math.max(1, r.height)))
  };
}
let dragging = false, lastMoveSent = 0;
img.addEventListener('pointerdown', e=>{
  if(!touchOn) return;
  dragging = true;
  try{ img.setPointerCapture(e.pointerId); }catch(_){}
  const p = normCoords(e);
  fetch(`/ios/api/monitor/touch?m=${monIdx}&nx=${p.nx.toFixed(4)}&ny=${p.ny.toFixed(4)}&act=down&tok=${encodeURIComponent(TOK)}`).catch(()=>{});
});
img.addEventListener('pointermove', e=>{
  if(!touchOn || !dragging) return;
  const now = performance.now();
  if(now - lastMoveSent < 28) return;
  lastMoveSent = now;
  const p = normCoords(e);
  fetch(`/ios/api/monitor/touch?m=${monIdx}&nx=${p.nx.toFixed(4)}&ny=${p.ny.toFixed(4)}&act=move&tok=${encodeURIComponent(TOK)}`).catch(()=>{});
});
function endDrag(e){
  if(!dragging) return;
  dragging = false;
  const p = normCoords(e);
  fetch(`/ios/api/monitor/touch?m=${monIdx}&nx=${p.nx.toFixed(4)}&ny=${p.ny.toFixed(4)}&act=up&tok=${encodeURIComponent(TOK)}`).catch(()=>{});
}
img.addEventListener('pointerup', endDrag);
img.addEventListener('pointercancel', endDrag);
if('wakeLock' in navigator){ navigator.wakeLock.request('screen').catch(()=>{}); }
loadMonitors();
loop();
</script>
</body>
</html>";
        }
    }
}
