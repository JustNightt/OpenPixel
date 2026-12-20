using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using OpenPixel.Core;
using OpenPixel.Rendering;
using Windows.ApplicationModel;
using Windows.Devices.Radios;
using Windows.Graphics.Imaging;
using Windows.Media.Control;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace OpenPixel.Services
{
    // ========================================================================
    // Real Windows System Hooks (Zero Placeholders)
    // - CoreAudio IAudioEndpointVolume + IAudioEndpointVolumeCallback + IMMNotificationClient + IAudioMeterInformation
    // - Display Brightness (WMI WmiMonitorBrightness + scaled DDC/CI per target monitor)
    // - WinRT SMTC Media Sessions + Real Artwork + Dominant Color + Store App Icons + Seek + LRCLIB Lyrics
    // - Real PDH GPU Engine Utilization + per-process display-present FPS (with *Available flags)
    // - Win32 NonPackaged + UWP Packaged Privacy Sensors (Mic, Camera, Screen Capture)
    // - Global Multi-Mic Mute (Ctrl+Alt+M) + USB Reconnect Resilience + Muted-Mic Speaking Notice
    // - Free Buff (JsonDocument) + Claude Code, Codex, Antigravity, Hermes, Custom Agents + Exited-Process Pruning
    // - Persistent Tabbed Clipboard (Text, Links, Images + WinRT OCR, Files) & File Shelf Drag-In / Multi-Drag-Out
    // - 1 Hz Reminders Scheduler (Snooze, Done, Repeats) & Real Quick Toggles (Wi-Fi, BT, Night Light, Focus, Power)
    // - Monitor-Aware Screenshot, Translucent Region Snip, Color Picker & Media Foundation H.264 MP4 Screen Recorder
    // ========================================================================
    public static class WindowsSystemHooks
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(ref SYSTEM_POWER_STATUS status);

        [DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        public static int CurrentOsThreadId() => GetCurrentThreadId();

        private static int _hasBatteryProbe = -1;

        // A PC has a battery only when Windows genuinely reports a system battery.
        // Never treat BatteryLifePercent == 1.0f alone as a laptop battery because
        // many desktops report 100% alongside BatteryChargeStatus.NoSystemBattery.
        public static bool HasBattery
        {
            get
            {
                int cached = System.Threading.Volatile.Read(ref _hasBatteryProbe);
                if (cached >= 0) return cached != 0;
                bool has = false;
                try
                {
                    var raw = new SYSTEM_POWER_STATUS();
                    if (GetSystemPowerStatus(ref raw) &&
                        (raw.BatteryFlag & 128) == 0 && // 128 = No system battery
                        raw.BatteryFlag != 0 &&
                        raw.BatteryFlag != 255)         // 255 = Unknown status
                    {
                        PowerStatus ps = System.Windows.Forms.SystemInformation.PowerStatus;
                        if ((ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0 &&
                            ps.BatteryChargeStatus != BatteryChargeStatus.Unknown)
                        {
                            has = true;
                        }
                    }
                }
                catch { }
                System.Threading.Volatile.Write(ref _hasBatteryProbe, has ? 1 : 0);
                return has;
            }
        }

        public static void MarkNoSystemBattery()
        {
            System.Threading.Volatile.Write(ref _hasBatteryProbe, 0);
        }
        private static ulong _prevIdleTime;
        // While a real fullscreen app is running, shell overlays (Start menu, search,
        // taskbar flyouts) open above it without ending the slim notch state.
        private static IntPtr _fullscreenLatchHwnd = IntPtr.Zero;
        private static IntPtr _lastGlassFgHwnd = IntPtr.Zero;
        private static bool _lastRealFgWasDesktop = true;
        private static long _lastMicActiveMs = 0;
        private static string _lastMicAppName = "";
        private static ulong _prevKernelTime;
        private static ulong _prevUserTime;
        private static long _prevNetInBytes;
        private static long _prevNetOutBytes;
        private static long _prevNetTickMs;

        private static short _prevCapsState;
        private static short _prevNumState;
        private static short _prevScrollState;

        private static readonly HttpClient SharedHttp = CreateSharedHttpClient();
        private static readonly object MediaLock = new();
        private static GlobalSystemMediaTransportControlsSessionManager _smtcManager;
        private static GlobalSystemMediaTransportControlsSession _activeSmtcSession;
        private static GlobalSystemMediaTransportControlsSession _subscribedSmtcSession;
        private static Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> _playbackChangedHandler;
        private static Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> _propsChangedHandler;
        private static Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> _timelineChangedHandler;
        private static bool _smtcInitialized = false;
        private static long _smtcRefreshSeq = 0;
        private static long _lastTrackChangeMs = 0;
        private static string _cachedMediaArtKey = "";
        private static ulong _cachedMediaArtHash = 0;
        private static string _cachedAppIconId = "";
        private static DateTimeOffset _unknownDurTrackStartUtc = DateTimeOffset.UtcNow;
        private static CancellationTokenSource _lyricsCts;
        private static Action _uiWakeCallback;

        // PDH GPU Engine telemetry
        private static readonly object TelemetryLock = new();
        private static IntPtr _pdhQuery = IntPtr.Zero;
        private static IntPtr _pdhGpuCounter = IntPtr.Zero;
        private static bool _pdhInitialized = false;
        private static long _lastGpuPollMs = 0;
        private static long _lastAudioSyncMs = 0;
        private static long _lastDiskSampleMs = 0;
        private static float _lastDiskPct = 0.0f;

        // DWM FPS telemetry (legacy fallback; the counters stop advancing on
        // modern flip-model desktops, so real FPS comes from display presents below)
        private static ulong _prevDwmFramesDisplayed = 0;
        private static ulong _prevDwmFramesPresented = 0;
        private static long _prevDwmTickMs = 0;
        private static long _lastDwmProgressMs = 0;

        // Per-process FPS from D3DKMT display-source present counters.
        // DWM composition counters read 0 on Windows 11, but the kernel still
        // counts every frame a game queues to the monitor, including exclusive
        // fullscreen / independent flip and OpenGL/Vulkan presents (Minecraft).
        private static readonly object PresentFpsLock = new();
        private static readonly byte[] PresentStatsBuffer = new byte[4096];
        private static readonly List<LUID> AdapterLuids = new();
        private static readonly HashSet<string> PresentQueryInvalid = new();
        private static IntPtr _presentFpsProcess = IntPtr.Zero;
        private static uint _presentFpsPid = 0;
        private static long _presentFpsTickMs = 0;
        private static long _presentFpsLastProgressMs = 0;
        private static ulong _presentFpsFrames = 0;
        private static float _presentFpsValue = 0.0f;
        private static bool _presentFpsAvailable = false;
        private static long _adapterLuidsTickMs = 0;

        // CoreAudio device-switch & muted-mic notice guards
        private static long _lastMutedMicNoticeMs = 0;
        private static bool _wasMicActiveLastTick = false;

        // Brightness cache
        private static int _lastBrightnessMonitorIndex = -1;
        private static long _lastBrightnessRefreshMs = 0;

        // Quick-toggle change detection (mirrors UI direct mutations to real OS hooks)
        private static bool _toggleBaselineInit = false;
        private static bool _lastSyncedWifi = true;
        private static bool _lastSyncedBt = true;
        private static bool _lastSyncedFocus = false;
        private static int _lastSyncedPower = 1;
        private static bool _lastSyncedRecording = false;
        private static bool _nightLightAppliedByApp = false;
        private static long _nightLightToggledAtMs = 0;

        // Clipboard self-copy suppression
        private static long _suppressClipboardUntilMs = 0;
        private static string _lastClipboardSignature = "";

        // Screen recording (Media Foundation MP4)
        private static readonly object RecLock = new();
        private static Thread _recThread;
        private static volatile bool _recStopRequested = false;
        private static string _activeRecPath = "";

        private static HttpClient CreateSharedHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            try { client.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenPixel/{AutoUpdater.CurrentVersion}"); } catch { }
            return client;
        }

        public static void SetUiWakeCallback(Action callback) => _uiWakeCallback = callback;

        // Background services ask the island to repaint after they update state.
        public static void RequestUiWake() => NotifyUiWake();

        private static void NotifyUiWake()
        {
            try { _uiWakeCallback?.Invoke(); } catch { }
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public static void Initialize(GlobalAppState state)
        {
            // Fixed hardware fact: set before the first frame so a desktop never flashes
            // a battery widget or a battery percentage.
            try { state.Telemetry.HasBattery = HasBattery; } catch { }
            _prevCapsState = Win32Layered.GetKeyState(0x14);   // VK_CAPITAL
            _prevNumState = Win32Layered.GetKeyState(0x90);    // VK_NUMLOCK
            _prevScrollState = Win32Layered.GetKeyState(0x91); // VK_SCROLL

            if (GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user))
            {
                _prevIdleTime = ToUInt64(idle);
                _prevKernelTime = ToUInt64(kernel);
                _prevUserTime = ToUInt64(user);
            }

            // Offload heavy WMI / PDH / COM / SMTC initialization to a background thread so
            // the notch renders its first frame immediately instead of blocking startup for 1-2s.
            _ = Task.Run(() =>
            {
                try { CoreAudioInterop.EnsureRegistered(state, NotifyUiWake); } catch { }
                try { SyncSystemAudioState(state, allowPopup: false); } catch { }
                try { InitializePdhGpuCounter(); } catch { }
                try
                {
                    if (ReadMonitorBrightnessLevel(state, out float br))
                    {
                        lock (state.SyncRoot)
                        {
                            state.MonitorBrightness = br;
                            state.BrightnessSupported = true;
                        }
                    }
                }
                catch { }
                try { SyncInitialSystemToggles(state); } catch { }
                try { NativeOsd.StartBrightnessWatcher(state); } catch { }
                try { InitializeSmtcAsync(state); } catch { }
                try { PollRealMediaSession(state); } catch { }
                try { PollCodingAgents(state); } catch { }
                RequestUiWake();
            });
        }

        public static void Shutdown(GlobalAppState state)
        {
            try { StopScreenRecording(state); } catch { }
            try { NativeOsd.Shutdown(); } catch { }
            try { UI.TrayIcons.Shutdown(); } catch { }
            try { CoreAudioInterop.Shutdown(); } catch { }
            try { _lyricsCts?.Cancel(); } catch { }
            try
            {
                if (_nightLightAppliedByApp)
                {
                    SetNightLightEnabled(false);
                    _nightLightAppliedByApp = false;
                }
            }
            catch { }
            lock (TelemetryLock)
            {
                if (_pdhQuery != IntPtr.Zero)
                {
                    try { PdhCloseQuery(_pdhQuery); } catch { }
                    _pdhQuery = IntPtr.Zero;
                    _pdhGpuCounter = IntPtr.Zero;
                    _pdhInitialized = false;
                }
            }
        }

        private static readonly HashSet<IntPtr> _affinityApplied = new();
        private static readonly HashSet<IntPtr> _registeredOwnedWindows = new();

        public static void RegisterOwnedWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (_registeredOwnedWindows) { _registeredOwnedWindows.Add(hwnd); }
        }

        public static void UnregisterOwnedWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (_registeredOwnedWindows) { _registeredOwnedWindows.Remove(hwnd); }
        }

        // Every visible window the app owns (island, taskbar, WorkerW desktop widgets, settings)
        // must carry the same capture-exclusion affinity as the glass surface.
        private static bool? _lastExcludeDecision;

        public static void ApplyCaptureAffinityToOwnedWindows(GlobalAppState state)
        {
            uint ownPid = (uint)Environment.ProcessId;

            // The answer can flip while the process runs (the screenshot setting is
            // toggled, or Snipping Tool starts and stops capturing), so every window
            // gets told again whenever it does.
            bool exclude = ShouldExcludeFromCapture(state);
            if (_lastExcludeDecision != exclude)
            {
                _lastExcludeDecision = exclude;
                _affinityApplied.Clear();
            }

            // 1. Update ONLY visible top-level windows owned by this process (notch, taskbar, settings).
            // Never call SetWindowDisplayAffinity on hidden/unshown WinForms windows — DWM composites a white ghost box at (0,0)!
            Win32Layered.EnumWindows((hwnd, _) =>
            {
                Win32Layered.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == ownPid && Win32Layered.IsWindowVisible(hwnd) && _affinityApplied.Add(hwnd))
                {
                    ApplyWindowCaptureAffinity(hwnd, state);
                }
                return true;
            }, IntPtr.Zero);

            // 2. Also update WorkerW-parented child windows (DesktopWidgetForm), which EnumWindows skips!
            IntPtr[] extra;
            lock (_registeredOwnedWindows)
            {
                extra = new IntPtr[_registeredOwnedWindows.Count];
                _registeredOwnedWindows.CopyTo(extra);
            }
            foreach (IntPtr hwnd in extra)
            {
                if (hwnd != IntPtr.Zero && Win32Layered.IsWindow(hwnd) && _affinityApplied.Add(hwnd))
                {
                    ApplyWindowCaptureAffinity(hwnd, state);
                }
            }
        }

        public static bool ShouldExcludeFromCapture(GlobalAppState state)
        {
            // Keep everything (notch, widgets, taskbar, wallpaper) visible in screenshots, OBS,
            // and Discord by default, without ever freezing Liquid Glass or disabling auto-hide.
            SkiaLiquidGlass.FreezeBackdropCapture = false;
            lock (state.SyncRoot)
            {
                return state.Settings.HideFromScreenshots;
            }
        }

        public static void ApplyWindowCaptureAffinity(IntPtr hwnd, GlobalAppState state)
        {
            if (hwnd == IntPtr.Zero || !Win32Layered.IsWindow(hwnd)) return;
            bool exclude = ShouldExcludeFromCapture(state);
            Win32Layered.SetWindowDisplayAffinity(hwnd, exclude ? Win32Layered.WDA_EXCLUDEFROMCAPTURE : Win32Layered.WDA_NONE);
        }

        // Fullscreen is not the same thing as a game. These desktop apps commonly run
        // borderless/fullscreen (or cover an auto-hidden taskbar) and must never be
        // mistaken for a game and trigger the FPS strip.
        public static bool IsKnownNonGameDesktopApp(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return false;
            string n = appName.Trim().ToLowerInvariant();
            if (n.EndsWith(".exe", StringComparison.Ordinal)) n = n[..^4];

            // Electron/WebView shells sometimes ship versioned or vendor-suffixed exe
            // names (ChatGPT-Desktop, Claude-Setup...), so match those families too.
            if (n.Contains("chatgpt") || n.Contains("claude") || n.Contains("copilot") ||
                n.Contains("perplexity") || n.Contains("msedgewebview2") || n.Contains("discord") ||
                n.Contains("telegram") || n.Contains("whatsapp") || n.Contains("streamlabs") ||
                n.Contains("obs-studio") || n.Contains("obs64"))
                return true;

            switch (n)
            {
                // AI assistants, chat and productivity
                case "chatgpt": case "claude": case "copilot": case "perplexity":
                case "gemini": case "grok": case "monica": case "cursor":
                case "windsurf": case "zed": case "notion": case "obsidian":
                case "evernote": case "logseq": case "slack": case "discord":
                case "discordptb": case "discordcanary": case "teams": case "ms-teams":
                case "zoom": case "webex": case "telegram": case "whatsapp":
                case "signal": case "skype": case "line": case "viber": case "wechat":
                // Browsers (fullscreen video, presentations, web apps)
                case "chrome": case "msedge": case "firefox": case "brave": case "opera":
                case "opera_gx": case "vivaldi": case "arc": case "chromium": case "thorium":
                case "waterfox": case "librewolf": case "zen": case "safari": case "iexplore":
                // Editors, 3D/CAD and office
                case "code": case "code - insiders": case "devenv": case "rider64": case "idea64":
                case "pycharm64": case "webstorm64": case "goland64": case "clion64":
                case "phpstorm64": case "rubymine64": case "datagrip64": case "sublime_text":
                case "notepad++": case "notepad": case "wordpad": case "winword": case "excel":
                case "powerpnt": case "onenote": case "outlook": case "acrobat": case "acrord32":
                case "photoshop": case "illustrator": case "figma": case "canva": case "gimp":
                case "krita": case "inkscape": case "mspaint": case "paint": case "blender":
                // Media players and capture/streaming tools
                case "spotify": case "tidal": case "deezer": case "amazon music": case "vlc":
                case "mpv": case "wmplayer": case "music.ui": case "video.ui": case "plex":
                case "plexamp": case "potplayermini64": case "foobar2000": case "aimp":
                case "itunes": case "obs64": case "obs32": case "streamlabs": case "twitchstudio":
                // Windows shell, settings and remote desktop
                case "explorer": case "applicationframehost": case "systemsettings":
                case "photos": case "calculator": case "taskmgr": case "mstsc":
                case "anydesk": case "teamviewer": case "parsec": case "rustdesk":
                    return true;
                default:
                    return false;
            }
        }

        // Screen capture tools draw a fullscreen overlay and grab the desktop. They
        // must never be mistaken for a fullscreen app (that hid the notch mid-snip),
        // and our own windows must stay capturable while they run.
        public static bool IsScreenCaptureToolName(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return false;
            string n = appName.ToLowerInvariant();
            return n.Contains("snipping") || n.Contains("screensketch") ||
                   n.Contains("screenclippinghost") || n.Contains("snip & sketch") ||
                   n.Contains("sharex") || n.Contains("greenshot") || n.Contains("lightshot");
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        private static bool IsSnippingWindowTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string t = title.ToLowerInvariant();
            return t.Contains("snipping tool") || t.Contains("snip & sketch") || t.Contains("screen snipping");
        }

        private static long _lastVisibleSnipCheckMs = 0;
        private static bool _visibleSnipWindow = false;

        public static bool IsScreenCaptureToolActive(GlobalAppState state)
        {
            lock (state.SyncRoot)
            {
                if (state.Settings.ScreenshotModeBypass) return true;
                if (IsScreenCaptureToolName(state.Sensors.ScreenAppName)) return true;
            }

            IntPtr fg = Win32Layered.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                Win32Layered.GetWindowThreadProcessId(fg, out uint pid);
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    if (IsScreenCaptureToolName(proc.ProcessName)) return true;
                }
                catch { }
                var titleSb = new StringBuilder(128);
                if (GetWindowTextW(fg, titleSb, titleSb.Capacity) > 0 && IsSnippingWindowTitle(titleSb.ToString()))
                    return true;
            }

            // Detect an actually VISIBLE, non-minimized Snipping Tool window (including Win11
            // ApplicationFrameHost-hosted "Snipping Tool"), ignoring sleeping background processes.
            long now = Environment.TickCount64;
            if (now - _lastVisibleSnipCheckMs >= 350)
            {
                _lastVisibleSnipCheckMs = now;
                bool visible = false;
                var titleSb = new StringBuilder(128);
                Win32Layered.EnumWindows((hwnd, _) =>
                {
                    if (!Win32Layered.IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                    const int DWMWA_CLOAKED = 14;
                    if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;
                    titleSb.Clear();
                    if (GetWindowTextW(hwnd, titleSb, titleSb.Capacity) > 0 && IsSnippingWindowTitle(titleSb.ToString()))
                    {
                        visible = true;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
                _visibleSnipWindow = visible;
            }
            return _visibleSnipWindow;
        }

        // ====================================================================
        // Real CoreAudio Master Volume & Mute + Callbacks + Multi-Mic Mute
        // ====================================================================
        public static void SyncSystemAudioState(GlobalAppState state, bool allowPopup)
        {
            try
            {
                if (CoreAudioInterop.TryGetDefaultEndpointState(isCapture: false, out string devId, out float scalar, out bool muted))
                {
                    float newVolPct = MathF.Round(Math.Clamp(scalar, 0.0f, 1.0f) * 100.0f);
                    lock (state.SyncRoot)
                    {
                        bool deviceChanged = !string.IsNullOrEmpty(state.ActiveAudioRenderDeviceId) &&
                                             devId != state.ActiveAudioRenderDeviceId;
                        bool inSwitchGuard = CoreAudioInterop.IsInDeviceSwitchGuard();
                        bool volChanged = MathF.Abs(newVolPct - state.MasterVolume) >= 1.0f ||
                                          muted != state.MasterOutputMuted;

                        state.ActiveAudioRenderDeviceId = devId;
                        state.MasterVolume = newVolPct;
                        state.MasterOutputMuted = muted;

                        if (allowPopup && state.AudioBaselineInitialized && volChanged && !deviceChanged && !inSwitchGuard && !state.IslandOpen)
                        {
                            ShowVolumeToastLocked(state, newVolPct, muted);
                        }
                        state.AudioBaselineInitialized = true;
                    }
                }

                if (CoreAudioInterop.TryGetEffectiveMicMuted(out bool micMuted))
                {
                    // If any live audio peak is detected on capture, mic is definitely live (not muted).
                    if (micMuted && CoreAudioInterop.TryGetCapturePeakLevel() > 0.01f)
                        micMuted = false;
                    lock (state.SyncRoot)
                    {
                        state.GlobalMicMuted = micMuted;
                    }
                }
            }
            catch { }
        }

        internal static void ShowVolumeToastLocked(GlobalAppState state, float volPct, bool muted)
        {
            if (state == null || !state.Settings.VolumeInIsland) return;
            state.ToastPopupType = TopPopupType.Volume;
            state.ToastProgress01 = muted ? 0.0f : (volPct / 100.0f);
            state.ToastTitle = muted ? "Muted" : $"{(int)volPct}%";
            state.ToastSubtitle = "Volume";
            state.ToastAccent = Color.FromArgb(255, 239, 237, 232);
            state.ToastIsReminder = false;
            state.ToastActive = true;
            state.ToastExpireMs = ConfigManager.GetTickMs() + 2200;
        }

        public static void SetMasterVolume(GlobalAppState state, float volume0to100, bool showPopup = true)
        {
            float clamped = MathF.Round(Math.Clamp(volume0to100, 0.0f, 100.0f));
            try
            {
                CoreAudioInterop.TrySetDefaultEndpointVolume(isCapture: false, clamped / 100.0f, unmuteIfPositive: clamped > 0.0f);
            }
            catch { }

            lock (state.SyncRoot)
            {
                state.MasterVolume = clamped;
                if (clamped > 0.0f) state.MasterOutputMuted = false;

                if (showPopup && !state.IslandOpen)
                {
                    ShowVolumeToastLocked(state, clamped, state.MasterOutputMuted);
                }
            }
        }

        public static void ToggleMasterOutputMute(GlobalAppState state, bool showPopup = false)
        {
            bool nextMute;
            float vol;
            lock (state.SyncRoot)
            {
                nextMute = !state.MasterOutputMuted;
                state.MasterOutputMuted = nextMute;
                vol = state.MasterVolume;
            }
            try { CoreAudioInterop.TrySetDefaultEndpointMute(isCapture: false, nextMute); } catch { }
            if (showPopup && !state.IslandOpen)
            {
                lock (state.SyncRoot) ShowVolumeToastLocked(state, vol, nextMute);
            }
        }

        public static void SetGlobalMicMute(GlobalAppState state, bool mute, bool showNotice = true)
        {
            lock (state.SyncRoot)
            {
                state.GlobalMicMuted = mute;
                if (mute) state.MicPeakLevel = 0.0f;
            }

            try
            {
                CoreAudioInterop.TrySetAllCaptureEndpointsMute(mute);
            }
            catch { }

            if (showNotice)
            {
                lock (state.SyncRoot)
                {
                    if (state.Settings.ShowGlobalMuteNotice)
                    {
                        state.ToastPopupType = TopPopupType.MicMute;
                        state.ToastTitle = mute ? "muted" : "unmuted";
                        state.ToastSubtitle = "Ctrl+Alt+M";
                        state.ToastAccent = mute ? Color.FromArgb(255, 255, 69, 58) : Color.FromArgb(255, 48, 209, 88);
                        state.ToastIsReminder = false;
                        state.ToastActive = true;
                        state.ToastExpireMs = ConfigManager.GetTickMs() + (long)(state.Settings.NoticeDurationSec * 1000.0f);
                    }
                }
            }
        }

        public static void ToggleGlobalMicMute(GlobalAppState state)
        {
            bool newMute;
            lock (state.SyncRoot) newMute = !state.GlobalMicMuted;
            SetGlobalMicMute(state, newMute, showNotice: true);
        }

        public static void PushNotification(
            GlobalAppState state, string appName, string title, string body, Color accent,
            int processId = 0, string targetUrl = "", bool showNotchToast = true)
        {
            if (state == null || !state.Settings.NotificationsInIsland || (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))) return;
            // Respect user-excluded notification apps
            var excluded = state.Settings.ExcludedNotificationApps;
            if (excluded != null && excluded.Count > 0 && !string.IsNullOrWhiteSpace(appName))
            {
                foreach (string ex in excluded)
                {
                    if (!string.IsNullOrWhiteSpace(ex) &&
                        appName.Contains(ex.Trim(), StringComparison.OrdinalIgnoreCase))
                        return;
                }
            }
            long nowMs = ConfigManager.GetTickMs();
            bool inserted = false;
            lock (state.SyncRoot)
            {
                // Deduplicate identical alerts within 20 seconds so false/duplicate bursts never spam the notch
                for (int i = 0; i < Math.Min(6, state.Notifications.Count); ++i)
                {
                    var existing = state.Notifications[i];
                    if ((nowMs - existing.Id) < 20_000 &&
                        string.Equals(existing.Title, title, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.Body, body, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                state.Notifications.Insert(0, new NotificationItem
                {
                    Id = nowMs,
                    AppName = appName ?? "",
                    Title = title ?? "",
                    Body = body ?? "",
                    TimeStr = DateTime.Now.ToString(state.Settings.Use24HourClock ? "HH:mm" : "h:mm tt"),
                    RelativeStr = "now",
                    AccentColor = accent,
                    ProcessId = processId,
                    TargetUrl = targetUrl ?? ""
                });
                if (state.Notifications.Count > 24) state.Notifications.RemoveAt(state.Notifications.Count - 1);
                inserted = true;

                if (showNotchToast && !state.FocusModeEnabled)
                {
                    state.ToastPopupType = TopPopupType.Notice;
                    state.ToastTitle = string.IsNullOrWhiteSpace(title) ? appName : title;
                    state.ToastSubtitle = body ?? "";
                    state.ToastAccent = accent;
                    state.ToastIsReminder = false;
                    state.ToastStartMs = nowMs;
                    state.ToastActive = true;
                    state.ToastExpireMs = nowMs + (long)Math.Clamp(state.Settings.NoticeDurationSec * 1000.0f, 2200.0f, 10000.0f);
                }
            }
            if (inserted) NotifyUiWake();
        }

        public static bool IsCloaked(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                const int DWMWA_CLOAKED = 14;
                return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloakedVal, sizeof(int)) == 0 && cloakedVal != 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// Checks whether visible, non-cloaked app windows collectively cover the given monitor working area
        /// (e.g. a maximized window OR two side-by-side tiled/snapped windows). Samples a 16x12 grid.
        /// </summary>
        public static bool IsScreenCoveredByAppWindows(Rectangle workArea)
        {
            if (workArea.Width <= 32 || workArea.Height <= 32) return false;
            var rects = new List<Rectangle>();
            int ownPid = Environment.ProcessId;
            try
            {
                Win32Layered.EnumWindows((hwnd, _) =>
                {
                    try
                    {
                        if (!Win32Layered.IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd)) return true;
                        long ex = Win32Layered.GetWindowLongPtr(hwnd, -20).ToInt64();
                        if ((ex & 0x80L) != 0 || (ex & 0x08000000L) != 0 || (ex & 0x20L) != 0) return true; // TOOLWINDOW | NOACTIVATE | TRANSPARENT
                        Win32Layered.GetWindowThreadProcessId(hwnd, out uint pid);
                        if (pid == 0 || (int)pid == ownPid) return true;
                        var clsSb = new StringBuilder(64);
                        Win32Layered.GetClassNameW(hwnd, clsSb, clsSb.Capacity);
                        string cls = clsSb.ToString();
                        if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                            return true;
                        if (!Win32Layered.GetWindowRect(hwnd, out var rc)) return true;
                        var r = Rectangle.FromLTRB(rc.left, rc.top, rc.right, rc.bottom);
                        if (r.Width < 120 || r.Height < 120) return true;
                        var inter = Rectangle.Intersect(r, workArea);
                        if (inter.Width >= 80 && inter.Height >= 80) rects.Add(inter);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { return false; }

            if (rects.Count == 0) return false;
            const int cols = 16, rows = 12;
            int covered = 0;
            int total = cols * rows;
            for (int gy = 0; gy < rows; ++gy)
            {
                int py = workArea.Top + (int)((gy + 0.5f) * workArea.Height / rows);
                for (int gx = 0; gx < cols; ++gx)
                {
                    int px = workArea.Left + (int)((gx + 0.5f) * workArea.Width / cols);
                    for (int i = 0; i < rects.Count; ++i)
                    {
                        if (rects[i].Contains(px, py)) { covered++; break; }
                    }
                }
            }
            return covered >= (int)(total * 0.90f);
        }

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int pquns);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        private struct MonRect { public int left, top, right, bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out MonRect lpRect);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        private static bool HasMaximizedWindowOnMonitor(Rectangle notchBounds, uint ownPid)
        {
            if (notchBounds.Width <= 0 || notchBounds.Height <= 0) return false;
            bool found = false;
            long notchArea = Math.Max(1L, (long)notchBounds.Width * notchBounds.Height);
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    if (hWnd == IntPtr.Zero || !IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == ownPid) return true;

                    // Skip tool windows, non-activating overlays, click-through layers, and untitled frames
                    int exStyle = GetWindowLong(hWnd, -20 /* GWL_EXSTYLE */);
                    if ((exStyle & 0x00000080 /* WS_EX_TOOLWINDOW */) != 0) return true;
                    if ((exStyle & 0x08000000 /* WS_EX_NOACTIVATE */) != 0) return true;
                    if ((exStyle & 0x00000020 /* WS_EX_TRANSPARENT */) != 0) return true;
                    if (GetWindowTextLength(hWnd) <= 0) return true;

                    if (DwmGetWindowAttribute(hWnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;

                    var clsSb = new System.Text.StringBuilder(128);
                    GetClassName(hWnd, clsSb, clsSb.Capacity);
                    string cls = clsSb.ToString();
                    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                        cls == "Shell_SecondaryTrayWnd" || cls == "NotifyIconOverflowWindow" ||
                        cls == "Windows.UI.Core.CoreWindow" || cls == "ForegroundStaging" ||
                        cls == "Xaml_WindowedPopupClass" || cls == "TaskListThumbnailWnd" ||
                        cls == "MultitaskingViewFrame" || cls == "tooltips_class32" || cls == "#32768")
                        return true;

                    if (!IsZoomed(hWnd)) return true;
                    if (!GetWindowRect(hWnd, out MonRect rc)) return true;
                    int w = rc.right - rc.left;
                    int h = rc.bottom - rc.top;
                    if (w < 200 || h < 120) return true;

                    Rectangle overlap = Rectangle.Intersect(new Rectangle(rc.left, rc.top, w, h), notchBounds);
                    long ovArea = (long)overlap.Width * overlap.Height;
                    if (ovArea < (long)(notchArea * 0.50)) return true;

                    bool touchesTop = rc.top <= notchBounds.Top + 48 && w >= (int)(notchBounds.Width * 0.70f);
                    if (!touchesTop) return true;

                    // Exclude OpenPlayer (live video wallpaper), OpenPixel, shell hosts, and wallpaper engines
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        string pn = p.ProcessName ?? "";
                        if (pn.Equals("OpenPlayer", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("OpenPixel", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("wallpaper32", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("wallpaper64", StringComparison.OrdinalIgnoreCase) ||
                            pn.Equals("Lively", StringComparison.OrdinalIgnoreCase) ||
                            (pn.Equals("explorer", StringComparison.OrdinalIgnoreCase) && cls != "CabinetWClass" && cls != "ExploreWClass"))
                        {
                            return true;
                        }
                    }
                    catch { }

                    found = true;
                    return false;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        public static void OpenNotificationTarget(NotificationItem n)
        {
            if (n == null) return;
            if (!string.IsNullOrWhiteSpace(n.TargetUrl))
            {
                try { Process.Start(new ProcessStartInfo(n.TargetUrl) { UseShellExecute = true }); return; } catch { }
            }

            IntPtr hwnd = IntPtr.Zero;
            if (n.ProcessId > 0)
            {
                try
                {
                    using var p = Process.GetProcessById(n.ProcessId);
                    if (p.MainWindowHandle != IntPtr.Zero) hwnd = p.MainWindowHandle;
                }
                catch { }
            }

            if (hwnd == IntPtr.Zero && !string.IsNullOrWhiteSpace(n.AppName))
            {
                string key = n.AppName.Trim().ToLowerInvariant();
                string alias = key switch
                {
                    var k when k.Contains("chrome") => "chrome",
                    var k when k.Contains("edge") => "msedge",
                    var k when k.Contains("firefox") => "firefox",
                    var k when k.Contains("brave") => "brave",
                    var k when k.Contains("opera") => "opera",
                    var k when k.Contains("visual studio code") || k == "vscode" => "code",
                    var k when k.Contains("discord") => "discord",
                    var k when k.Contains("spotify") => "spotify",
                    var k when k.Contains("telegram") => "telegram",
                    var k when k.Contains("whatsapp") => "whatsapp",
                    var k when k.Contains("slack") => "slack",
                    var k when k.Contains("teams") => "teams",
                    var k when k.Contains("steam") => "steam",
                    var k when k.Contains("outlook") => "olk",
                    var k when k.Contains("settings") => "systemsettings",
                    _ => key.Replace(" ", "")
                };
                try
                {
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            if (p.MainWindowHandle == IntPtr.Zero) continue;
                            string pname = (p.ProcessName ?? "").ToLowerInvariant();
                            string wtitle = (p.MainWindowTitle ?? "").ToLowerInvariant();
                            if (pname == alias || pname.Contains(alias) || alias.Contains(pname) ||
                                pname.Contains(key) || key.Contains(pname) ||
                                (!string.IsNullOrEmpty(wtitle) && (wtitle.Contains(key) || wtitle.Contains(alias))))
                            {
                                hwnd = p.MainWindowHandle;
                                break;
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }

            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9); // SW_RESTORE
                    else ShowWindowAsync(hwnd, 5); // SW_SHOW
                    Win32Layered.SetForegroundWindow(hwnd);
                }
                catch { }
            }
        }

        // ====================================================================
        // Real Display Brightness (WMI + Scaled DDC/CI per Target Monitor)
        // ====================================================================
        public static Screen GetTargetScreen(GlobalAppState state)
        {
            Screen[] screens = Screen.AllScreens;
            if (screens.Length == 0) return Screen.PrimaryScreen;
            int idx = 0;
            if (state != null)
            {
                lock (state.SyncRoot) idx = Math.Clamp(state.Settings.MonitorIndex, 0, screens.Length - 1);
            }
            return screens[idx];
        }

        public static uint ScaleDdcBrightness(float pct0to100, uint minB, uint maxB)
        {
            if (maxB <= minB) return minB;
            float clamped = Math.Clamp(pct0to100, 0.0f, 100.0f);
            uint scaled = minB + (uint)MathF.Round((clamped / 100.0f) * (maxB - minB));
            return Math.Clamp(scaled, minB, maxB);
        }

        public static bool ReadMonitorBrightnessLevel(out float brightness0to100)
            => ReadMonitorBrightnessLevel(GlobalAppState.Instance, out brightness0to100);

        public static bool ReadMonitorBrightnessLevel(GlobalAppState state, out float brightness0to100)
        {
            brightness0to100 = 80.0f;
            Screen target = GetTargetScreen(state);

            // 1. Try DDC/CI on the target monitor first (external monitors & supported panels)
            if (TryReadDdcBrightness(target, out float ddcBr))
            {
                brightness0to100 = ddcBr;
                return true;
            }

            // 2. Try WMI WmiMonitorBrightness (internal laptop displays)
            if (TryReadWmiBrightness(target, out float wmiBr))
            {
                brightness0to100 = wmiBr;
                return true;
            }

            return false;
        }

        private static readonly object BrightnessWriteGate = new();
        private static float _pendingBrightness = -1.0f;
        private static Screen _pendingBrightnessScreen;
        private static GlobalAppState _pendingBrightnessState;
        private static bool _brightnessWriterRunning = false;
        private static long _lastSelfBrightnessWriteMs = 0;

        public static bool IsRecentSelfBrightnessWrite()
            => (ConfigManager.GetTickMs() - System.Threading.Volatile.Read(ref _lastSelfBrightnessWriteMs)) < 700;

        public static void SetMonitorBrightnessLevel(GlobalAppState state, float brightness0to100, bool showPopup = true)
        {
            float clamped = MathF.Round(Math.Clamp(brightness0to100, 0.0f, 100.0f));
            Screen target = GetTargetScreen(state);

            // Update UI state immediately (0ms UI latency) and coalesce DDC/CI + WMI writes on a background thread
            System.Threading.Volatile.Write(ref _lastSelfBrightnessWriteMs, ConfigManager.GetTickMs());
            lock (state.SyncRoot)
            {
                state.MonitorBrightness = clamped;
                if (showPopup && !state.IslandOpen)
                {
                    state.ToastPopupType = TopPopupType.Brightness;
                    state.ToastProgress01 = clamped / 100.0f;
                    state.ToastTitle = $"{(int)clamped}%";
                    state.ToastSubtitle = "Brightness";
                    state.ToastAccent = Color.FromArgb(255, 239, 237, 232);
                    state.ToastIsReminder = false;
                    state.ToastActive = true;
                    state.ToastExpireMs = ConfigManager.GetTickMs() + 2200;
                }
            }

            bool startWorker = false;
            lock (BrightnessWriteGate)
            {
                _pendingBrightness = clamped;
                _pendingBrightnessScreen = target;
                _pendingBrightnessState = state;
                if (!_brightnessWriterRunning)
                {
                    _brightnessWriterRunning = true;
                    startWorker = true;
                }
            }

            if (startWorker)
            {
                _ = Task.Run(() =>
                {
                    while (true)
                    {
                        float val;
                        Screen scr;
                        GlobalAppState st;
                        lock (BrightnessWriteGate)
                        {
                            if (_pendingBrightness < 0.0f)
                            {
                                _brightnessWriterRunning = false;
                                return;
                            }
                            val = _pendingBrightness;
                            scr = _pendingBrightnessScreen;
                            st = _pendingBrightnessState;
                            _pendingBrightness = -1.0f;
                        }
                        try
                        {
                            bool written = TryWriteDdcBrightness(scr, val);
                            if (!written) written = TryWriteWmiBrightness(scr, (byte)val);
                            else TryWriteWmiBrightnessIfMatched(scr, (byte)val);
                            System.Threading.Volatile.Write(ref _lastSelfBrightnessWriteMs, ConfigManager.GetTickMs());
                            if (written && st != null)
                            {
                                lock (st.SyncRoot) st.BrightnessSupported = true;
                            }
                        }
                        catch { }
                    }
                });
            }
        }

        private static IntPtr GetHMonitorForScreen(Screen scr)
        {
            if (scr == null) return MonitorFromPoint(new Win32Layered.POINT { x = 0, y = 0 }, 2);
            var pt = new Win32Layered.POINT
            {
                x = scr.Bounds.Left + scr.Bounds.Width / 2,
                y = scr.Bounds.Top + scr.Bounds.Height / 2
            };
            return MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
        }

        private static bool TryReadDdcBrightness(Screen target, out float brightness0to100)
        {
            brightness0to100 = 80.0f;
            try
            {
                IntPtr hMon = GetHMonitorForScreen(target);
                if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint num) && num > 0)
                {
                    var phys = new PHYSICAL_MONITOR[num];
                    bool ok = false;
                    if (GetPhysicalMonitorsFromHMONITOR(hMon, num, phys))
                    {
                        for (uint i = 0; i < num; ++i)
                        {
                            if (GetMonitorBrightness(phys[i].hPhysicalMonitor, out uint minB, out uint curB, out uint maxB) && maxB > minB)
                            {
                                brightness0to100 = MathF.Round(((float)(curB - minB) * 100.0f) / (maxB - minB));
                                ok = true;
                                break;
                            }
                        }
                        DestroyPhysicalMonitors(num, phys);
                    }
                    if (ok) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool TryWriteDdcBrightness(Screen target, float clamped0to100)
        {
            try
            {
                IntPtr hMon = GetHMonitorForScreen(target);
                if (hMon != IntPtr.Zero && GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint num) && num > 0)
                {
                    var phys = new PHYSICAL_MONITOR[num];
                    bool anyOk = false;
                    if (GetPhysicalMonitorsFromHMONITOR(hMon, num, phys))
                    {
                        for (uint i = 0; i < num; ++i)
                        {
                            if (GetMonitorBrightness(phys[i].hPhysicalMonitor, out uint minB, out uint _, out uint maxB) && maxB > minB)
                            {
                                uint scaled = ScaleDdcBrightness(clamped0to100, minB, maxB);
                                if (SetMonitorBrightness(phys[i].hPhysicalMonitor, scaled)) anyOk = true;
                            }
                        }
                        DestroyPhysicalMonitors(num, phys);
                    }
                    return anyOk;
                }
            }
            catch { }
            return false;
        }

        private static string GetMonitorHardwareTag(Screen scr)
        {
            if (scr == null || string.IsNullOrEmpty(scr.DeviceName)) return "";
            try
            {
                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (EnumDisplayDevicesW(scr.DeviceName, 0, ref dd, 0) && !string.IsNullOrEmpty(dd.DeviceID))
                {
                    // DeviceID looks like "MONITOR\BOE0B33\{guid}\0001"
                    string[] parts = dd.DeviceID.Split('\\');
                    if (parts.Length >= 2) return parts[1];
                }
            }
            catch { }
            return "";
        }

        private static bool TryReadWmiBrightness(Screen target, out float brightness0to100)
        {
            brightness0to100 = 80.0f;
            try
            {
                string hwTag = GetMonitorHardwareTag(target);
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness"));
                using var results = searcher.Get();

                float fallbackVal = -1;
                int count = 0;
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        count++;
                        string inst = obj["InstanceName"]?.ToString() ?? "";
                        float val = Convert.ToSingle(obj["CurrentBrightness"]);
                        if (!string.IsNullOrEmpty(hwTag) && inst.Contains(hwTag, StringComparison.OrdinalIgnoreCase))
                        {
                            brightness0to100 = Math.Clamp(val, 0.0f, 100.0f);
                            return true;
                        }
                        if (fallbackVal < 0) fallbackVal = val;
                    }
                }
                if (fallbackVal >= 0 && (target == null || target.Primary || count == 1))
                {
                    brightness0to100 = Math.Clamp(fallbackVal, 0.0f, 100.0f);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool TryWriteWmiBrightnessIfMatched(Screen target, byte level)
        {
            string hwTag = GetMonitorHardwareTag(target);
            if (string.IsNullOrEmpty(hwTag)) return false;
            return TryWriteWmiBrightnessInternal(target, level, requireMatch: true);
        }

        private static bool TryWriteWmiBrightness(Screen target, byte level)
            => TryWriteWmiBrightnessInternal(target, level, requireMatch: false);

        private static bool TryWriteWmiBrightnessInternal(Screen target, byte level, bool requireMatch)
        {
            try
            {
                string hwTag = GetMonitorHardwareTag(target);
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods"));
                using var results = searcher.Get();

                ManagementObject fallbackObj = null;
                int count = 0;
                foreach (ManagementObject obj in results)
                {
                    count++;
                    string inst = obj["InstanceName"]?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(hwTag) && inst.Contains(hwTag, StringComparison.OrdinalIgnoreCase))
                    {
                        using (obj)
                        {
                            using var inParams = obj.GetMethodParameters("WmiSetBrightness");
                            inParams["Timeout"] = 0u;
                            inParams["Brightness"] = level;
                            obj.InvokeMethod("WmiSetBrightness", inParams, null);
                            fallbackObj?.Dispose();
                            return true;
                        }
                    }
                    if (fallbackObj == null) fallbackObj = obj;
                    else obj.Dispose();
                }
                if (fallbackObj != null)
                {
                    using (fallbackObj)
                    {
                        if (!requireMatch && (target == null || target.Primary || count == 1))
                        {
                            using var inParams = fallbackObj.GetMethodParameters("WmiSetBrightness");
                            inParams["Timeout"] = 0u;
                            inParams["Brightness"] = level;
                            fallbackObj.InvokeMethod("WmiSetBrightness", inParams, null);
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // ====================================================================
        // Real Quick Toggles (Night Light, Wi-Fi, Bluetooth, Focus Mode, Power)
        // ====================================================================
        public static unsafe void SetNightLightEnabled(bool enabled)
        {
            _nightLightAppliedByApp = enabled;
            _nightLightToggledAtMs = Environment.TickCount64;
            try
            {
                IntPtr hdc = Win32Layered.GetDC(IntPtr.Zero);
                if (hdc != IntPtr.Zero)
                {
                    ushort* ramp = stackalloc ushort[3 * 256];
                    for (int i = 0; i < 256; ++i)
                    {
                        int val = i * 257;
                        ramp[i] = (ushort)val;
                        ramp[256 + i] = (ushort)(enabled ? (val * 80 / 100) : val);
                        ramp[512 + i] = (ushort)(enabled ? (val * 58 / 100) : val);
                    }
                    Win32Layered.SetDeviceGammaRamp(hdc, ramp);
                    Win32Layered.ReleaseDC(IntPtr.Zero, hdc);
                }
            }
            catch { }

            // Also update Windows CloudStore Night Light flag when accessible
            try
            {
                const string regPath = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(regPath, writable: true);
                if (key?.GetValue("Data") is byte[] data && data.Length > 24)
                {
                    bool currentlyOn = data[18] == 0x15;
                    if (currentlyOn != enabled)
                    {
                        byte[] next = (byte[])data.Clone();
                        if (enabled)
                        {
                            if (next.Length > 25)
                            {
                                Array.Resize(ref next, next.Length + 2);
                                System.Buffer.BlockCopy(next, 23, next, 25, next.Length - 25);
                                next[18] = 0x15;
                                next[23] = 0x10;
                                next[24] = 0x00;
                            }
                        }
                        else if (next.Length > 26)
                        {
                            System.Buffer.BlockCopy(next, 25, next, 23, next.Length - 25);
                            Array.Resize(ref next, next.Length - 2);
                            next[18] = 0x13;
                        }
                        key.SetValue("Data", next, RegistryValueKind.Binary);
                    }
                }
            }
            catch { }
        }

        private static bool ReadWindowsNightLightEnabled()
        {
            try
            {
                const string regPath = @"Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(regPath);
                if (key?.GetValue("Data") is byte[] data && data.Length > 18)
                    return data[18] == 0x15;
            }
            catch { }
            return false;
        }

        public static void SetWifiEnabled(GlobalAppState state, bool enabled)
        {
            lock (state.SyncRoot) state.WifiEnabled = enabled;
            _lastSyncedWifi = enabled;
            _ = Task.Run(async () =>
            {
                bool done = await TrySetWinRtRadioAsync(RadioKind.WiFi, enabled).ConfigureAwait(false);
                if (!done)
                {
                    try
                    {
                        var psi = new ProcessStartInfo("netsh", $"interface set interface name=\"Wi-Fi\" admin={(enabled ? "enabled" : "disabled")}")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false
                        };
                        using var p = Process.Start(psi);
                        p?.WaitForExit(3000);
                    }
                    catch { }
                }
            });
        }

        public static void SetBluetoothEnabled(GlobalAppState state, bool enabled)
        {
            lock (state.SyncRoot) state.BluetoothEnabled = enabled;
            _lastSyncedBt = enabled;
            _ = Task.Run(async () =>
            {
                await TrySetWinRtRadioAsync(RadioKind.Bluetooth, enabled).ConfigureAwait(false);
            });
        }

        private static async Task<bool> TrySetWinRtRadioAsync(RadioKind kind, bool enabled)
        {
            try
            {
                var access = await Radio.RequestAccessAsync();
                if (access != RadioAccessStatus.Allowed) return false;
                var radios = await Radio.GetRadiosAsync();
                bool any = false;
                foreach (var r in radios)
                {
                    if (r.Kind == kind)
                    {
                        var res = await r.SetStateAsync(enabled ? RadioState.On : RadioState.Off);
                        if (res == RadioAccessStatus.Allowed) any = true;
                    }
                }
                return any;
            }
            catch { return false; }
        }

        public static void SetFocusModeEnabled(GlobalAppState state, bool enabled)
        {
            lock (state.SyncRoot) state.FocusModeEnabled = enabled;
            _lastSyncedFocus = enabled;
            try
            {
                // Publish Windows Quiet Hours / Focus Assist profile state (0=Off, 1=PriorityOnly)
                ulong wnfQuietHours = 0xD83063EA3BC1035UL; // WNF_SHEL_QUIETHOURS_ACTIVE_PROFILE_CHANGED
                int profile = enabled ? 1 : 0;
                RtlPublishWnfStateData(wnfQuietHours, IntPtr.Zero, ref profile, 4, IntPtr.Zero);
            }
            catch { }
        }

        public static void SetPowerMode(GlobalAppState state, int modeIndex)
        {
            int idx = ((modeIndex % 3) + 3) % 3;
            lock (state.SyncRoot) state.PowerModeIndex = idx;
            _lastSyncedPower = idx;

            try
            {
                // 0 = Eco / Better Battery, 1 = Balanced, 2 = Best Performance
                Guid overlayGuid = idx switch
                {
                    0 => new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"),
                    2 => new Guid("ded574b5-45a0-4f42-8737-46345c09c238"),
                    _ => Guid.Empty
                };
                uint rc = PowerSetActiveOverlayScheme(overlayGuid);
                if (rc != 0)
                {
                    Guid scheme = idx switch
                    {
                        0 => new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"),
                        2 => new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"),
                        _ => new Guid("381b4222-f694-41f0-9685-ff5bb260df2e")
                    };
                    PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                }
            }
            catch { }
        }

        private static void SyncInitialSystemToggles(GlobalAppState state)
        {
            bool night = ReadWindowsNightLightEnabled();
            int powerIdx = 1;
            try
            {
                if (PowerGetEffectiveOverlayScheme(out Guid eff) == 0)
                {
                    if (eff == new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a")) powerIdx = 0;
                    else if (eff == new Guid("ded574b5-45a0-4f42-8737-46345c09c238")) powerIdx = 2;
                    else powerIdx = 1;
                }
            }
            catch { }

            bool wifi = true;
            bool bt = true;
            try
            {
                var t = Task.Run(async () =>
                {
                    try
                    {
                        var radios = await Radio.GetRadiosAsync();
                        bool foundW = false, foundB = false;
                        foreach (var r in radios)
                        {
                            if (r.Kind == RadioKind.WiFi) { wifi = r.State == RadioState.On; foundW = true; }
                            if (r.Kind == RadioKind.Bluetooth) { bt = r.State == RadioState.On; foundB = true; }
                        }
                        lock (state.SyncRoot)
                        {
                            if (foundW) state.WifiEnabled = wifi;
                            if (foundB) state.BluetoothEnabled = bt;
                            _lastSyncedWifi = state.WifiEnabled;
                            _lastSyncedBt = state.BluetoothEnabled;
                        }
                    }
                    catch { }
                });
                t.Wait(350);
            }
            catch { }

            lock (state.SyncRoot)
            {
                if (!_nightLightAppliedByApp && Environment.TickCount64 - _nightLightToggledAtMs > 10000)
                    state.NightLightEnabled = night;
                state.PowerModeIndex = powerIdx;
                _lastSyncedWifi = state.WifiEnabled;
                _lastSyncedBt = state.BluetoothEnabled;
                _lastSyncedFocus = state.FocusModeEnabled;
                _lastSyncedPower = state.PowerModeIndex;
                _lastSyncedRecording = state.IsRecordingScreen;
                _toggleBaselineInit = true;
            }
        }

        public static void SyncSystemTogglesIfChanged(GlobalAppState state)
        {
            if (state == null || !_toggleBaselineInit) return;
            bool curW, curB, curF, curR;
            int curP;
            lock (state.SyncRoot)
            {
                curW = state.WifiEnabled;
                curB = state.BluetoothEnabled;
                curF = state.FocusModeEnabled;
                curP = state.PowerModeIndex;
                curR = state.IsRecordingScreen;
            }

            if (curW != _lastSyncedWifi) SetWifiEnabled(state, curW);
            if (curB != _lastSyncedBt) SetBluetoothEnabled(state, curB);
            if (curF != _lastSyncedFocus) SetFocusModeEnabled(state, curF);
            if (curP != _lastSyncedPower) SetPowerMode(state, curP);
            if (curR != _lastSyncedRecording)
            {
                if (curR) StartScreenRecording(state);
                else StopScreenRecording(state);
            }
        }

        // ====================================================================
        // Real WinRT SMTC Media Session + Artwork + Store Icons + LRCLIB Lyrics
        // ====================================================================
        private static void InitializeSmtcAsync(GlobalAppState state)
        {
            if (_smtcInitialized) return;
            _smtcInitialized = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    var mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    lock (MediaLock) _smtcManager = mgr;
                    if (mgr != null)
                    {
                        mgr.SessionsChanged += (_, _) => _ = RefreshSmtcAsync(state);
                        mgr.CurrentSessionChanged += (_, _) => _ = RefreshSmtcAsync(state);
                        await RefreshSmtcAsync(state).ConfigureAwait(false);
                    }
                }
                catch { }
            });
        }

        public static void PollRealMediaSession(GlobalAppState state)
        {
            if (!_smtcInitialized) InitializeSmtcAsync(state);
            _ = RefreshSmtcAsync(state);
        }

        private static bool IsMusicAppExcluded(GlobalAppState state, string aumid)
        {
            if (string.IsNullOrWhiteSpace(aumid)) return false;
            lock (state.SyncRoot)
            {
                foreach (string ex in state.Settings.ExcludedMusicApps)
                {
                    if (string.IsNullOrWhiteSpace(ex)) continue;
                    string stem = Path.GetFileNameWithoutExtension(ex);
                    if (aumid.Contains(ex, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(stem) && aumid.Contains(stem, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static async Task RefreshSmtcAsync(GlobalAppState state, bool forceArtRecheck = false)
        {
            long mySeq = Interlocked.Increment(ref _smtcRefreshSeq);
            GlobalSystemMediaTransportControlsSessionManager mgr;
            lock (MediaLock) mgr = _smtcManager;
            if (mgr == null)
            {
                try
                {
                    mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    lock (MediaLock) _smtcManager = mgr;
                }
                catch { return; }
            }
            if (mgr == null || Volatile.Read(ref _smtcRefreshSeq) != mySeq) return;

            try
            {
                // Prefer an actively Playing session first so paused background tabs never
                // flip-flop over the user's active music player.
                GlobalSystemMediaTransportControlsSession chosen = null;
                var current = mgr.GetCurrentSession();
                bool currentValid = current != null && !IsMusicAppExcluded(state, current.SourceAppUserModelId);
                bool currentPlaying = false;
                if (currentValid)
                {
                    try { currentPlaying = current.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
                    catch { }
                }

                if (currentValid && currentPlaying)
                {
                    chosen = current;
                }
                else
                {
                    var sessions = mgr.GetSessions();
                    GlobalSystemMediaTransportControlsSession firstValid = currentValid ? current : null;
                    foreach (var sess in sessions)
                    {
                        if (sess == null || IsMusicAppExcluded(state, sess.SourceAppUserModelId)) continue;
                        firstValid ??= sess;
                        try
                        {
                            if (sess.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                            {
                                chosen = sess;
                                break;
                            }
                        }
                        catch { }
                    }
                    chosen ??= firstValid;
                }

                lock (MediaLock)
                {
                    _activeSmtcSession = chosen;
                    if (!ReferenceEquals(_subscribedSmtcSession, chosen))
                    {
                        if (_subscribedSmtcSession != null)
                        {
                            try
                            {
                                if (_playbackChangedHandler != null) _subscribedSmtcSession.PlaybackInfoChanged -= _playbackChangedHandler;
                                if (_propsChangedHandler != null) _subscribedSmtcSession.MediaPropertiesChanged -= _propsChangedHandler;
                                if (_timelineChangedHandler != null) _subscribedSmtcSession.TimelinePropertiesChanged -= _timelineChangedHandler;
                            }
                            catch { }
                        }
                        _subscribedSmtcSession = chosen;
                        if (chosen != null)
                        {
                            _playbackChangedHandler = (_, _) => _ = RefreshSmtcAsync(state);
                            _propsChangedHandler = (_, _) => _ = RefreshSmtcAsync(state, forceArtRecheck: true);
                            _timelineChangedHandler = (_, _) => _ = RefreshSmtcAsync(state);
                            try
                            {
                                chosen.PlaybackInfoChanged += _playbackChangedHandler;
                                chosen.MediaPropertiesChanged += _propsChangedHandler;
                                chosen.TimelinePropertiesChanged += _timelineChangedHandler;
                            }
                            catch { }
                        }
                    }
                }

                if (state.Settings.DemoMusicMockup)
                {
                    ApplyDemoMusicMockup(state);
                    return;
                }

                if (chosen == null)
                {
                    if (Volatile.Read(ref _smtcRefreshSeq) == mySeq) SetIdleMediaState(state);
                    return;
                }

                var props = await chosen.TryGetMediaPropertiesAsync();
                if (Volatile.Read(ref _smtcRefreshSeq) != mySeq) return; // Stale call superseded by newer track/event!
                var playback = chosen.GetPlaybackInfo();
                var timeline = chosen.GetTimelineProperties();

                string title = props?.Title?.Trim() ?? "";
                string artist = props?.Artist?.Trim() ?? "";
                string album = props?.AlbumTitle?.Trim() ?? "";
                string aumid = chosen.SourceAppUserModelId ?? "";
                bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
                {
                    SetIdleMediaState(state);
                    return;
                }

                double durSec = 0.0;
                double posSec = 0.0;
                if (timeline != null)
                {
                    durSec = Math.Max(0.0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
                    double basePos = Math.Max(0.0, (timeline.Position - timeline.StartTime).TotalSeconds);
                    if (isPlaying && timeline.LastUpdatedTime != default)
                    {
                        basePos += Math.Max(0.0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds);
                    }
                    if (durSec > 0.1)
                    {
                        posSec = Math.Clamp(basePos, 0.0, durSec);
                    }
                    else
                    {
                        durSec = 0.0; // Never fabricate duration!
                        posSec = basePos > 0.0 ? basePos : Math.Max(0.0, (DateTimeOffset.UtcNow - _unknownDurTrackStartUtc).TotalSeconds);
                    }
                }

                string trackKey = $"{aumid}|{title}|{artist}";
                bool trackChanged;
                bool sourceAppChanged;
                bool playStateChanged;
                lock (state.SyncRoot)
                {
                    sourceAppChanged = state.Media.SourceAppId != aumid;
                    trackChanged = state.Media.Title != title || state.Media.Artist != artist || sourceAppChanged;
                    playStateChanged = !state.Media.HasSession || state.Media.IsPlaying != isPlaying;
                }
                if (trackChanged)
                {
                    _unknownDurTrackStartUtc = DateTimeOffset.UtcNow;
                    _lastTrackChangeMs = Environment.TickCount64;
                    if (durSec <= 0.0) posSec = 0.0;
                }

                Bitmap newArt = null;
                Color domCol = Color.Empty;
                Color secCol = Color.Empty;
                bool hasCurrentArt;
                lock (state.SyncRoot) hasCurrentArt = state.Media.AlbumArt != null;
                bool recentlyChangedTrack = Environment.TickCount64 - _lastTrackChangeMs < 4000;
                bool shouldCheckThumb = props?.Thumbnail != null &&
                    (_cachedMediaArtKey != trackKey || !hasCurrentArt || forceArtRecheck || recentlyChangedTrack);
                bool scheduleDelayedArtRetry = false;
                if (shouldCheckThumb)
                {
                    var (decodedBmp, thumbHash) = await DecodeThumbnailWithHashAsync(props.Thumbnail).ConfigureAwait(false);
                    if (Volatile.Read(ref _smtcRefreshSeq) != mySeq)
                    {
                        decodedBmp?.Dispose();
                        return; // Newer refresh already in flight — never overwrite with stale song art!
                    }
                    if (decodedBmp != null)
                    {
                        bool sameAsPreviousArt = thumbHash != 0 && thumbHash == _cachedMediaArtHash;
                        if (!sameAsPreviousArt || !hasCurrentArt)
                        {
                            newArt = decodedBmp;
                            ExtractAlbumColors(newArt, out domCol, out secCol);
                            _cachedMediaArtHash = thumbHash;
                            _cachedMediaArtKey = trackKey;
                        }
                        else
                        {
                            decodedBmp.Dispose();
                            if (trackChanged) scheduleDelayedArtRetry = true;
                        }
                    }
                    else if (trackChanged)
                    {
                        scheduleDelayedArtRetry = true;
                    }
                }

                string friendlyAppName = null;
                Bitmap appIconBmp = null;
                if (_cachedAppIconId != aumid)
                {
                    (friendlyAppName, appIconBmp) = await ResolveSourceAppDisplayAsync(aumid).ConfigureAwait(false);
                    if (Volatile.Read(ref _smtcRefreshSeq) != mySeq)
                    {
                        newArt?.Dispose();
                        appIconBmp?.Dispose();
                        return;
                    }
                    _cachedAppIconId = aumid;
                }

                if (Volatile.Read(ref _smtcRefreshSeq) != mySeq)
                {
                    newArt?.Dispose();
                    appIconBmp?.Dispose();
                    return;
                }

                lock (state.SyncRoot)
                {
                    state.Media.HasSession = true;
                    state.Media.IsPlaying = isPlaying;
                    state.Media.Title = title;
                    state.Media.Artist = artist;
                    state.Media.Album = album;
                    state.Media.SourceAppId = aumid;
                    if (!string.IsNullOrEmpty(friendlyAppName)) state.Media.SourceAppName = friendlyAppName;
                    else if (string.IsNullOrEmpty(state.Media.SourceAppName)) state.Media.SourceAppName = DeriveFriendlyNameFromAumid(aumid);

                    if (appIconBmp != null)
                    {
                        var oldIcon = state.Media.SourceAppIcon;
                        state.Media.SourceAppIcon = appIconBmp;
                        oldIcon?.Dispose();
                    }
                    else if (sourceAppChanged)
                    {
                        // Never leave a previous player's icon on a new source that
                        // has no resolvable artwork; the card will use its music glyph.
                        var oldIcon = state.Media.SourceAppIcon;
                        state.Media.SourceAppIcon = null;
                        oldIcon?.Dispose();
                    }

                    state.Media.DurationSec = durSec;
                    // Smooth anti-jitter SMTC sync. A stale provider poll repeats its old
                    // position; that must never pull the smooth clock backwards, or the
                    // lyric highlight jumps to the next line and back. Only a provider
                    // value lower than its own previous report is a real backward seek.
                    double prevPos = state.Media.PositionSec;
                    double deltaPos = posSec - prevPos;
                    if (ShouldSnapMediaPosition(trackChanged, isPlaying, prevPos, posSec, _lastRawSmtcPos, state.Media.DurationSec))
                    {
                        state.Media.PositionSec = posSec;
                    }
                    else if (deltaPos > 0.25)
                    {
                        state.Media.PositionSec = prevPos + deltaPos * 0.35;
                    }
                    _lastRawSmtcPos = posSec;
                    state.PlaySpring.SetTarget(isPlaying ? 100.0f : 0.0f, state.Settings.ReduceMotion);

                    if (newArt != null)
                    {
                        var oldArt = state.Media.AlbumArt;
                        state.Media.AlbumArt = newArt;
                        oldArt?.Dispose();
                        state.Media.DominantColor = domCol;
                        state.Media.SecondaryColor = secCol;
                    }
                    else if (trackChanged && props?.Thumbnail == null)
                    {
                        var oldArt = state.Media.AlbumArt;
                        state.Media.AlbumArt = null;
                        oldArt?.Dispose();
                        state.Media.DominantColor = Color.FromArgb(255, 78, 179, 255);
                        state.Media.SecondaryColor = Color.FromArgb(255, 26, 122, 240);
                    }

                    if (trackChanged)
                    {
                        state.FlipSpring.Snap(0.0f);
                        state.FlipSpring.SetTarget(100.0f, state.Settings.ReduceMotion);
                        state.Media.Lyrics.Clear();
                        state.Media.ActiveLyricIndex = -1;
                        state.Media.LyricsTrackKey = "";
                    }

                    UpdateActiveLyricIndexLocked(state);
                }

                if (trackChanged || playStateChanged || newArt != null)
                {
                    NotifyUiWake();
                }

                // Spotify / Chrome / YouTube Music often update Title before fetching the new
                // cover art. Re-poll shortly after a track switch so the real cover lands cleanly.
                if (scheduleDelayedArtRetry)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(450).ConfigureAwait(false);
                        await RefreshSmtcAsync(state, forceArtRecheck: true).ConfigureAwait(false);
                        await Task.Delay(850).ConfigureAwait(false);
                        await RefreshSmtcAsync(state, forceArtRecheck: true).ConfigureAwait(false);
                    });
                }

                if (!string.IsNullOrEmpty(title))
                {
                    string currentLyricsKey;
                    lock (state.SyncRoot) currentLyricsKey = state.Media.LyricsTrackKey;
                    if (currentLyricsKey != trackKey)
                    {
                        StartFetchLyricsAsync(state, trackKey, title, artist, album, durSec);
                    }
                }
            }
            catch { }
        }

        private static Bitmap CreateDemoBotanicalCover()
        {
            var bmp = new Bitmap(256, 256, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, 256, 256),
                Color.FromArgb(255, 18, 56, 40),
                Color.FromArgb(255, 10, 34, 24), 45.0f))
            {
                g.FillRectangle(bg, 0, 0, 256, 256);
            }

            void DrawFlower(float cx, float cy, float petalR, Color petalCol, Color centerCol)
            {
                using var pBr = new SolidBrush(petalCol);
                for (int i = 0; i < 6; ++i)
                {
                    float ang = i * (MathF.PI / 3.0f);
                    float px = cx + MathF.Cos(ang) * (petalR * 0.92f);
                    float py = cy + MathF.Sin(ang) * (petalR * 0.92f);
                    g.FillEllipse(pBr, px - petalR * 0.58f, py - petalR * 0.58f, petalR * 1.16f, petalR * 1.16f);
                }
                using var cBr = new SolidBrush(centerCol);
                g.FillEllipse(cBr, cx - petalR * 0.42f, cy - petalR * 0.42f, petalR * 0.84f, petalR * 0.84f);
            }

            // Matches the reference's signature green botanical "Static Bloom" artwork
            DrawFlower(86, 86, 26, Color.FromArgb(255, 174, 232, 136), Color.FromArgb(255, 16, 46, 34));
            DrawFlower(176, 78, 25, Color.FromArgb(255, 250, 230, 118), Color.FromArgb(255, 16, 46, 34));
            DrawFlower(68, 174, 24, Color.FromArgb(255, 116, 214, 152), Color.FromArgb(255, 16, 46, 34));
            DrawFlower(132, 156, 27, Color.FromArgb(255, 92, 198, 146), Color.FromArgb(255, 16, 46, 34));
            DrawFlower(194, 178, 25, Color.FromArgb(255, 220, 244, 152), Color.FromArgb(255, 16, 46, 34));
            return bmp;
        }

        public static void ApplyDemoMusicMockup(GlobalAppState state)
        {
            if (state == null) return;
            lock (state.SyncRoot)
            {
                if (!state.Settings.DemoMusicMockup)
                {
                    if (state.Media.Title == "Static Bloom" && state.Media.Artist == "Juno Vale")
                    {
                        state.Media.HasSession = false;
                        state.Media.IsPlaying = false;
                        state.Media.Title = "";
                        state.Media.Artist = "";
                        var old = state.Media.AlbumArt;
                        state.Media.AlbumArt = null;
                        old?.Dispose();
                    }
                    return;
                }

                bool needArt = state.Media.AlbumArt == null || state.Media.Title != "Static Bloom";
                state.Media.HasSession = true;
                state.Media.IsPlaying = true;
                state.Media.Title = "Static Bloom";
                state.Media.Artist = "Juno Vale";
                state.Media.Album = "Static Bloom";
                state.Media.SourceAppName = "Spotify";
                state.Media.DurationSec = 231.0;
                state.Media.PositionSec = 122.0;
                state.Media.DominantColor = Color.FromArgb(255, 58, 186, 128);
                state.Media.SecondaryColor = Color.FromArgb(255, 18, 62, 46);
                state.PlaySpring.SetTarget(100.0f, state.Settings.ReduceMotion);
                if (needArt)
                {
                    var old = state.Media.AlbumArt;
                    state.Media.AlbumArt = CreateDemoBotanicalCover();
                    old?.Dispose();
                }
            }
            NotifyUiWake();
        }

        private static void SetIdleMediaState(GlobalAppState state)
        {
            if (state.Settings.DemoMusicMockup)
            {
                ApplyDemoMusicMockup(state);
                return;
            }
            _cachedMediaArtKey = "";
            bool wasActive;
            lock (state.SyncRoot)
            {
                wasActive = state.Media.HasSession || state.Media.IsPlaying;
                state.Media.HasSession = false;
                state.Media.IsPlaying = false;
                state.Media.Title = "";
                state.Media.Artist = "";
                state.Media.Album = "";
                state.Media.SourceAppId = "";
                state.Media.SourceAppName = "";
                state.Media.PositionSec = 0.0;
                state.Media.DurationSec = 0.0;
                state.Media.Lyrics.Clear();
                state.Media.ActiveLyricIndex = -1;
                state.Media.LyricsTrackKey = "";
                state.Media.LyricsFetching = false;
                var oldArt = state.Media.AlbumArt;
                state.Media.AlbumArt = null;
                oldArt?.Dispose();
                var oldIcon = state.Media.SourceAppIcon;
                state.Media.SourceAppIcon = null;
                oldIcon?.Dispose();
                _cachedAppIconId = "";
                _cachedMediaArtKey = "";
                _cachedMediaArtHash = 0;
                state.PlaySpring.SetTarget(0.0f, state.Settings.ReduceMotion);
            }
            if (wasActive) NotifyUiWake();
        }

        private static async Task<(Bitmap Bitmap, ulong Hash)> DecodeThumbnailWithHashAsync(IRandomAccessStreamReference thumbRef)
        {
            try
            {
                using IRandomAccessStreamWithContentType stream = await thumbRef.OpenReadAsync();
                using Stream netStream = stream.AsStreamForRead();
                using var ms = new MemoryStream();
                await netStream.CopyToAsync(ms).ConfigureAwait(false);
                byte[] bytes = ms.ToArray();
                if (bytes.Length == 0) return (null, 0);
                ulong hash = 14695981039346656037UL;
                int step = Math.Max(1, bytes.Length / 2048);
                for (int i = 0; i < bytes.Length; i += step)
                {
                    hash ^= bytes[i];
                    hash *= 1099511628211UL;
                }
                hash ^= (ulong)bytes.Length;
                ms.Position = 0;
                using var src = new Bitmap(ms);
                var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb)
                    .Also(dst => { using var g = Graphics.FromImage(dst); g.DrawImage(src, 0, 0, dst.Width, dst.Height); });
                return (bmp, hash);
            }
            catch { return (null, 0); }
        }

        private static async Task<Bitmap> DecodeThumbnailBitmapAsync(IRandomAccessStreamReference thumbRef)
        {
            try
            {
                using IRandomAccessStreamWithContentType stream = await thumbRef.OpenReadAsync();
                using Stream netStream = stream.AsStreamForRead();
                using var ms = new MemoryStream();
                await netStream.CopyToAsync(ms).ConfigureAwait(false);
                ms.Position = 0;
                using var src = new Bitmap(ms);
                return new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb)
                    .Also(dst => { using var g = Graphics.FromImage(dst); g.DrawImage(src, 0, 0, dst.Width, dst.Height); });
            }
            catch { return null; }
        }

        private static T Also<T>(this T obj, Action<T> act) { act(obj); return obj; }

        private static unsafe void ExtractAlbumColors(Bitmap bmp, out Color dominant, out Color secondary)
        {
            dominant = Color.FromArgb(255, 78, 179, 255);
            secondary = Color.FromArgb(255, 26, 122, 240);
            try
            {
                using var small = new Bitmap(24, 24, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(bmp, 0, 0, 24, 24);
                }
                BitmapData bd = small.LockBits(new Rectangle(0, 0, 24, 24), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var buckets = new Dictionary<int, (int weight, long r, long g, long b)>();
                    long sumR = 0, sumG = 0, sumB = 0, count = 0;
                    byte* ptr = (byte*)bd.Scan0;
                    for (int y = 0; y < 24; ++y)
                    {
                        byte* row = ptr + y * bd.Stride;
                        for (int x = 0; x < 24; ++x)
                        {
                            int b = row[x * 4 + 0];
                            int g = row[x * 4 + 1];
                            int r = row[x * 4 + 2];
                            sumR += r; sumG += g; sumB += b; count++;

                            int max = Math.Max(r, Math.Max(g, b));
                            int min = Math.Min(r, Math.Min(g, b));
                            int sat = max - min;
                            int lum = (r * 299 + g * 587 + b * 114) / 1000;
                            if (lum < 22 || lum > 240) continue;

                            int w = 1 + (sat * 4) / 255;
                            int key = ((r >> 5) << 6) | ((g >> 5) << 3) | (b >> 5);
                            if (buckets.TryGetValue(key, out var acc))
                                buckets[key] = (acc.weight + w, acc.r + r * w, acc.g + g * w, acc.b + b * w);
                            else
                                buckets[key] = (w, r * w, g * w, b * w);
                        }
                    }

                    if (buckets.Count > 0)
                    {
                        var sorted = new List<(int weight, Color col)>(buckets.Count);
                        foreach (var kv in buckets.Values)
                        {
                            sorted.Add((kv.weight, Color.FromArgb(255, (int)(kv.r / kv.weight), (int)(kv.g / kv.weight), (int)(kv.b / kv.weight))));
                        }
                        sorted.Sort((a, b) => b.weight.CompareTo(a.weight));
                        dominant = sorted[0].col;
                        secondary = sorted.Count > 1 ? sorted[1].col : ControlPaint.Dark(dominant, 0.25f);
                    }
                    else if (count > 0)
                    {
                        dominant = Color.FromArgb(255, (int)(sumR / count), (int)(sumG / count), (int)(sumB / count));
                        secondary = ControlPaint.Dark(dominant, 0.2f);
                    }
                }
                finally { small.UnlockBits(bd); }
            }
            catch { }
        }

        private static string DeriveFriendlyNameFromAumid(string aumid)
        {
            if (string.IsNullOrWhiteSpace(aumid)) return "";
            if (aumid.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return Path.GetFileNameWithoutExtension(aumid);
            int bang = aumid.IndexOf('!');
            string pkg = bang > 0 ? aumid.Substring(0, bang) : aumid;
            int under = pkg.IndexOf('_');
            if (under > 0) pkg = pkg.Substring(0, under);
            int dot = pkg.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < pkg.Length) pkg = pkg.Substring(dot + 1);
            return pkg;
        }

        private static async Task<(string name, Bitmap icon)> ResolveSourceAppDisplayAsync(string aumid)
        {
            if (string.IsNullOrWhiteSpace(aumid)) return ("", null);
            try
            {
                if (aumid.Contains('!'))
                {
                    var info = AppInfo.GetFromAppUserModelId(aumid);
                    if (info != null)
                    {
                        string name = info.DisplayInfo?.DisplayName ?? DeriveFriendlyNameFromAumid(aumid);
                        Bitmap bmp = null;
                        try
                        {
                            var logoRef = info.DisplayInfo?.GetLogo(new Windows.Foundation.Size(48, 48));
                            if (logoRef != null) bmp = await DecodeThumbnailBitmapAsync(logoRef).ConfigureAwait(false);
                        }
                        catch { }
                        return (name, bmp);
                    }
                }
            }
            catch { }

            try
            {
                string stem = Path.GetFileNameWithoutExtension(aumid);
                if (!string.IsNullOrEmpty(stem))
                {
                    var procs = Process.GetProcessesByName(stem);
                    foreach (var p in procs)
                    {
                        try
                        {
                            string path = p.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                            {
                                string desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
                                using Icon ic = Icon.ExtractAssociatedIcon(path);
                                return (string.IsNullOrWhiteSpace(desc) ? stem : desc.Trim(), ic?.ToBitmap());
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
            }
            catch { }

            return (DeriveFriendlyNameFromAumid(aumid), null);
        }

        private static void StartFetchLyricsAsync(GlobalAppState state, string trackKey, string title, string artist, string album, double durationSec)
        {
            CancellationTokenSource nextCts;
            lock (MediaLock)
            {
                _lyricsCts?.Cancel();
                _lyricsCts?.Dispose();
                _lyricsCts = new CancellationTokenSource();
                nextCts = _lyricsCts;
            }
            lock (state.SyncRoot)
            {
                state.Media.LyricsTrackKey = trackKey;
                state.Media.LyricsFetching = true;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // Clean Spotify / YouTube / YouTube Music titles & artists for high-hit synced lyrics lookup
                    string cleanTitle = CleanMediaTitleForLyrics(title);
                    string cleanArtist = CleanMediaArtistForLyrics(artist);
                    if (cleanTitle.Contains(" - ") && (string.IsNullOrWhiteSpace(cleanArtist) || cleanArtist.Contains("VEVO", StringComparison.OrdinalIgnoreCase) || cleanArtist.Contains("Topic", StringComparison.OrdinalIgnoreCase)))
                    {
                        var parts = cleanTitle.Split(" - ", 2, StringSplitOptions.TrimEntries);
                        if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                        {
                            cleanArtist = parts[0];
                            cleanTitle = parts[1];
                        }
                    }

                    List<LyricLine> parsed = null;
                    // 1. Try exact LRCLIB /api/get first
                    var url = new StringBuilder("https://lrclib.net/api/get?track_name=");
                    url.Append(Uri.EscapeDataString(cleanTitle));
                    if (!string.IsNullOrWhiteSpace(cleanArtist)) url.Append("&artist_name=").Append(Uri.EscapeDataString(cleanArtist));
                    if (!string.IsNullOrWhiteSpace(album)) url.Append("&album_name=").Append(Uri.EscapeDataString(album));
                    if (durationSec > 1.0) url.Append("&duration=").Append((int)Math.Round(durationSec));

                    using (var resp = await SharedHttp.GetAsync(url.ToString(), nextCts.Token).ConfigureAwait(false))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            string json = await resp.Content.ReadAsStringAsync(nextCts.Token).ConfigureAwait(false);
                            using var doc = JsonDocument.Parse(json);
                            parsed = ExtractLyricsFromLrcLibObject(doc.RootElement);
                        }
                    }

                    // 2. Fallback to LRCLIB /api/search (handles YouTube Music, remixes, channel names, slight duration diffs)
                    if (parsed == null || parsed.Count == 0)
                    {
                        string query = string.IsNullOrWhiteSpace(cleanArtist) ? cleanTitle : $"{cleanArtist} {cleanTitle}";
                        string searchUrl = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(query);
                        using var sResp = await SharedHttp.GetAsync(searchUrl, nextCts.Token).ConfigureAwait(false);
                        if (sResp.IsSuccessStatusCode)
                        {
                            string sJson = await sResp.Content.ReadAsStringAsync(nextCts.Token).ConfigureAwait(false);
                            using var sDoc = JsonDocument.Parse(sJson);
                            if (sDoc.RootElement.ValueKind == JsonValueKind.Array)
                            {
                                List<LyricLine> plainFallback = null;
                                foreach (var item in sDoc.RootElement.EnumerateArray())
                                {
                                    if (item.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String)
                                    {
                                        string synced = sProp.GetString();
                                        if (!string.IsNullOrWhiteSpace(synced))
                                        {
                                            parsed = ParseLrcLyrics(synced);
                                            if (parsed.Count > 0) break;
                                        }
                                    }
                                    if (plainFallback == null && item.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String)
                                    {
                                        var pl = ParsePlainLyrics(pProp.GetString());
                                        if (pl.Count > 0) plainFallback = pl;
                                    }
                                }
                                if ((parsed == null || parsed.Count == 0) && plainFallback != null)
                                    parsed = plainFallback;
                            }
                        }
                    }

                    lock (state.SyncRoot)
                    {
                        if (state.Media.LyricsTrackKey == trackKey)
                        {
                            state.Media.Lyrics.Clear();
                            if (parsed != null) state.Media.Lyrics.AddRange(parsed);
                            state.Media.LyricsFetching = false;
                            UpdateActiveLyricIndexLocked(state);
                        }
                    }
                }
                catch
                {
                    lock (state.SyncRoot) state.Media.LyricsFetching = false;
                }
            }, nextCts.Token);
        }

        private static List<LyricLine> ExtractLyricsFromLrcLibObject(JsonElement el)
        {
            string synced = el.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String
                ? sProp.GetString() : null;
            string plain = el.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String
                ? pProp.GetString() : null;
            return !string.IsNullOrWhiteSpace(synced) ? ParseLrcLyrics(synced) : ParsePlainLyrics(plain);
        }

        private static string CleanMediaTitleForLyrics(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = Regex.Replace(raw, @"\s*[\(\[](?:official\s*(?:music\s*)?video|official\s*audio|lyric(?:s)?\s*video|lyrics|audio|hd|4k|mv|visualizer|live)[\)\]]", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s*[\(\[](?:feat\.?|ft\.?)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
            return s.Trim();
        }

        private static string CleanMediaArtistForLyrics(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = Regex.Replace(raw, @"\s*-\s*Topic$", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"VEVO$", "", RegexOptions.IgnoreCase);
            return s.Trim();
        }

        private static readonly Regex LrcTagRegex = new(@"\[(\d{1,3}):(\d{2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);

        public static List<LyricLine> ParseLrcLyrics(string lrcText)
        {
            var list = new List<LyricLine>();
            if (string.IsNullOrWhiteSpace(lrcText)) return list;
            foreach (string rawLine in lrcText.Split('\n'))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                var matches = LrcTagRegex.Matches(line);
                if (matches.Count == 0) continue;
                string lyricText = LrcTagRegex.Replace(line, "").Trim();
                if (string.IsNullOrEmpty(lyricText)) lyricText = "♪";
                foreach (Match m in matches)
                {
                    if (!int.TryParse(m.Groups[1].Value, out int min)) continue;
                    if (!int.TryParse(m.Groups[2].Value, out int sec)) continue;
                    double frac = 0.0;
                    if (m.Groups[3].Success)
                    {
                        string fStr = m.Groups[3].Value;
                        if (double.TryParse(fStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out double fVal))
                            frac = fVal / Math.Pow(10.0, fStr.Length);
                    }
                    list.Add(new LyricLine { TimestampSec = min * 60.0 + sec + frac, Text = lyricText });
                }
            }
            list.Sort((a, b) => a.TimestampSec.CompareTo(b.TimestampSec));
            return list;
        }

        private static List<LyricLine> ParsePlainLyrics(string plainText)
        {
            var list = new List<LyricLine>();
            if (string.IsNullOrWhiteSpace(plainText)) return list;
            foreach (string rawLine in plainText.Split('\n'))
            {
                string line = rawLine.Trim();
                if (!string.IsNullOrEmpty(line))
                    list.Add(new LyricLine { TimestampSec = -1.0, Text = line });
            }
            return list;
        }

        private static double _lastRawSmtcPos = -1.0;
        private static long _lastMediaClockAdvanceMs;

        /// <summary>Marks that the high-frequency render loop advanced the song clock.</summary>
        public static void NoteMediaClockAdvance()
            => Interlocked.Exchange(ref _lastMediaClockAdvanceMs, Environment.TickCount64);

        /// <summary>True when the render loop is paused and the 1 Hz fallback must advance the song clock.</summary>
        public static bool MediaClockIsStale()
            => Environment.TickCount64 - Interlocked.Read(ref _lastMediaClockAdvanceMs) > 900;

        /// <summary>
        /// The one place that advances the smooth playback clock. Called per frame
        /// while rendering, or once per second when the render loop is paused.
        /// </summary>
        public static void AdvanceMediaClockLocked(GlobalAppState state, double seconds)
        {
            if (state == null || !state.Media.HasSession || !state.Media.IsPlaying) return;
            state.Media.PositionSec += seconds;
            if (state.Media.DurationSec > 0.1)
            {
                state.Media.PositionSec = Math.Min(state.Media.PositionSec, state.Media.DurationSec);
            }
            NoteMediaClockAdvance();
            UpdateActiveLyricIndexLocked(state);
        }

        /// <summary>
        /// True when a raw media-session position should replace the smooth clock.
        /// A stale provider repeats its old value and must not pull the clock back;
        /// only a raw value lower than the previous report is a real backward seek.
        /// </summary>
        public static bool ShouldSnapMediaPosition(bool trackChanged, bool isPlaying, double previousPos,
            double rawPos, double lastRawPos, double durationSec)
        {
            if (trackChanged || !isPlaying || previousPos <= 0.05) return true;
            bool providerWentBack = lastRawPos >= 0.0 && rawPos < lastRawPos - 0.75;
            bool loopWrap = durationSec > 0.1 && rawPos < 1.0 && previousPos > durationSec - 3.0;
            return providerWentBack || loopWrap || rawPos - previousPos > 2.2;
        }

        public static void UpdateActiveLyricIndexLocked(GlobalAppState state)
        {
            var lyrics = state.Media.Lyrics;
            if (lyrics.Count == 0) { state.Media.ActiveLyricIndex = -1; return; }
            // +0.18s visual lead matches Spotify's live highlight cadence precisely
            double pos = state.Media.PositionSec + 0.18;
            int active = -1;
            for (int i = 0; i < lyrics.Count; ++i)
            {
                if (lyrics[i].TimestampSec >= 0.0 && pos >= lyrics[i].TimestampSec)
                    active = i;
                else if (lyrics[i].TimestampSec > pos)
                    break;
            }
            state.Media.ActiveLyricIndex = active;
        }

        public static void MediaTogglePlayPause(GlobalAppState state)
        {
            GlobalSystemMediaTransportControlsSession sess;
            lock (MediaLock) sess = _activeSmtcSession;

            lock (state.SyncRoot)
            {
                if (!state.Media.HasSession) return;
                state.Media.IsPlaying = !state.Media.IsPlaying;
                state.PlaySpring.SetTarget(state.Media.IsPlaying ? 100.0f : 0.0f, state.Settings.ReduceMotion);
            }
            NotifyUiWake();
            if (sess == null) return;
            _ = Task.Run(async () =>
            {
                try { await sess.TryTogglePlayPauseAsync(); } catch { }
                await RefreshSmtcAsync(state).ConfigureAwait(false);
            });
        }

        public static void MediaNextTrack(GlobalAppState state)
        {
            GlobalSystemMediaTransportControlsSession sess;
            lock (MediaLock) sess = _activeSmtcSession;
            if (sess == null) return;

            _ = Task.Run(async () =>
            {
                try { await sess.TrySkipNextAsync(); } catch { }
                await Task.Delay(180).ConfigureAwait(false);
                await RefreshSmtcAsync(state).ConfigureAwait(false);
            });
        }

        public static void MediaPreviousTrack(GlobalAppState state)
        {
            GlobalSystemMediaTransportControlsSession sess;
            lock (MediaLock) sess = _activeSmtcSession;
            if (sess == null) return;

            _ = Task.Run(async () =>
            {
                try { await sess.TrySkipPreviousAsync(); } catch { }
                await Task.Delay(180).ConfigureAwait(false);
                await RefreshSmtcAsync(state).ConfigureAwait(false);
            });
        }

        public static void SeekMediaPosition(GlobalAppState state, double positionSec)
        {
            double clamped = Math.Max(0.0, positionSec);
            lock (state.SyncRoot)
            {
                if (state.Media.DurationSec > 0.1) clamped = Math.Clamp(clamped, 0.0, state.Media.DurationSec);
                state.Media.PositionSec = clamped;
                UpdateActiveLyricIndexLocked(state);
            }
            GlobalSystemMediaTransportControlsSession sess;
            lock (MediaLock) sess = _activeSmtcSession;
            if (sess == null) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    var tl = sess.GetTimelineProperties();
                    long targetTicks = (tl?.StartTime.Ticks ?? 0L) + TimeSpan.FromSeconds(clamped).Ticks;
                    await sess.TryChangePlaybackPositionAsync(targetTicks);
                }
                catch { }
            });
        }

        // ====================================================================
        // Free Buff & AI Coding Agents Live Detector (with Antigravity & Pruning)
        // ====================================================================
        private static readonly Dictionary<int, (TimeSpan Cpu, long TickMs)> _agentCpuCache = new();
        // Sustained-work gate: idling at an empty prompt is not a finished task.
        private static readonly Dictionary<int, long> _agentBusySinceMs = new();
        private const long AgentMeaningfulWorkMs = 9000;

        // Disarm latch for process-based agents (e.g. Free Buff): after notifying once,
        // stay completely silent until the user actually interacts with the agent window
        // (new input while that agent is foreground) and it finishes a new sustained turn.
        private sealed class ProcessNotifyLatch
        {
            public bool Disarmed;
            public uint LastInputTickAtNotify;
        }
        private static readonly Dictionary<string, ProcessNotifyLatch> _processNotifyLatches = new(StringComparer.OrdinalIgnoreCase);

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        private static uint GetLastUserInputTick()
        {
            try
            {
                var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
                if (GetLastInputInfo(ref info)) return info.dwTime;
            }
            catch { }
            return 0;
        }

        private sealed class TranscriptTracker
        {
            public string FilePath = "";
            public long LastLength = -1;
            public long LastNotifiedLength = -1;
            public string LastNotifiedKey = "";
            public string LastUserPromptPreview = "";
            public bool SawActiveTurn = false;
            public bool BaselineSet = false;
            public string PendingReplyKey = "";
            public long PendingReplyLength = -1;
            public long PendingReplySinceMs = 0;
            public bool PendingAwaitingInput = false;
            public bool PendingStopped = false;
        }

        private static readonly Dictionary<string, TranscriptTracker> _transcriptTrackers = new(StringComparer.OrdinalIgnoreCase);

        internal static string CleanPromptPreview(string raw, int maxLen = 58)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw;
            // Strip XML wrappers such as <USER_REQUEST> ... </USER_REQUEST>
            int reqStart = s.IndexOf("<USER_REQUEST>", StringComparison.OrdinalIgnoreCase);
            if (reqStart >= 0)
            {
                s = s.Substring(reqStart + "<USER_REQUEST>".Length);
                int reqEnd = s.IndexOf("</USER_REQUEST>", StringComparison.OrdinalIgnoreCase);
                if (reqEnd >= 0) s = s.Substring(0, reqEnd);
            }
            // Collapse whitespace/newlines into single spaces
            var sb = new StringBuilder(Math.Min(s.Length, maxLen + 8));
            bool prevWs = true;
            for (int i = 0; i < s.Length && sb.Length < maxLen + 2; ++i)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!prevWs) { sb.Append(' '); prevWs = true; }
                }
                else
                {
                    sb.Append(c);
                    prevWs = false;
                }
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length > maxLen)
                cleaned = cleaned.Substring(0, maxLen - 1).TrimEnd() + "\u2026";
            return cleaned;
        }

        private static string ExtractLatestUserPromptPreview(string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            // Prefer native Rust reverse-scanner when available (zero managed allocation)
            if (RustNativeBridge.TryExtractJsonlLastPrompt(path, out string nativeRaw) && !string.IsNullOrWhiteSpace(nativeRaw))
            {
                string preview = CleanPromptPreview(nativeRaw);
                if (!string.IsNullOrEmpty(preview)) return preview;
            }
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length == 0) return "";
                int readLen = (int)Math.Min(fs.Length, 131072);
                fs.Seek(-readLen, SeekOrigin.End);
                byte[] buf = new byte[readLen];
                int n = fs.Read(buf, 0, readLen);
                if (n <= 0) return "";
                string tail = Encoding.UTF8.GetString(buf, 0, n);
                string[] lines = tail.Split('\n');
                for (int i = lines.Length - 1; i >= 0; --i)
                {
                    string s = lines[i].Trim();
                    if (s.Length < 10 || s[0] != '{' || s[s.Length - 1] != '}') continue;
                    bool isUserLine = label.Equals("Antigravity", StringComparison.OrdinalIgnoreCase)
                        ? s.Contains("\"USER_INPUT\"", StringComparison.OrdinalIgnoreCase)
                        : (s.Contains("\"role\":\"user\"", StringComparison.OrdinalIgnoreCase) ||
                           s.Contains("\"role\": \"user\"", StringComparison.OrdinalIgnoreCase) ||
                           s.Contains("\"type\":\"user\"", StringComparison.OrdinalIgnoreCase));
                    if (!isUserLine) continue;

                    using var doc = JsonDocument.Parse(s);
                    var root = doc.RootElement;
                    string rawText = null;
                    if (root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                        rawText = cEl.GetString();
                    else if (root.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                        rawText = tEl.GetString();
                    else if (root.TryGetProperty("message", out var mEl))
                    {
                        if (mEl.ValueKind == JsonValueKind.String) rawText = mEl.GetString();
                        else if (mEl.ValueKind == JsonValueKind.Object && mEl.TryGetProperty("content", out var mcEl) && mcEl.ValueKind == JsonValueKind.String)
                            rawText = mcEl.GetString();
                    }
                    string preview = CleanPromptPreview(rawText);
                    if (!string.IsNullOrEmpty(preview)) return preview;
                }
            }
            catch { }
            return "";
        }

        private static string ReadLastNonEmptyJsonLine(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length == 0) return "";
                int readLen = (int)Math.Min(fs.Length, 16384);
                fs.Seek(-readLen, SeekOrigin.End);
                byte[] buf = new byte[readLen];
                int n = fs.Read(buf, 0, readLen);
                if (n <= 0) return "";
                string tail = Encoding.UTF8.GetString(buf, 0, n);
                string[] lines = tail.Split('\n');
                for (int i = lines.Length - 1; i >= 0; --i)
                {
                    string s = lines[i].Trim();
                    if (s.Length > 2 && s[0] == '{' && s[s.Length - 1] == '}') return s;
                }
            }
            catch { }
            return "";
        }

        private static readonly Color AgentFinishedColor = Color.FromArgb(255, 48, 209, 88);   // Green: finished
        private static readonly Color AgentNeedsInputColor = Color.FromArgb(255, 255, 214, 10); // Yellow: awaiting input
        private static readonly Color AgentStoppedColor = Color.FromArgb(255, 255, 69, 58);     // Red: stopped / error

        private static void TriggerAgentAlert(
            GlobalAppState state, string agentType, string title, string subtitle, Color statusColor, int processId = 0)
        {
            if (state == null || !state.Settings.NotificationsInIsland) return;
            long tNow = ConfigManager.GetTickMs();
            if (!state.FocusModeEnabled)
            {
                lock (state.SyncRoot)
                {
                    state.ToastPopupType = TopPopupType.AgentNudge;
                    state.ToastAppName = agentType ?? "";
                    state.ToastTitle = title ?? "";
                    state.ToastSubtitle = subtitle ?? "";
                    state.ToastAccent = statusColor;
                    state.ToastIsReminder = false;
                    state.ToastStartMs = tNow;
                    state.ToastExpireMs = tNow + 3800;
                    state.ToastActive = true;
                }
            }
            PushNotification(state, agentType, title, subtitle, statusColor, processId: processId, showNotchToast: false);
            RequestUiWake();
        }

        /// <summary>
        /// Inspects the last JSONL line of an AI agent transcript to determine with 100% precision
        /// whether the agent is still working vs. finished, awaiting input, or stopped unexpectedly.
        /// </summary>
        private static void ClassifyTranscriptTail(
            string label, string lastLine,
            out bool isWorkingStep, out bool isFinalReply, out bool isAwaitingInput, out bool isStopped, out string replyKey)
        {
            isWorkingStep = false;
            isFinalReply = false;
            isAwaitingInput = false;
            isStopped = false;
            replyKey = "";
            if (string.IsNullOrWhiteSpace(lastLine)) return;

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(lastLine);
                var root = doc.RootElement;

                if (label.Equals("Antigravity", StringComparison.OrdinalIgnoreCase))
                {
                    string type = root.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                    string status = root.TryGetProperty("status", out var st) ? (st.GetString() ?? "") : "";
                    string stepIdx = root.TryGetProperty("step_index", out var si) ? si.ToString() : "";
                    bool hasToolCalls = root.TryGetProperty("tool_calls", out var tc) &&
                                        tc.ValueKind == System.Text.Json.JsonValueKind.Array &&
                                        tc.GetArrayLength() > 0;

                    if (status.Equals("ERROR", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("FAILED", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("ABORTED", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("STOPPED", StringComparison.OrdinalIgnoreCase))
                    {
                        isStopped = true;
                        replyKey = "ag-stop:" + stepIdx;
                        return;
                    }

                    if (status.Equals("WAITING_FOR_USER", StringComparison.OrdinalIgnoreCase) ||
                        status.Equals("AWAITING_INPUT", StringComparison.OrdinalIgnoreCase) ||
                        lastLine.Contains("\"ask_question\"", StringComparison.OrdinalIgnoreCase) ||
                        lastLine.Contains("\"notify_user\"", StringComparison.OrdinalIgnoreCase))
                    {
                        isAwaitingInput = true;
                        replyKey = "ag-wait:" + stepIdx;
                        return;
                    }

                    if (type.Equals("USER_INPUT", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("GENERIC", StringComparison.OrdinalIgnoreCase) ||
                        (type.Equals("PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) && (hasToolCalls || !status.Equals("DONE", StringComparison.OrdinalIgnoreCase))))
                    {
                        isWorkingStep = true;
                        return;
                    }

                    if (type.Equals("PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) &&
                        status.Equals("DONE", StringComparison.OrdinalIgnoreCase) &&
                        !hasToolCalls)
                    {
                        // Only treat as a real final reply if the step actually emitted visible
                        // user-facing response text (not a thinking-only / intermediate planner step!).
                        bool hasVisibleReply = false;
                        foreach (string field in new[] { "response", "text", "content", "message", "final_response" })
                        {
                            if (root.TryGetProperty(field, out var repProp) &&
                                repProp.ValueKind == System.Text.Json.JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(repProp.GetString()))
                            {
                                hasVisibleReply = true;
                                break;
                            }
                        }
                        if (hasVisibleReply)
                        {
                            isFinalReply = true;
                            replyKey = "ag:" + stepIdx;
                        }
                        else
                        {
                            // Thinking-only step with no visible message yet -> still working!
                            isWorkingStep = true;
                        }
                        return;
                    }
                    return;
                }

                // Claude Code / Codex / Gemini CLI JSONL formats
                string role = root.TryGetProperty("role", out var rp) ? (rp.GetString() ?? "") : "";
                string evType = root.TryGetProperty("type", out var et) ? (et.GetString() ?? "") : "";
                string evStatus = root.TryGetProperty("status", out var es) ? (es.GetString() ?? "") : "";
                string ts = root.TryGetProperty("timestamp", out var tsp) ? tsp.ToString() : lastLine.GetHashCode().ToString();

                if (evType.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("aborted", StringComparison.OrdinalIgnoreCase) ||
                    evStatus.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                    evStatus.Equals("stopped", StringComparison.OrdinalIgnoreCase) ||
                    evStatus.Equals("cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    isStopped = true;
                    replyKey = label + "-stop:" + ts;
                    return;
                }

                if (evType.Equals("permission_request", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("input_required", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("needs_input", StringComparison.OrdinalIgnoreCase) ||
                    evStatus.Equals("waiting_for_user", StringComparison.OrdinalIgnoreCase) ||
                    lastLine.Contains("\"ask_user\"", StringComparison.OrdinalIgnoreCase) ||
                    lastLine.Contains("\"ask_question\"", StringComparison.OrdinalIgnoreCase))
                {
                    isAwaitingInput = true;
                    replyKey = label + "-wait:" + ts;
                    return;
                }

                bool isToolStep = lastLine.Contains("\"tool_use\"", StringComparison.OrdinalIgnoreCase) ||
                                  lastLine.Contains("\"tool_calls\"", StringComparison.OrdinalIgnoreCase) ||
                                  lastLine.Contains("\"function_call\"", StringComparison.OrdinalIgnoreCase) ||
                                  lastLine.Contains("\"tool_result\"", StringComparison.OrdinalIgnoreCase);

                if (role.Equals("user", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("user", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("progress", StringComparison.OrdinalIgnoreCase) ||
                    isToolStep)
                {
                    isWorkingStep = true;
                    return;
                }

                if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("assistant", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("agent_message", StringComparison.OrdinalIgnoreCase) ||
                    evType.Equals("task_complete", StringComparison.OrdinalIgnoreCase))
                {
                    isFinalReply = true;
                    replyKey = label + ":" + ts;
                }
            }
            catch { }
        }

        // Walking every transcript folder of every coding tool costs seconds of disk
        // work, and it ran whenever the island was open. Twice a minute is enough
        // for a badge, and a frozen run does not read the disk at all.
        private static long _lastTranscriptPollMs;
        private const int TranscriptScanBudget = 1500;

        private static void PollAgentTranscripts(GlobalAppState state, string userProf, long nowMs)
        {
            if (IslandMainForm.FreezeMode) return;
            long nowTick = Environment.TickCount64;
            if (nowTick - _lastTranscriptPollMs < 30000) return;
            _lastTranscriptPollMs = nowTick;
            int scanned = 0;
            // Real turn-completion tracking for Antigravity, Claude Code, Codex, and Gemini CLI via live JSONL logs.
            // Strictly inspects the actual final JSONL step so it NEVER fires while the AI is still thinking/calling tools,
            // NEVER fires when simply opening a chat, and fires ONCE per finished reply (never repeats).
            (string Label, string Root, string Pattern)[] sources =
            {
                ("Antigravity", Path.Combine(userProf, ".gemini", "antigravity", "brain"), "transcript.jsonl"),
                ("Claude Code", Path.Combine(userProf, ".claude", "projects"), "*.jsonl"),
                ("Codex", Path.Combine(userProf, ".codex", "sessions"), "*.jsonl"),
                ("Gemini CLI", Path.Combine(userProf, ".gemini", "tmp"), "*.jsonl")
            };

            foreach (var (label, root, pattern) in sources)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;

                    string newestPath = "";
                    DateTime newestUtc = DateTime.MinValue;
                    long newestLen = 0;

                    foreach (string f in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                    {
                        if (++scanned > TranscriptScanBudget) break;
                        try
                        {
                            var fi = new FileInfo(f);
                            if (fi.LastWriteTimeUtc > newestUtc)
                            {
                                newestUtc = fi.LastWriteTimeUtc;
                                newestPath = f;
                                newestLen = fi.Length;
                            }
                        }
                        catch { }
                    }
                    if (string.IsNullOrEmpty(newestPath)) continue;

                    if (!_transcriptTrackers.TryGetValue(label, out var tr))
                    {
                        tr = new TranscriptTracker();
                        _transcriptTrackers[label] = tr;
                    }

                    if (!tr.BaselineSet)
                    {
                        // Record initial state silently so startup or opening an existing chat never triggers an alert
                        tr.BaselineSet = true;
                        tr.FilePath = newestPath;
                        tr.LastLength = newestLen;
                        tr.LastNotifiedLength = newestLen;
                        string initTail = ReadLastNonEmptyJsonLine(newestPath);
                        ClassifyTranscriptTail(label, initTail, out _, out _, out _, out _, out string initKey);
                        tr.LastNotifiedKey = initKey;
                        continue;
                    }

                    // If user switched to another existing chat file, adopt it as baseline without notifying
                    if (!string.Equals(tr.FilePath, newestPath, StringComparison.OrdinalIgnoreCase))
                    {
                        tr.FilePath = newestPath;
                        tr.LastLength = newestLen;
                        tr.SawActiveTurn = false;
                        string swTail = ReadLastNonEmptyJsonLine(newestPath);
                        ClassifyTranscriptTail(label, swTail, out bool swWork, out _, out _, out _, out string swKey);
                        if (swWork) tr.SawActiveTurn = true;
                        else { tr.LastNotifiedLength = newestLen; tr.LastNotifiedKey = swKey; }
                        continue;
                    }

                    // If a final reply was previously seen and has now settled for 3.5s without new activity, fire ONCE!
                    if (newestLen <= tr.LastLength)
                    {
                        if (!string.IsNullOrEmpty(tr.PendingReplyKey) && tr.SawActiveTurn &&
                            (nowMs - tr.PendingReplySinceMs) >= 3500)
                        {
                            bool pStop = tr.PendingStopped;
                            bool pWait = tr.PendingAwaitingInput;
                            tr.SawActiveTurn = false;
                            tr.LastNotifiedLength = tr.PendingReplyLength;
                            tr.LastNotifiedKey = tr.PendingReplyKey;
                            tr.PendingReplyKey = "";
                            tr.PendingReplySinceMs = 0;

                            if (pStop)
                            {
                                string promptSub = ExtractLatestUserPromptPreview(newestPath, label);
                                if (string.IsNullOrEmpty(promptSub)) promptSub = "Stopped unexpectedly";
                                UpsertAgentSessionInternal(state, label, promptSub, "Stopped", 0, false, false,
                                    source: "file", processId: 0, filePath: newestPath, workspace: label, suppressNotify: true);
                                TriggerAgentAlert(state, label, $"{label} stopped", promptSub, AgentStoppedColor);
                            }
                            else if (pWait)
                            {
                                string promptSub = ExtractLatestUserPromptPreview(newestPath, label);
                                if (string.IsNullOrEmpty(promptSub)) promptSub = "Awaiting your input";
                                UpsertAgentSessionInternal(state, label, promptSub, "Needs input", 90, true, true,
                                    source: "file", processId: 0, filePath: newestPath, workspace: label, suppressNotify: true);
                                TriggerAgentAlert(state, label, $"{label} needs input", promptSub, AgentNeedsInputColor);
                            }
                            else
                            {
                                string promptSub = ExtractLatestUserPromptPreview(newestPath, label);
                                if (string.IsNullOrEmpty(promptSub)) promptSub = "Ready for your reply";
                                UpsertAgentSessionInternal(state, label, promptSub, "Done", 100, true, false,
                                    source: "file", processId: 0, filePath: newestPath, workspace: label, suppressNotify: true);
                                TriggerAgentAlert(state, label, $"{label} finished", promptSub, AgentFinishedColor);
                            }
                        }
                        continue;
                    }
                    tr.LastLength = newestLen;

                    string tailLine = ReadLastNonEmptyJsonLine(newestPath);
                    ClassifyTranscriptTail(label, tailLine, out bool isWorking, out bool isFinalReply, out bool isAwaitingInput, out bool isStopped, out string replyKey);

                    if (isWorking)
                    {
                        tr.SawActiveTurn = true;
                        // Cancel any pending done alert because the agent kept working/thinking!
                        tr.PendingReplyKey = "";
                        tr.PendingReplySinceMs = 0;
                        UpsertAgentSessionInternal(state, label, "Working on your request…", "Working", 65, false, false,
                            source: "file", processId: 0, filePath: newestPath, workspace: label);
                    }
                    else if ((isFinalReply || isAwaitingInput || isStopped) && tr.SawActiveTurn &&
                             newestLen != tr.LastNotifiedLength &&
                             (string.IsNullOrEmpty(replyKey) || !string.Equals(replyKey, tr.LastNotifiedKey, StringComparison.Ordinal)))
                    {
                        // Stage the completion and wait 3.5s to ensure the agent isn't mid-thought or starting another tool step.
                        tr.PendingReplyKey = string.IsNullOrEmpty(replyKey) ? (label + ":" + newestLen) : replyKey;
                        tr.PendingReplyLength = newestLen;
                        tr.PendingReplySinceMs = nowMs;
                        tr.PendingAwaitingInput = isAwaitingInput;
                        tr.PendingStopped = isStopped;
                    }
                }
                catch { }
            }
        }

        private static int _pollAgentsRunning = 0;

        public static void PollCodingAgents(GlobalAppState state)
        {
            // Always run directory & process scanning on a background thread so UI clicks/tab switches never freeze!
            if (Interlocked.Exchange(ref _pollAgentsRunning, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try
                {
                    PollCodingAgentsCore(state);
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _pollAgentsRunning, 0);
                }
            });
        }

        /// <summary>
        /// Waits until the background agent poll started by <see cref="PollCodingAgents"/> has
        /// finished, so callers that read state.Agents straight after a poll see its result.
        /// </summary>
        public static bool WaitForAgentPoll(int timeoutMs = 8000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref _pollAgentsRunning) != 0)
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                Thread.Sleep(10);
            }
            return true;
        }

        private static void PollCodingAgentsCore(GlobalAppState state)
        {
            try
            {
                long nowMs = ConfigManager.GetTickMs();
                string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                PollAgentTranscripts(state, userProf, nowMs);
                string[] statusPaths =
                {
                    Path.Combine(userProf, ".freebuff", "status.json"),
                    Path.Combine(userProf, ".claude", "status.json"),
                    Path.Combine(userProf, ".codex", "status.json"),
                    Path.Combine(userProf, ".gemini", "antigravity", "status.json"),
                    Path.Combine(AppContext.BaseDirectory, "freebuff_status.json")
                };

                var activeFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool freeBuffFileActive = false;
                foreach (string sp in statusPaths)
                {
                    if (!File.Exists(sp)) continue;
                    activeFilePaths.Add(sp);
                    if (ParseFreeBuffStatusFile(state, sp)) freeBuffFileActive = true;
                }

                // Prune deleted/stale status files before process scan so process fallback can take over cleanly
                lock (state.SyncRoot)
                {
                    for (int i = state.Agents.Count - 1; i >= 0; --i)
                    {
                        var a = state.Agents[i];
                        if (a.Source == "file")
                        {
                            if (!string.IsNullOrEmpty(a.FilePath) && !activeFilePaths.Contains(a.FilePath))
                                state.Agents.RemoveAt(i);
                            else if (a.Status.Equals("Done", StringComparison.OrdinalIgnoreCase) && (nowMs - a.UpdatedMs) > 600_000)
                                state.Agents.RemoveAt(i);
                        }
                    }
                }

                var agentProcs = new List<(string procName, string label)>
                {
                    ("freebuff", "Free Buff"),
                    ("free-buff", "Free Buff"),
                    ("buff", "Free Buff"),
                    ("claude", "Claude Code"),
                    ("codex", "Codex"),
                    ("antigravity", "Antigravity"),
                    ("hermes", "Hermes")
                };

                lock (state.SyncRoot)
                {
                    if (state.Settings.CustomCodingAgents != null)
                    {
                        foreach (string custom in state.Settings.CustomCodingAgents)
                        {
                            if (string.IsNullOrWhiteSpace(custom)) continue;
                            string proc = Path.GetFileNameWithoutExtension(custom.Trim());
                            if (!string.IsNullOrEmpty(proc)) agentProcs.Add((proc, proc));
                        }
                    }
                }

                var activeProcessIds = new HashSet<int>();
                var activeLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (procName, label) in agentProcs)
                {
                    Process[] procs = null;
                    try { procs = Process.GetProcessesByName(procName); } catch { }
                    if (procs == null || procs.Length == 0) continue;

                    int chosenPid = 0;
                    string chosenStep = "Session open (idle)";
                    bool processWorking = false;
                    long busyForLabelMs = 0;
                    uint fgPid = 0;
                    try
                    {
                        IntPtr fgHwnd = Win32Layered.GetForegroundWindow();
                        if (fgHwnd != IntPtr.Zero) Win32Layered.GetWindowThreadProcessId(fgHwnd, out fgPid);
                    }
                    catch { }
                    bool labelIsForeground = false;
                    foreach (var p in procs)
                    {
                        try
                        {
                            if (p.HasExited) continue;
                            activeProcessIds.Add(p.Id);
                            if (fgPid != 0 && p.Id == (int)fgPid) labelIsForeground = true;
                            if (chosenPid == 0) chosenPid = p.Id;
                            if (!string.IsNullOrWhiteSpace(p.MainWindowTitle))
                            {
                                chosenPid = p.Id;
                                chosenStep = p.MainWindowTitle.Trim();
                            }

                            bool thisWorking = false;
                            TimeSpan cpuNow = p.TotalProcessorTime;
                            if (_agentCpuCache.TryGetValue(p.Id, out var prev) && nowMs > prev.TickMs)
                            {
                                double wallMs = (nowMs - prev.TickMs) * Math.Max(1, Environment.ProcessorCount);
                                double cpuPct = (cpuNow - prev.Cpu).TotalMilliseconds / wallMs * 100.0;
                                // Raised from 1.5% to 4.5% so idle TUI/Electron/Node repaints never false-trigger
                                if (cpuPct > 4.5) thisWorking = true;
                            }
                            _agentCpuCache[p.Id] = (cpuNow, nowMs);

                            // How long this agent process has actually been working. An
                            // empty prompt that briefly pegs the CPU at startup is far
                            // shorter than a real turn, so it never arms the alert.
                            if (thisWorking)
                            {
                                processWorking = true;
                                if (!_agentBusySinceMs.TryGetValue(p.Id, out long busySince))
                                {
                                    busySince = nowMs;
                                    _agentBusySinceMs[p.Id] = busySince;
                                }
                                busyForLabelMs = Math.Max(busyForLabelMs, nowMs - busySince);
                            }
                            else if (_agentBusySinceMs.TryGetValue(p.Id, out long busySince))
                            {
                                busyForLabelMs = Math.Max(busyForLabelMs, nowMs - busySince);
                                _agentBusySinceMs.Remove(p.Id);
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }

                    if (chosenPid > 0)
                    {
                        activeLabels.Add(label);
                        // Never overwrite agents tracked via real JSONL transcripts (Antigravity, Claude Code, Codex, Gemini CLI)
                        // or active Free Buff status files with the noisy process-CPU heuristic.
                        bool trackedByTranscript = _transcriptTrackers.TryGetValue(label, out var trk) && trk.BaselineSet;
                        bool skipOverwrite = trackedByTranscript || (label.Equals("Free Buff", StringComparison.OrdinalIgnoreCase) && freeBuffFileActive);
                        if (!skipOverwrite)
                        {
                            lock (state.SyncRoot)
                            {
                                var exApi = state.Agents.Find(a => a.AgentType.Equals(label, StringComparison.OrdinalIgnoreCase));
                                if (exApi != null && exApi.Source == "api" && (nowMs - exApi.UpdatedMs) < 30_000)
                                {
                                    exApi.ProcessId = chosenPid;
                                    skipOverwrite = true;
                                }
                            }
                        }
                        if (skipOverwrite)
                        {
                            lock (state.SyncRoot)
                            {
                                var ex = state.Agents.Find(a => a.AgentType.Equals(label, StringComparison.OrdinalIgnoreCase));
                                if (ex != null && ex.ProcessId <= 0) ex.ProcessId = chosenPid;
                            }
                        }
                        else
                        {
                            if (!_processNotifyLatches.TryGetValue(label, out var latch))
                            {
                                latch = new ProcessNotifyLatch();
                                _processNotifyLatches[label] = latch;
                            }
                            uint curInputTick = GetLastUserInputTick();
                            // Re-arm ONLY after the user actually interacts with this agent's window
                            if (latch.Disarmed && labelIsForeground && curInputTick != 0 && curInputTick != latch.LastInputTickAtNotify)
                            {
                                latch.Disarmed = false;
                            }

                            bool wasWorking = false;
                            bool priorNeedsInput = false;
                            lock (state.SyncRoot)
                            {
                                var prevAg = state.Agents.Find(a => a.AgentType.Equals(label, StringComparison.OrdinalIgnoreCase));
                                wasWorking = prevAg != null && prevAg.Status.Equals("Working", StringComparison.OrdinalIgnoreCase);
                                priorNeedsInput = prevAg != null && prevAg.NeedsInput;
                            }
                            // Never fire false "finished" toasts purely from a process-CPU dip (e.g. FreeBuff
                            // sitting at 0% CPU while waiting on an LLM to finish thinking!). Only real transcript
                            // or explicit status.json updates trigger completion popups.
                            UpsertAgentSessionInternal(state, label, chosenStep,
                                processWorking ? "Working" : "Idle",
                                -1, false, false,
                                source: "process", processId: chosenPid, filePath: "", workspace: "Local PC",
                                suppressNotify: true);
                        }
                    }
                }

                var stalePids = new List<int>();
                foreach (int pid in _agentCpuCache.Keys)
                {
                    if (!activeProcessIds.Contains(pid)) stalePids.Add(pid);
                }
                foreach (int pid in stalePids) { _agentCpuCache.Remove(pid); _agentBusySinceMs.Remove(pid); }

                // Prune exited processes & stale API sessions (alert red if an actively working agent shut off unexpectedly)
                List<string> stoppedAgents = null;
                lock (state.SyncRoot)
                {
                    for (int i = state.Agents.Count - 1; i >= 0; --i)
                    {
                        var a = state.Agents[i];
                        if (a.Source == "process")
                        {
                            bool stillAlive = a.ProcessId > 0
                                ? activeProcessIds.Contains(a.ProcessId)
                                : activeLabels.Contains(a.AgentType);
                            if (!stillAlive)
                            {
                                if (a.Status.Equals("Working", StringComparison.OrdinalIgnoreCase))
                                {
                                    stoppedAgents ??= new List<string>();
                                    stoppedAgents.Add(a.AgentType);
                                }
                                state.Agents.RemoveAt(i);
                            }
                        }
                        else if (a.Source == "api")
                        {
                            if (a.Status.Equals("Done", StringComparison.OrdinalIgnoreCase) && (nowMs - a.UpdatedMs) > 120_000)
                            {
                                state.Agents.RemoveAt(i);
                            }
                        }
                    }
                }
                if (stoppedAgents != null)
                {
                    foreach (string agentName in stoppedAgents)
                    {
                        TriggerAgentAlert(state, agentName, $"{agentName} stopped", "Process closed unexpectedly", AgentStoppedColor);
                    }
                }
            }
            catch { }
        }

        private static bool ParseFreeBuffStatusFile(GlobalAppState state, string sp)
        {
            try
            {
                string content = File.ReadAllText(sp);
                if (string.IsNullOrWhiteSpace(content)) return false;

                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;

                string status = GetJsonString(root, "status") ?? "Working";
                string step = GetJsonString(root, "step")
                           ?? GetJsonString(root, "current_step")
                           ?? GetJsonString(root, "action")
                           ?? "Active Free Buff coding session";
                string workspace = GetJsonString(root, "workspace") ?? "Workspace";
                int progress = GetJsonInt(root, "progress", -1);
                int pid = GetJsonInt(root, "pid", 0);
                bool almost = GetJsonBool(root, "almost_done") ||
                              status.Contains("almost", StringComparison.OrdinalIgnoreCase);
                bool input = GetJsonBool(root, "needs_input") ||
                             status.Contains("input", StringComparison.OrdinalIgnoreCase) ||
                             status.Contains("approval", StringComparison.OrdinalIgnoreCase);

                if (pid > 0)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        if (p.HasExited) return false;
                    }
                    catch { return false; }
                }

                string displayStatus = input ? "Needs input" : (almost ? "Almost done" : status);
                UpsertAgentSessionInternal(state, "Free Buff", step, displayStatus,
                    almost && progress < 0 ? 90 : progress, almost, input,
                    source: "file", processId: pid, filePath: sp, workspace: workspace);
                return true;
            }
            catch { return false; }
        }

        private static string GetJsonString(JsonElement obj, string name)
            => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        private static int GetJsonInt(JsonElement obj, string name, int fallback)
            => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : fallback;

        private static bool GetJsonBool(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var el)) return false;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v != 0;
            if (el.ValueKind == JsonValueKind.String)
                return el.GetString()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true || el.GetString() == "1";
            return false;
        }

        public static void UpsertAgentSession(
            GlobalAppState state, string agentType, string step, string status,
            int progress, bool almostDone, bool needsInput)
        {
            UpsertAgentSessionInternal(state, agentType, step, status, progress, almostDone, needsInput,
                source: "api", processId: 0, filePath: "", workspace: "Workspace");
        }

        private static void UpsertAgentSessionInternal(
            GlobalAppState state, string agentType, string step, string status,
            int progress, bool almostDone, bool needsInput,
            string source, int processId, string filePath, string workspace,
            bool suppressNotify = false)
        {
            bool shouldNotify = false;
            Color notifyColor = AgentFinishedColor;
            string notifyTitle = $"{agentType} finished";
            string notifySub = string.IsNullOrWhiteSpace(step) ? "Ready for your reply" : step;

            lock (state.SyncRoot)
            {
                AgentSessionItem existing = state.Agents.Find(a => a.AgentType.Equals(agentType, StringComparison.OrdinalIgnoreCase));
                bool wasWorking = existing != null && string.Equals(existing.Status, "Working", StringComparison.OrdinalIgnoreCase);
                bool newlyNeedsInput = needsInput && (existing == null || !existing.NeedsInput);
                string statusLower = (status ?? "").ToLowerInvariant();
                bool isStoppedStatus = statusLower.Contains("stop") || statusLower.Contains("error") || statusLower.Contains("fail") || statusLower.Contains("crash") || statusLower.Contains("abort");
                bool isDoneStatus = statusLower.Contains("done") || statusLower.Contains("finish") || statusLower.Contains("complete");

                if (existing != null)
                {
                    existing.Status = status;
                    if (!string.IsNullOrEmpty(step)) existing.CurrentStep = step;
                    if (!string.IsNullOrEmpty(workspace)) existing.Workspace = workspace;
                    existing.ProgressPercent = progress;
                    existing.IsAlmostDone = almostDone;
                    existing.NeedsInput = needsInput;
                    if (processId > 0) existing.ProcessId = processId;
                    if (!string.IsNullOrEmpty(filePath)) existing.FilePath = filePath;
                    // Promote "file" or "api" over "process", never downgrade "file"/"api" to "process"
                    if (source == "api" || source == "file" || existing.Source == "process") existing.Source = source;
                    existing.UpdatedMs = ConfigManager.GetTickMs();
                }
                else
                {
                    state.Agents.Add(new AgentSessionItem
                    {
                        AgentType = agentType,
                        Workspace = string.IsNullOrEmpty(workspace) ? "Workspace" : workspace,
                        CurrentStep = step,
                        Status = status,
                        ProgressPercent = progress,
                        IsAlmostDone = almostDone,
                        NeedsInput = needsInput,
                        ProcessId = processId,
                        Source = source,
                        FilePath = filePath ?? "",
                        UpdatedMs = ConfigManager.GetTickMs()
                    });
                }

                // Only notify ONCE when an agent transitions from Working -> Stopped / Needs input / Done
                if (!suppressNotify && wasWorking && (isStoppedStatus || newlyNeedsInput || isDoneStatus))
                {
                    long nowNotify = ConfigManager.GetTickMs();
                    if (!_lastAgentDoneNotifyMs.TryGetValue(agentType, out long prevMs) || nowNotify - prevMs > 45000)
                    {
                        _lastAgentDoneNotifyMs[agentType] = nowNotify;
                        shouldNotify = true;
                        if (isStoppedStatus)
                        {
                            notifyColor = AgentStoppedColor;
                            notifyTitle = $"{agentType} stopped";
                            notifySub = string.IsNullOrWhiteSpace(step) ? "Stopped unexpectedly" : step;
                        }
                        else if (needsInput && !isDoneStatus)
                        {
                            notifyColor = AgentNeedsInputColor;
                            notifyTitle = $"{agentType} needs input";
                            notifySub = string.IsNullOrWhiteSpace(step) ? "Awaiting your input" : step;
                        }
                        else
                        {
                            notifyColor = AgentFinishedColor;
                            notifyTitle = $"{agentType} finished";
                            notifySub = string.IsNullOrWhiteSpace(step) ? "Ready for your reply" : step;
                        }
                    }
                }
            }

            if (shouldNotify)
            {
                TriggerAgentAlert(state, agentType, notifyTitle, notifySub, notifyColor, processId: processId);
            }
        }

        private static readonly Dictionary<string, long> _lastAgentDoneNotifyMs = new(StringComparer.OrdinalIgnoreCase);

        // ====================================================================
        // 10 Hz Hardware Telemetry (PDH GPU, DWM FPS), Sensors & Muted-Mic Notice
        // ====================================================================
        private static void InitializePdhGpuCounter()
        {
            lock (TelemetryLock)
            {
                if (_pdhInitialized) return;
                _pdhInitialized = true;
                try
                {
                    if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr q) == 0 && q != IntPtr.Zero)
                    {
                        if (PdhAddEnglishCounterW(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out IntPtr c) == 0 && c != IntPtr.Zero)
                        {
                            PdhCollectQueryData(q);
                            _pdhQuery = q;
                            _pdhGpuCounter = c;
                        }
                        else
                        {
                            PdhCloseQuery(q);
                        }
                    }
                }
                catch { }
            }
        }

        private static bool TryReadRealGpuUtilization(out float gpuPct)
        {
            gpuPct = 0.0f;
            lock (TelemetryLock)
            {
                if (_pdhQuery == IntPtr.Zero || _pdhGpuCounter == IntPtr.Zero) return false;
                try
                {
                    if (PdhCollectQueryData(_pdhQuery) != 0) return false;
                    uint bufSize = 0;
                    uint itemCount = 0;
                    uint status = PdhGetFormattedCounterArrayW(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSize, ref itemCount, IntPtr.Zero);
                    const uint PDH_MORE_DATA = 0x800007D2;
                    if (status != PDH_MORE_DATA && status != 0) return false;
                    if (bufSize == 0 || itemCount == 0) return false;

                    IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
                    try
                    {
                        status = PdhGetFormattedCounterArrayW(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSize, ref itemCount, buf);
                        if (status != 0 || itemCount == 0) return false;

                        var engineSums = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>();
                        int validSamples = 0;

                        for (uint i = 0; i < itemCount; ++i)
                        {
                            IntPtr itemPtr = IntPtr.Add(buf, (int)(i * itemSize));
                            var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>(itemPtr);
                            if (item.FmtValue.CStatus != 0 && item.FmtValue.CStatus != 1) continue;
                            string name = item.szName != IntPtr.Zero ? (Marshal.PtrToStringUni(item.szName) ?? "") : "";
                            string bucket = ExtractGpuEngineBucket(name);
                            double val = Math.Max(0.0, item.FmtValue.doubleValue);
                            if (engineSums.TryGetValue(bucket, out double acc)) engineSums[bucket] = acc + val;
                            else engineSums[bucket] = val;
                            validSamples++;
                        }

                        if (validSamples == 0) return false;
                        double maxEngine = 0.0;
                        foreach (double sum in engineSums.Values)
                        {
                            if (sum > maxEngine) maxEngine = sum;
                        }
                        gpuPct = Math.Clamp((float)maxEngine, 0.0f, 100.0f);
                        return true;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
                catch { return false; }
            }
        }

        private static string ExtractGpuEngineBucket(string instanceName)
        {
            if (string.IsNullOrEmpty(instanceName)) return "default";
            int luidIdx = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            int engIdx = instanceName.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
            string luidPart = luidIdx >= 0 ? instanceName.Substring(luidIdx, Math.Min(28, instanceName.Length - luidIdx)) : "luid0";
            string engPart = engIdx >= 0 ? instanceName.Substring(engIdx) : "eng";
            return luidPart + "|" + engPart;
        }

        private static void MeasureDwmFps(long nowMs, ref float fps, ref bool fpsAvailable)
        {
            try
            {
                var timing = new DWM_TIMING_INFO { cbSize = Marshal.SizeOf<DWM_TIMING_INFO>() };
                if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref timing) != 0)
                {
                    fpsAvailable = false;
                    fps = 0.0f;
                    return;
                }

                if (_prevDwmTickMs == 0)
                {
                    _prevDwmFramesDisplayed = timing.cFramesDisplayed;
                    _prevDwmFramesPresented = timing.cFramesComplete;
                    _prevDwmTickMs = nowMs;
                    fpsAvailable = false;
                    fps = 0.0f;
                    return;
                }

                double dtSec = (nowMs - _prevDwmTickMs) / 1000.0;
                if (dtSec < 0.25) return;

                ulong dDisp = timing.cFramesDisplayed >= _prevDwmFramesDisplayed ? timing.cFramesDisplayed - _prevDwmFramesDisplayed : 0;
                ulong dPres = timing.cFramesComplete >= _prevDwmFramesPresented ? timing.cFramesComplete - _prevDwmFramesPresented : 0;
                ulong delta = dDisp > 0 ? dDisp : dPres;

                _prevDwmFramesDisplayed = timing.cFramesDisplayed;
                _prevDwmFramesPresented = timing.cFramesComplete;
                _prevDwmTickMs = nowMs;

                if (delta > 0)
                {
                    float measured = (float)(delta / dtSec);
                    if (measured >= 0.5f && measured <= 1000.0f)
                    {
                        fps = MathF.Round(measured * 10.0f) / 10.0f;
                        fpsAvailable = true;
                        _lastDwmProgressMs = nowMs;
                        return;
                    }
                }

                if (_lastDwmProgressMs == 0 || (nowMs - _lastDwmProgressMs) > 1500)
                {
                    fpsAvailable = false;
                    fps = 0.0f;
                }
            }
            catch
            {
                fpsAvailable = false;
                fps = 0.0f;
            }
        }

        // A game in the user's gaming allow list always counts as a game. The defaults
        // already cover the common titles, including Minecraft's javaw.exe.
        private static readonly HashSet<string> BuiltInGameExes = new(StringComparer.OrdinalIgnoreCase)
        {
            "minecraft.windows.exe", "robloxplayerbeta.exe", "cs2.exe", "csgo.exe",
            "valorant-win64-shipping.exe", "fortniteclient-win64-shipping.exe", "r5apex.exe",
            "gta5.exe", "gtav.exe", "overwatch.exe", "league of legends.exe", "dota2.exe",
            "rocketleague.exe", "eldenring.exe", "cyberpunk2077.exe", "terraria.exe",
            "geometrydash.exe", "osu!.exe", "genshinimpact.exe", "starrail.exe",
            "destiny2.exe", "cod.exe", "modernwarfare.exe", "helldivers2.exe",
            "baldursgate3.exe", "bg3.exe", "bg3_dx11.exe", "marvel-win64-shipping.exe",
            "deadbydaylight-win64-shipping.exe", "rustclient.exe", "tarkov.exe",
            "escapefromtarkov.exe", "warframe.x64.exe", "pubg.exe", "tslgame.exe"
        };

        // Strict game decision. True only for a known game exe (built-in list, the
        // user's allow list, Minecraft under javaw) or for a real fullscreen
        // exclusive 3D surface that covers the whole monitor. When the app is not
        // a known game and Windows does not report exclusive D3D fullscreen, the
        // answer is "no game". A browser, Explorer, a chat app or Office therefore
        // never counts, and neither does an app the user marked "not a game".
        public static bool DecideFullscreenGame(
            GlobalAppState state, string exeName, IntPtr hwnd,
            bool exclusiveD3dFullscreen, bool coversFullMonitor, bool zoomed)
        {
            if (IsGameBlocked(state, exeName)) return false;
            if (IsKnownNonGameDesktopApp(exeName)) return false;
            // A known game exe is a game in any window state.
            if (IsKnownGameWindow(state, exeName, hwnd)) return true;
            // An unknown app counts only as real fullscreen exclusive 3D.
            return exclusiveD3dFullscreen && coversFullMonitor && !zoomed;
        }

        // True when the user marked this app as "not a game".
        public static bool IsGameBlocked(GlobalAppState state, string appName)
        {
            if (state == null || string.IsNullOrWhiteSpace(appName)) return false;
            string exe = Path.GetFileName(appName.Trim());
            lock (state.SyncRoot)
            {
                var rules = state.Settings.GameRulesBlockList;
                if (rules == null) return false;
                foreach (string rule in rules)
                {
                    if (string.IsNullOrWhiteSpace(rule)) continue;
                    if (string.Equals(Path.GetFileName(rule.Trim()), exe, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        // The app that has focus now, as "<name>.exe". The settings action uses it
        // to mark the app in front as "not a game".
        public static string GetForegroundExeName()
        {
            IntPtr hwnd = Win32Layered.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "";
            Win32Layered.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                return proc.ProcessName + ".exe";
            }
            catch { return ""; }
        }

        public static bool IsKnownGameWindow(GlobalAppState state, string exeName, IntPtr hwnd)
        {
            if (IsGameBlocked(state, exeName)) return false;
            // A Java app is only a game when its title names a game launcher, because
            // the default allow list names javaw.exe for Minecraft.
            if (IsGameAllowlisted(state, exeName) &&
                !Path.GetFileName(exeName.Trim()).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(exeName.Trim()).Equals("java.exe", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrWhiteSpace(exeName)) return false;
            string exe = Path.GetFileName(exeName.Trim());
            if (BuiltInGameExes.Contains(exe)) return true;

            // Minecraft Java / Lunar / Badlion / Feather / Prism run under javaw.exe or java.exe
            if (exe.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase) ||
                exe.Equals("java.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (hwnd != IntPtr.Zero)
                {
                    var sb = new StringBuilder(160);
                    if (GetWindowTextW(hwnd, sb, sb.Capacity) > 0)
                    {
                        string title = sb.ToString();
                        if (title.Contains("Minecraft", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Lunar Client", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Badlion", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("Feather", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            return false;
        }

        public static bool IsGameAllowlisted(GlobalAppState state, string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return false;
            string exe = Path.GetFileName(appName.Trim());
            lock (state.SyncRoot)
            {
                var rules = state.Settings.GameRulesAllowList;
                if (rules == null) return false;
                foreach (string rule in rules)
                {
                    if (string.IsNullOrWhiteSpace(rule)) continue;
                    if (string.Equals(Path.GetFileName(rule.Trim()), exe, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private static void ResetPresentFps()
        {
            lock (PresentFpsLock)
            {
                if (_presentFpsPid == 0 && _presentFpsProcess == IntPtr.Zero) return;
                if (_presentFpsProcess != IntPtr.Zero)
                {
                    try { CloseHandle(_presentFpsProcess); } catch { }
                    _presentFpsProcess = IntPtr.Zero;
                }
                _presentFpsPid = 0;
                _presentFpsTickMs = 0;
                _presentFpsLastProgressMs = 0;
                _presentFpsFrames = 0;
                _presentFpsValue = 0.0f;
                _presentFpsAvailable = false;
                PresentQueryInvalid.Clear();
            }
        }

        // Real FPS: the kernel's per-process VidPn-source present count. This advances
        // for D3D, OpenGL and Vulkan presents even when DWM composition is bypassed by
        // exclusive fullscreen / independent flip (where DWM's own counters stay at 0).
        private static bool MeasurePresentFps(int pid, long nowMs, ref float fps, ref bool available)
        {
            if (pid <= 0) return false;
            lock (PresentFpsLock)
            {
                if (_presentFpsPid != (uint)pid || _presentFpsProcess == IntPtr.Zero)
                {
                    if (_presentFpsProcess != IntPtr.Zero)
                    {
                        try { CloseHandle(_presentFpsProcess); } catch { }
                        _presentFpsProcess = IntPtr.Zero;
                    }
                    _presentFpsProcess = OpenProcess(0x0400 /* PROCESS_QUERY_INFORMATION */, false, pid);
                    if (_presentFpsProcess == IntPtr.Zero) return false;
                    _presentFpsPid = (uint)pid;
                    _presentFpsTickMs = 0;
                    _presentFpsLastProgressMs = 0;
                    _presentFpsFrames = 0;
                    _presentFpsValue = 0.0f;
                    _presentFpsAvailable = false;
                    PresentQueryInvalid.Clear();
                }

                var luids = GetAdapterLuids(nowMs);
                if (luids.Count == 0) return false;

                ulong total = 0;
                int validSources = 0;
                foreach (LUID luid in luids)
                {
                    for (int source = 0; source < 4; source++)
                    {
                        string key = luid.HighPart.ToString("X8") + ":" + luid.LowPart.ToString("X8") + ":" + source;
                        if (PresentQueryInvalid.Contains(key)) continue;
                        if (QueryPresentFrames(luid, source, _presentFpsProcess, out uint frames) != 0)
                        {
                            PresentQueryInvalid.Add(key);
                            continue;
                        }
                        validSources++;
                        total += frames;
                    }
                }
                if (validSources == 0) return false;

                if (_presentFpsTickMs == 0)
                {
                    _presentFpsTickMs = nowMs;
                    _presentFpsFrames = total;
                    fps = _presentFpsValue;
                    available = _presentFpsAvailable;
                    return true;
                }

                double dtSec = (nowMs - _presentFpsTickMs) / 1000.0;
                if (dtSec >= 0.25)
                {
                    ulong delta = total >= _presentFpsFrames ? total - _presentFpsFrames : 0;
                    _presentFpsFrames = total;
                    _presentFpsTickMs = nowMs;

                    if (delta > 0)
                    {
                        float measured = (float)(delta / dtSec);
                        if (measured >= 0.5f && measured <= 2000.0f)
                        {
                            _presentFpsValue = _presentFpsValue <= 0.0f
                                ? measured
                                : _presentFpsValue * 0.6f + measured * 0.4f;
                            _presentFpsAvailable = true;
                            _presentFpsLastProgressMs = nowMs;
                        }
                    }
                    else if (_presentFpsLastProgressMs > 0 && nowMs - _presentFpsLastProgressMs > 2000)
                    {
                        // A paused/loading game stops presenting: show "--", never a stale number.
                        _presentFpsAvailable = false;
                    }
                }

                fps = _presentFpsValue;
                available = _presentFpsAvailable;
                return true;
            }
        }

        private static int QueryPresentFrames(LUID luid, int sourceId, IntPtr hProcess, out uint frames)
        {
            byte[] buf = PresentStatsBuffer;
            // D3DKMT_QUERYSTATISTICS is a versioned, partly reserved struct. Writing the
            // source id at every possible 4-byte offset keeps the query valid wherever
            // this Windows build keeps QueryProcessVidPnSource.VidPnSourceId, without
            // depending on a private copy of the struct definition.
            uint source = (uint)sourceId;
            for (int off = 20; off + 4 <= buf.Length; off += 4)
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off), source);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), 8); // D3DKMT_QUERYSTATISTICS_PROCESS_VIDPNSOURCE
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), luid.LowPart);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8), luid.HighPart);
            // hProcess sits at 16 in the natural layout and at 12 in the packed one;
            // writing both keeps this working across the two ABIs.
            ulong handle = (ulong)hProcess.ToInt64();
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(12), handle);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(16), handle);
            int status = D3DKMTQueryStatistics(buf);
            // ProcessVidPnSourceInformation.Frame is the first field of the result union.
            frames = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24));
            return status;
        }

        private static List<LUID> GetAdapterLuids(long nowMs)
        {
            if (AdapterLuids.Count > 0 && nowMs - _adapterLuidsTickMs < 60000) return AdapterLuids;

            var found = new List<LUID>();
            IntPtr factory = IntPtr.Zero;
            try
            {
                Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
                if (CreateDXGIFactory1(ref iid, out factory) == 0 && factory != IntPtr.Zero)
                {
                    var enumAdapters = GetComInterfaceDelegate<EnumAdapters1Delegate>(factory, 12);
                    for (uint i = 0; i < 16; i++)
                    {
                        if (enumAdapters(factory, i, out IntPtr adapter) != 0 || adapter == IntPtr.Zero) break;
                        try
                        {
                            IntPtr desc = Marshal.AllocHGlobal(512);
                            try
                            {
                                if (GetComInterfaceDelegate<GetDesc1Delegate>(adapter, 10)(adapter, desc) == 0)
                                {
                                    var info = Marshal.PtrToStructure<DXGI_ADAPTER_DESC1>(desc);
                                    // Skip the Basic Render / software adapter; it never drives a game.
                                    if ((info.Flags & 2u) == 0) found.Add(info.AdapterLuid);
                                }
                            }
                            finally { Marshal.FreeHGlobal(desc); }
                        }
                        finally { ReleaseComPointer(adapter); }
                    }
                }
            }
            catch { }
            finally { if (factory != IntPtr.Zero) ReleaseComPointer(factory); }

            if (found.Count > 0)
            {
                AdapterLuids.Clear();
                AdapterLuids.AddRange(found);
                _adapterLuidsTickMs = nowMs;
                // A display change can make a previously rejected source valid again.
                PresentQueryInvalid.Clear();
            }
            return AdapterLuids;
        }

        private static T GetComInterfaceDelegate<T>(IntPtr obj, int vtableIndex) where T : Delegate
        {
            IntPtr vtable = Marshal.ReadIntPtr(obj);
            IntPtr fn = Marshal.ReadIntPtr(vtable, vtableIndex * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<T>(fn);
        }

        private static void ReleaseComPointer(IntPtr obj)
        {
            try { GetComInterfaceDelegate<ReleaseDelegate>(obj, 2)(obj); } catch { }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

        // WDA_EXCLUDEFROMCAPTURE (Windows 10 2004 and later): the window is left
        // out of every screen copy, so the glass can read the real desktop without
        // seeing the island itself.
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        public static bool ExcludeFromCapture(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) return false;
                SkiaLiquidGlass.CaptureExclusionOk = true;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Hides every window of this app from screen capture, then switches the
        /// backdrop to a single copy of the screen. If the OS refuses, the backdrop
        /// keeps the per-window pictures, which already skip our own windows.
        /// </summary>
        public static void ExcludeOwnWindowsFromCapture()
        {
            try
            {
                foreach (System.Windows.Forms.Form form in System.Windows.Forms.Application.OpenForms)
                {
                    try
                    {
                        if (form != null && form.IsHandleCreated) ExcludeFromCapture(form.Handle);
                    }
                    catch { }
                }
            }
            catch { }
            // Never enable desktop BitBlt ScreenCopy for the notch: Windows does not reliably exclude
            // layered windows from BitBlt, which caused the notch to capture and re-blur itself
            // (runaway lighting feedback loop + ghosting outgoing tabs like Music -> Browser).
            SkiaLiquidGlass.ScreenCopyEnabled = false;
        }

        // Which parts of the sensor tick are on screen right now. A part that is
        // not on screen is not measured: the audio meter, the network counters and
        // the privacy dots are the expensive parts, and none of them is visible on
        // a still island.
        public static bool WantMicMeter;
        public static bool WantNetwork;
        public static bool WantCapabilityProbe;
        public static long PowerReadCount, CapabilityProbeCount, NetReadCount, MicMeterCount;
        private static long _lastPowerReadMs;
        private static bool _powerCacheValid;
        private static System.Windows.Forms.PowerStatus _powerCache;

        public static void Tick10HzTelemetryAndSensors(GlobalAppState state)
        {
            IslandMainForm.TagJobThread("telemetry");
            long nowMs = ConfigManager.GetTickMs();

            // Keep audio baseline & quick toggles in sync even if callbacks miss
            // anything. These are COM/device reads, so they run at 1 Hz while the
            // cheap local sensors still run at the caller's tick rate.
            if (nowMs - _lastAudioSyncMs >= 1000)
            {
                _lastAudioSyncMs = nowMs;
                if (!CoreAudioInterop.HasActiveVolumeCallback) SyncSystemAudioState(state, allowPopup: true);
                SyncSystemTogglesIfChanged(state);
            }

            // Refresh brightness in the background if target MonitorIndex changed or periodically every 5s
            // (dropped if a slider write is in flight so UI never stalls and slider never snaps back).
            int curMonIdx;
            lock (state.SyncRoot) curMonIdx = state.Settings.MonitorIndex;
            if ((curMonIdx != _lastBrightnessMonitorIndex || (nowMs - _lastBrightnessRefreshMs) >= 5000) &&
                !IsRecentSelfBrightnessWrite())
            {
                _lastBrightnessMonitorIndex = curMonIdx;
                _lastBrightnessRefreshMs = nowMs;
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (IsRecentSelfBrightnessWrite()) return;
                        if (ReadMonitorBrightnessLevel(state, out float br) && !IsRecentSelfBrightnessWrite())
                        {
                            lock (state.SyncRoot)
                            {
                                state.MonitorBrightness = br;
                                state.BrightnessSupported = true;
                            }
                        }
                    }
                    catch { }
                });
            }

            // 1. Check Caps / Num / Scroll Lock changes (suppressed over fullscreen games)
            CheckLockKey(state, 0x14, ref _prevCapsState, "Caps Lock");
            CheckLockKey(state, 0x90, ref _prevNumState, "Num Lock");
            CheckLockKey(state, 0x91, ref _prevScrollState, "Scroll Lock");

            // 1b. Hardware volume keys at 0%/100% don't always trigger CoreAudio OnNotify;
            // still raise the island volume popup and keep the native Windows OSD suppressed.
            if (((GetAsyncKeyState(0xAE) & 1) != 0) || ((GetAsyncKeyState(0xAF) & 1) != 0) || ((GetAsyncKeyState(0xAD) & 1) != 0))
            {
                lock (state.SyncRoot)
                {
                    if (state.Settings.VolumeInIsland && !state.IslandOpen && !state.IslandHidden)
                    {
                        ShowVolumeToastLocked(state, state.MasterVolume, state.MasterOutputMuted);
                    }
                }
                NotifyUiWake();
            }
            NativeOsd.SyncSuppression(state);

            // 2. Real CPU Utilization
            float cpuPct = state.Telemetry.CpuPercent;
            if (GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
            {
                ulong idle = ToUInt64(idleFt);
                ulong kernel = ToUInt64(kernelFt);
                ulong user = ToUInt64(userFt);
                ulong total = (kernel - _prevKernelTime) + (user - _prevUserTime);
                ulong idleDiff = idle - _prevIdleTime;
                if (total > 0)
                {
                    float busy = (float)(total - idleDiff) * 100.0f / total;
                    cpuPct = cpuPct * 0.6f + Math.Clamp(busy, 0.0f, 100.0f) * 0.4f;
                }
                _prevIdleTime = idle;
                _prevKernelTime = kernel;
                _prevUserTime = user;
            }

            // 2b. Real GPU Engine Utilization (PDH) — throttled to 2 Hz, NEVER fabricated from CPU%
            float gpuPct = state.Telemetry.GpuPercent;
            bool gpuAvail = state.Telemetry.GpuPercentAvailable;
            if (nowMs - _lastGpuPollMs >= 1000)
            {
                _lastGpuPollMs = nowMs;
                if (TryReadRealGpuUtilization(out float realGpu))
                {
                    gpuPct = realGpu;
                    gpuAvail = true;
                }
                else
                {
                    gpuPct = 0.0f;
                    gpuAvail = false;
                }
            }

            // 2c. FPS is measured after fullscreen detection, from the foreground
            // game's real display presents (see 5c below).
            float fpsVal = state.Telemetry.Fps;
            bool fpsAvail = state.Telemetry.FpsAvailable;

            // 3. Real RAM, Disk & Battery
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            GlobalMemoryStatusEx(ref mem);

            // DriveInfo is a real disk query; sampling it 10x/sec showed up in the
            // idle CPU measurement, so it refreshes every 2 s instead.
            float diskPct = _lastDiskPct;
            if (nowMs - _lastDiskSampleMs >= 2000)
            {
                _lastDiskSampleMs = nowMs;
                try
                {
                    var drive = new DriveInfo("C");
                    if (drive.IsReady && drive.TotalSize > 0)
                    {
                        diskPct = (float)(drive.TotalSize - drive.AvailableFreeSpace) * 100.0f / drive.TotalSize;
                        _lastDiskPct = diskPct;
                    }
                }
                catch { }
            }

            // Power status is a device read that changes about once a minute. Asking
            // for it twice a second costs a device call for nothing.
            if (!_powerCacheValid || nowMs - _lastPowerReadMs >= 60000)
            {
                try { _powerCache = SystemInformation.PowerStatus; _powerCacheValid = true; } catch { }
                _lastPowerReadMs = nowMs;
                ++PowerReadCount;
            }
            var pwr = _powerCache;

            // 4. Real Network Throughput (IPv4 + IPv6 across active physical/Wi-Fi adapters, paused only while gaming)
            float downKbps = state.Telemetry.NetDownKbps;
            float upKbps = state.Telemetry.NetUpKbps;
            if (!state.IsFullscreenGameActive && nowMs - _prevNetTickMs >= 1000)
            {
                try
                {
                    ++NetReadCount;
                    long inTotal = 0, outTotal = 0;
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus == OperationalStatus.Up &&
                            ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                        {
                            var stats = ni.GetIPStatistics();
                            inTotal += stats.BytesReceived;
                            outTotal += stats.BytesSent;
                        }
                    }
                    if (_prevNetTickMs > 0 && inTotal >= _prevNetInBytes && outTotal >= _prevNetOutBytes)
                    {
                        float dtSec = Math.Max(0.1f, (nowMs - _prevNetTickMs) / 1000.0f);
                        downKbps = ((inTotal - _prevNetInBytes) * 8.0f / 1000.0f) / dtSec;
                        upKbps = ((outTotal - _prevNetOutBytes) * 8.0f / 1000.0f) / dtSec;
                    }
                    _prevNetInBytes = inTotal;
                    _prevNetOutBytes = outTotal;
                    _prevNetTickMs = nowMs;
                }
                catch { }
            }

            // 5. Fullscreen Game & Aiming Cursor Lock Detection (/support Section 7)
            var ci = new Win32Layered.CURSORINFO { cbSize = Marshal.SizeOf<Win32Layered.CURSORINFO>() };
            bool cursorShowing = true;
            if (Win32Layered.GetCursorInfo(ref ci))
            {
                cursorShowing = (ci.flags & Win32Layered.CURSOR_SHOWING) != 0;
            }

            bool isFullscreen = false;
            bool isForegroundMaximized = false;
            bool foregroundIsDesktop = false;
            bool desktopForeground = true;
            string fgExe = "";
            uint fgPid = 0;
            IntPtr fgWnd = Win32Layered.GetForegroundWindow();
            if (fgWnd != _lastGlassFgHwnd)
            {
                // A different app is in front: the glass must follow it at once.
                _lastGlassFgHwnd = fgWnd;
                lock (state.SyncRoot) state.GlassDirty = true;
            }

            Screen[] allScreens = Screen.AllScreens;
            int monIdx = (state.Settings.FollowActiveMonitor && state.ActiveFollowMonitorIndex >= 0)
                ? state.ActiveFollowMonitorIndex
                : state.Settings.MonitorIndex;
            Screen notchScreen = (allScreens != null && allScreens.Length > 0)
                ? allScreens[Math.Clamp(monIdx, 0, allScreens.Length - 1)]
                : Screen.PrimaryScreen;
            Rectangle notchBounds = notchScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

            if (fgWnd != IntPtr.Zero &&
                Win32Layered.IsWindowVisible(fgWnd) &&
                !IsIconic(fgWnd) &&
                Win32Layered.GetWindowRect(fgWnd, out var wrc))
            {
                // Ignore DWM-cloaked (invisible Win11/UWP background) windows
                const int DWMWA_CLOAKED = 14;
                bool isCloaked = DwmGetWindowAttribute(fgWnd, DWMWA_CLOAKED, out int cloakedVal, sizeof(int)) == 0 && cloakedVal != 0;

                Win32Layered.GetWindowThreadProcessId(fgWnd, out fgPid);
                bool isOwnProcess = fgPid == (uint)Environment.ProcessId;
                try
                {
                    using var proc = Process.GetProcessById((int)fgPid);
                    fgExe = proc.ProcessName + ".exe";
                }
                catch { }

                var clsSb = new StringBuilder(64);
                Win32Layered.GetClassNameW(fgWnd, clsSb, clsSb.Capacity);
                string fgClass = clsSb.ToString();
                foregroundIsDesktop = fgClass == "Progman" || fgClass == "WorkerW";

                bool isDesktopContextMenu =
                    fgClass == "#32768" ||
                    fgClass == "Xaml_WindowedPopupClass" ||
                    fgClass == "SysShadow" ||
                    fgClass == "DropDown";

                bool isDesktopOrShellClass =
                    fgClass == "Progman" ||
                    fgClass == "WorkerW" ||
                    fgClass == "Shell_TrayWnd" ||
                    fgClass == "Shell_SecondaryTrayWnd" ||
                    fgClass == "NotifyIconOverflowWindow" ||
                    fgClass == "Windows.UI.Core.CoreWindow" ||
                    fgClass == "ForegroundStaging" ||
                    fgClass == "Shell_InputSwitchTopLevelWindow" ||
                    fgClass == "TaskListThumbnailWnd" ||
                    fgClass == "MultitaskingViewFrame" ||
                    fgClass == "tooltips_class32" ||
                    fgClass == "Xaml_WindowedPopupClass" ||
                    fgClass == "#32768" ||
                    fgClass == "ApplicationManager_DesktopShellWindow";

                // For explorer.exe, only real File Explorer windows (CabinetWClass / ExploreWClass) count as open apps
                bool isExplorerDesktop =
                    fgExe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                    fgClass != "CabinetWClass" &&
                    fgClass != "ExploreWClass";

                bool isExcludedShell =
                    isCloaked ||
                    isOwnProcess ||
                    isDesktopOrShellClass ||
                    isDesktopContextMenu ||
                    isExplorerDesktop ||
                    fgExe.Equals("OpenPixel.exe", StringComparison.OrdinalIgnoreCase) ||
                    fgExe.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase) ||
                    fgExe.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                    fgExe.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
                    fgExe.Equals("LockApp.exe", StringComparison.OrdinalIgnoreCase) ||
                    fgExe.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase) ||
                    IsScreenCaptureToolName(fgExe);

                if (foregroundIsDesktop)
                {
                    _lastRealFgWasDesktop = true;
                    desktopForeground = true;
                }
                else if (isOwnProcess || isDesktopContextMenu || isExplorerDesktop ||
                         fgClass == "Shell_TrayWnd" || fgClass == "Shell_SecondaryTrayWnd" ||
                         fgExe.Equals("OpenPixel.exe", StringComparison.OrdinalIgnoreCase))
                {
                    // Interacting with the notch itself, the taskbar, or right-clicking the desktop
                    // preserves whether the user is on the Home Screen vs over an app window.
                    desktopForeground = _lastRealFgWasDesktop;
                }
                else if (!isExcludedShell)
                {
                    _lastRealFgWasDesktop = false;
                    desktopForeground = false;
                }
                else
                {
                    desktopForeground = _lastRealFgWasDesktop;
                }

                if (!isExcludedShell)
                {
                    Screen fgScreen = Screen.FromHandle(fgWnd);
                    bool sameMonitor = fgScreen == null || notchScreen == null ||
                                       string.Equals(fgScreen.DeviceName, notchScreen.DeviceName, StringComparison.OrdinalIgnoreCase);

                    int winW = wrc.right - wrc.left;
                    int winH = wrc.bottom - wrc.top;
                    var winRect = new Rectangle(wrc.left, wrc.top, Math.Max(0, winW), Math.Max(0, winH));
                    Rectangle overlap = Rectangle.Intersect(winRect, notchBounds);
                    long notchArea = Math.Max(1L, (long)notchBounds.Width * notchBounds.Height);
                    long overlapArea = (long)overlap.Width * overlap.Height;
                    bool onNotchMonitor = sameMonitor || overlapArea >= (long)(notchArea * 0.25);

                    if (onNotchMonitor)
                    {
                        Rectangle scr = fgScreen?.Bounds ?? notchBounds;
                        bool coversFullMonitor =
                            wrc.left <= scr.Left + 4 && wrc.top <= scr.Top + 4 &&
                            wrc.right >= scr.Right - 4 && wrc.bottom >= scr.Bottom - 4;

                        // Check Windows shell notification state:
                        // qState == 3 (QUNS_RUNNING_D3D_FULL_SCREEN) is a true exclusive D3D fullscreen game/app.
                        // Do NOT treat qState == 2 (QUNS_BUSY) as fullscreen because Windows sets QUNS_BUSY
                        // for ordinary maximized apps (Files, Chrome, VS Code) whenever the taskbar is hidden!
                        bool qunsD3dFullscreen = false;
                        try
                        {
                            if (SHQueryUserNotificationState(out int qState) == 0 && qState == 3)
                                qunsD3dFullscreen = true;
                        }
                        catch { }

                        bool zoomed = IsZoomed(fgWnd);

                        // Fullscreen alone is NOT a game: Files, browsers, chat, media players and
                        // editors also cover the whole monitor when maximized with a hidden taskbar.
                        // Known games (including windowed-maximized Minecraft!) always activate Game Mode.
                        // Strict game rule: a known game exe, or a real exclusive 3D
                        // surface. See DecideFullscreenGame.
                        bool knownNonGame = IsKnownNonGameDesktopApp(fgExe) || IsGameBlocked(state, fgExe);
                        bool fullscreenShape = qunsD3dFullscreen || (coversFullMonitor && !zoomed);
                        if (!knownNonGame && DecideFullscreenGame(state, fgExe, fgWnd, qunsD3dFullscreen, coversFullMonitor, zoomed))
                        {
                            isFullscreen = true;
                        }
                        if (fullscreenShape || isFullscreen)
                        {
                            lock (state.SyncRoot) state.IsAnyFullscreenApp = true;
                        }
                        else
                        {
                            lock (state.SyncRoot) state.IsAnyFullscreenApp = false;
                        }

                        bool touchesNotchTop = wrc.top <= scr.Top + 48 && winW >= (int)(scr.Width * 0.70f);
                        isForegroundMaximized = zoomed && touchesNotchTop;
                    }
                }
                else
                {
                    lock (state.SyncRoot) state.IsAnyFullscreenApp = false;
                }
            }
            else
            {
                lock (state.SyncRoot) state.IsAnyFullscreenApp = false;
            }

            // If foreground is on another monitor, or is Start Menu / Search / Windows Taskbar / OpenPixel Taskbar,
            // preserve auto-hide whenever a visible maximized app is still covering the notch's monitor!
            if (!isForegroundMaximized && !desktopForeground)
            {
                isForegroundMaximized = HasMaximizedWindowOnMonitor(notchBounds, (uint)Environment.ProcessId);
            }

            // 5b. Fullscreen latch: only hold while a shell flyout/Start menu is briefly above
            // a true fullscreen game. Switching to the desktop, closing/minimising, or focusing any
            // different real app window immediately clears the latch so the notch never gets stuck.
            if (isFullscreen)
            {
                _fullscreenLatchHwnd = fgWnd;
            }
            else if (_fullscreenLatchHwnd != IntPtr.Zero)
            {
                bool fgIsDifferentRealApp = fgWnd != IntPtr.Zero && fgWnd != _fullscreenLatchHwnd && !desktopForeground &&
                    !fgExe.Equals("OpenPixel.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fgExe.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fgExe.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) &&
                    !fgExe.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase);

                bool latchStillFullscreen = false;
                if (!fgIsDifferentRealApp && !foregroundIsDesktop && !desktopForeground)
                {
                    try
                    {
                        if (Win32Layered.IsWindow(_fullscreenLatchHwnd) &&
                            Win32Layered.IsWindowVisible(_fullscreenLatchHwnd) &&
                            !IsIconic(_fullscreenLatchHwnd) &&
                            Win32Layered.GetWindowRect(_fullscreenLatchHwnd, out var lrc))
                        {
                            Rectangle lsb = Screen.FromHandle(_fullscreenLatchHwnd).Bounds;
                            latchStillFullscreen =
                                lrc.left <= lsb.Left + 4 && lrc.top <= lsb.Top + 4 &&
                                lrc.right >= lsb.Right - 4 && lrc.bottom >= lsb.Bottom - 4;
                        }
                    }
                    catch { latchStillFullscreen = false; }
                }

                if (foregroundIsDesktop || desktopForeground || fgIsDifferentRealApp || !latchStillFullscreen)
                {
                    _fullscreenLatchHwnd = IntPtr.Zero;
                }
                else
                {
                    isFullscreen = true;
                }
            }

            // 5c. Real FPS from the foreground game's display presents. The latch window
            // keeps the game as the measurement target while the Start menu is above it.
            if (isFullscreen)
            {
                IntPtr gameWnd = _fullscreenLatchHwnd != IntPtr.Zero ? _fullscreenLatchHwnd : fgWnd;
                if (gameWnd != IntPtr.Zero) Win32Layered.GetWindowThreadProcessId(gameWnd, out fgPid);

                bool measured = false;
                try { measured = MeasurePresentFps((int)fgPid, nowMs, ref fpsVal, ref fpsAvail); }
                catch { measured = false; }
                if (!measured) MeasureDwmFps(nowMs, ref fpsVal, ref fpsAvail);
            }
            else
            {
                ResetPresentFps();
                fpsVal = 0.0f;
                fpsAvail = false;
            }

            // 6. Privacy Sensor Dots (Win32 NonPackaged + UWP Packaged across Mic, Camera,
            // Screen Capture). These are WinRT capability queries; they only run while a
            // surface that draws the dots is open.
            string micApp = state.Sensors.MicAppName;
            string camApp = state.Sensors.CamAppName;
            string scrApp = state.Sensors.ScreenAppName;
            if (WantCapabilityProbe)
            {
                ++CapabilityProbeCount;
                micApp = QueryActiveCapabilityApp(state, "microphone");
                camApp = QueryActiveCapabilityApp(state, "webcam");
                scrApp = QueryActiveCapabilityApp(state, "graphicsCaptureWithoutBorder");
                if (string.IsNullOrEmpty(scrApp)) scrApp = QueryActiveCapabilityApp(state, "graphicsCaptureProgrammatic");
            }

            // 7. Real Mic Peak Level via CoreAudio IAudioMeterInformation. Reading the
            // capture endpoint keeps the audio engine awake, so it is read only while a
            // level meter is on screen.
            float micPeak = state.MicPeakLevel;
            if (WantMicMeter)
            {
                ++MicMeterCount;
                micPeak = state.GlobalMicMuted ? 0.0f : CoreAudioInterop.TryGetCapturePeakLevel();
            }

            lock (state.SyncRoot)
            {
                state.Telemetry.CpuPercent = Math.Clamp(cpuPct, 0.0f, 100.0f);
                state.Telemetry.CpuTempAvailable = false; // Zero fake motherboard temps on desktops!
                state.Telemetry.GpuTempAvailable = false;
                state.Telemetry.GpuPercent = Math.Clamp(gpuPct, 0.0f, 100.0f);
                state.Telemetry.GpuPercentAvailable = gpuAvail;
                state.Telemetry.Fps = fpsVal;
                state.Telemetry.FpsAvailable = fpsAvail;
                state.Telemetry.RamPercent = Math.Clamp((float)mem.dwMemoryLoad, 0.0f, 100.0f);
                state.Telemetry.StoragePercent = diskPct;
                state.Telemetry.NetDownKbps = downKbps;
                state.Telemetry.NetUpKbps = upKbps;
                bool prevCharging = state.Telemetry.IsCharging;
                bool hadBatteryBaseline = _chargingBaselineInitialized;
                int battPct = Math.Clamp((int)MathF.Round(pwr.BatteryLifePercent * 100.0f), 0, 100);
                bool nowCharging = pwr.PowerLineStatus == PowerLineStatus.Online;
                state.Telemetry.BatteryPercent = battPct;
                state.Telemetry.HasBattery = HasBattery;
                state.Telemetry.IsCharging = nowCharging;
                _chargingBaselineInitialized = true;
                if (hadBatteryBaseline && state.Telemetry.HasBattery && !prevCharging && nowCharging)
                {
                    state.ToastPopupType = TopPopupType.Charging;
                    state.ToastTitle = $"{battPct}%";
                    state.ToastSubtitle = "Charging";
                    state.ToastProgress01 = battPct / 100.0f;
                    state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                    state.ToastIsReminder = false;
                    state.ToastStartMs = nowMs;
                    state.ToastExpireMs = nowMs + 3200;
                    state.ToastActive = true;
                    RequestUiWake();
                }

                state.MicPeakLevel = micPeak;

                bool fgChanged = state.IsFullscreenGameActive != isFullscreen ||
                                 state.IsForegroundMaximized != isForegroundMaximized ||
                                 state.IsDesktopForeground != desktopForeground;

                state.IsFullscreenGameActive = isFullscreen;
                state.IsForegroundMaximized = isForegroundMaximized;
                state.IsDesktopForeground = desktopForeground;
                state.IsGameCursorShowing = cursorShowing;
                state.ActiveFullscreenApp = fgExe;
                if (fgChanged) RequestUiWake();

                // Live mic detection: trust real CoreAudio active capture sessions (WASAPI AudioSessionStateActive).
                // Electron/Chromium apps (e.g. Antigravity voice-to-text) often leave CapabilityAccessManager's
                // LastUsedTimeStop == 0 in the registry after dictation ends; only use the registry fallback
                // when live capture audio (micPeak) is actually present so the timer clears promptly once done!
                string coreCaptureApp = CoreAudioInterop.TryGetActiveCaptureAppName(state);
                string regMicApp = FormatFriendlyAppName(micApp);
                // If OBS is sitting idle in the background (not recording) while Discord is in voice or active,
                // never mislabel the call as "OBS Studio"!
                bool regIsIdleObs = !state.ObsRecordingActive &&
                                    regMicApp.Equals("OBS Studio", StringComparison.OrdinalIgnoreCase);
                if (state.Discord.InVoice)
                {
                    coreCaptureApp = "Discord";
                }
                string resolvedMicApp = !string.IsNullOrEmpty(coreCaptureApp)
                    ? coreCaptureApp
                    : (regIsIdleObs ? "" : regMicApp);
                bool discordBypassed = IsDiscordMicApp(coreCaptureApp) || IsDiscordMicApp(micApp) || IsDiscordMicApp(resolvedMicApp);
                bool hasLiveAudio = !state.GlobalMicMuted && !state.Discord.InVoice && micPeak > 0.022f;
                bool liveMicNow = !discordBypassed &&
                                  (!string.IsNullOrEmpty(coreCaptureApp) || hasLiveAudio);
                if (liveMicNow)
                {
                    _lastMicActiveMs = nowMs;
                    if (!string.IsNullOrEmpty(resolvedMicApp)) _lastMicAppName = resolvedMicApp;

                    if (state.Sensors.MicCallStartMs <= 0) state.Sensors.MicCallStartMs = nowMs;
                    state.Sensors.MicActive = true;
                    state.Sensors.MicAppName = !string.IsNullOrEmpty(_lastMicAppName) ? _lastMicAppName : "Microphone";
                }
                else if (!discordBypassed && _lastMicActiveMs > 0 && (nowMs - _lastMicActiveMs) < 1800 && !IsDiscordMicApp(_lastMicAppName))
                {
                    // Short 1.8s grace hold after talking/recording stops, then clear cleanly
                    state.Sensors.MicActive = true;
                    if (state.Sensors.MicCallStartMs <= 0) state.Sensors.MicCallStartMs = _lastMicActiveMs;
                    if (!string.IsNullOrEmpty(_lastMicAppName)) state.Sensors.MicAppName = _lastMicAppName;
                }
                else
                {
                    state.Sensors.MicActive = false;
                    state.Sensors.MicCallStartMs = 0;
                    state.Sensors.MicAppName = "";
                    state.MicPillDismissedForCall = false;
                    _lastMicAppName = "";
                    _lastMicActiveMs = 0;
                }

                state.Sensors.CamActive = !string.IsNullOrEmpty(camApp);
                state.Sensors.CamAppName = camApp;

                state.Sensors.ScreenActive = !string.IsNullOrEmpty(scrApp);
                state.Sensors.ScreenAppName = scrApp;

                // Muted-mic speaking alert (never triggered by svchost/system services)
                bool micJustStarted = state.Sensors.MicActive && !_wasMicActiveLastTick;
                _wasMicActiveLastTick = state.Sensors.MicActive;
                if (state.GlobalMicMuted && state.Sensors.MicActive && state.Settings.ShowGlobalMuteNotice &&
                    !IsSystemServiceApp(micApp) &&
                    (micJustStarted || (micPeak > 0.04f && (nowMs - _lastMutedMicNoticeMs) > 12000)))
                {
                    _lastMutedMicNoticeMs = nowMs;
                    state.ToastPopupType = TopPopupType.MicMute;
                    state.ToastTitle = "mic muted";
                    state.ToastSubtitle = $"{micApp} · Ctrl+Alt+M";
                    state.ToastAccent = Color.FromArgb(255, 255, 69, 58);
                    state.ToastIsReminder = false;
                    state.ToastActive = true;
                    state.ToastExpireMs = nowMs + (long)(state.Settings.NoticeDurationSec * 1000.0f);
                }
            }
        }

        public static bool IsDiscordMicApp(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return false;
            return appName.Contains("discord", StringComparison.OrdinalIgnoreCase);
        }

        private static void CheckLockKey(GlobalAppState state, int vk, ref short prevState, string keyName)
        {
            short cur = Win32Layered.GetKeyState(vk);
            if ((cur & 1) != (prevState & 1))
            {
                prevState = cur;
                lock (state.SyncRoot)
                {
                    if (state.IsFullscreenGameActive) return;
                    bool isOn = (cur & 1) != 0;
                    state.ToastPopupType = TopPopupType.LockKey;
                    state.ToastTitle = $"{keyName} {(isOn ? "ON" : "OFF")}";
                    state.ToastSubtitle = "";
                    state.ToastAccent = isOn ? Color.FromArgb(255, 48, 209, 88) : Color.FromArgb(255, 185, 182, 174);
                    state.ToastIsReminder = false;
                    state.ToastActive = true;
                    state.ToastExpireMs = ConfigManager.GetTickMs() + (long)(state.Settings.NoticeDurationSec * 1000.0f);
                }
            }
        }

        private static bool IsSystemServiceApp(string appOrPath)
        {
            if (string.IsNullOrWhiteSpace(appOrPath)) return true;
            string name = Path.GetFileName(appOrPath);
            if (name.Equals("OpenPixel.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("audiodg.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("RuntimeBroker.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("backgroundTaskHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (appOrPath.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) &&
                name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        internal static bool IsSensorAppIgnored(GlobalAppState state, string appOrPath)
        {
            if (IsSystemServiceApp(appOrPath)) return true;
            string exeName = Path.GetFileName(appOrPath);
            lock (state.SyncRoot)
            {
                foreach (string ig in state.Settings.IgnoredSensorApps)
                {
                    if (string.IsNullOrWhiteSpace(ig)) continue;
                    if (ig.Equals(exeName, StringComparison.OrdinalIgnoreCase) ||
                        ig.Equals(appOrPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal static string FormatFriendlyAppName(string raw, int pid = 0)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string name = raw.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            string low = name.ToLowerInvariant();

            // If a browser is capturing audio/mic, inspect its window title to identify the web app (Gemini, Meet, Discord, etc.)
            if (low == "chrome" || low == "msedge" || low == "firefox" || low == "brave" || low == "opera" || low == "vivaldi" || low == "arc")
            {
                string webApp = TryDetectBrowserWebAppTitle(name, pid);
                if (!string.IsNullOrEmpty(webApp)) return webApp;
                return low switch
                {
                    "chrome" => "Chrome",
                    "msedge" => "Edge",
                    "firefox" => "Firefox",
                    "brave" => "Brave",
                    "opera" => "Opera",
                    "vivaldi" => "Vivaldi",
                    "arc" => "Arc",
                    _ => name
                };
            }

            if (low.Contains("wispr")) return "Wispr Flow";
            if (low == "discord" || low == "discordptb" || low == "discordcanary") return "Discord";
            if (low == "ms-teams" || low == "teams") return "Microsoft Teams";
            if (low == "zoom") return "Zoom";
            if (low == "slack") return "Slack";
            if (low == "obs64" || low == "obs32") return "OBS Studio";
            if (low == "spotify") return "Spotify";
            if (low == "antigravity") return "Antigravity";
            if (low == "code") return "VS Code";
            return name;
        }

        private static string TryDetectBrowserWebAppTitle(string procName, int pid)
        {
            try
            {
                string title = "";
                if (pid > 0)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        if (!string.IsNullOrWhiteSpace(p.MainWindowTitle)) title = p.MainWindowTitle;
                    }
                    catch { }
                }
                if (string.IsNullOrWhiteSpace(title))
                {
                    var procs = Process.GetProcessesByName(procName);
                    foreach (var p in procs)
                    {
                        try
                        {
                            if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(p.MainWindowTitle))
                                title = p.MainWindowTitle;
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                if (string.IsNullOrWhiteSpace(title)) return "";
                string tl = title.ToLowerInvariant();
                if (tl.Contains("gemini")) return "Gemini";
                if (tl.Contains("chatgpt")) return "ChatGPT";
                if (tl.Contains("claude")) return "Claude";
                if (tl.Contains("google meet") || tl.Contains("meet -")) return "Google Meet";
                if (tl.Contains("discord")) return "Discord";
                if (tl.Contains("zoom")) return "Zoom";
                if (tl.Contains("teams")) return "Teams";
                if (tl.Contains("slack")) return "Slack";
                if (tl.Contains("youtube")) return "YouTube";
                if (tl.Contains("twitch")) return "Twitch";
                if (tl.Contains("whatsapp")) return "WhatsApp";
                if (tl.Contains("messenger")) return "Messenger";
            }
            catch { }
            return "";
        }

        private static string QueryActiveCapabilityApp(GlobalAppState state, string capability)
        {
            try
            {
                string capRoot = $@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}";
                RegistryKey[] hives = { Registry.CurrentUser, Registry.LocalMachine };

                string bestApp = "";
                long bestStart = -1;

                foreach (RegistryKey hive in hives)
                {
                    // 1. Win32 NonPackaged apps (pick most recently started active app instead of alphabetical first)
                    using (RegistryKey nonPkg = hive.OpenSubKey(capRoot + @"\NonPackaged"))
                    {
                        if (nonPkg != null)
                        {
                            foreach (string subName in nonPkg.GetSubKeyNames())
                            {
                                using RegistryKey sub = nonPkg.OpenSubKey(subName);
                                if (sub == null) continue;
                                if (sub.GetValue("LastUsedTimeStop") is long stopTime && stopTime == 0)
                                {
                                    long startTime = sub.GetValue("LastUsedTimeStart") is long st ? st : 0;
                                    string decodedPath = subName.Replace('#', '\\');
                                    string exe = Path.GetFileName(decodedPath);
                                    if (!IsSensorAppIgnored(state, decodedPath) && !IsSensorAppIgnored(state, exe))
                                    {
                                        if (startTime >= bestStart)
                                        {
                                            bestStart = startTime;
                                            bestApp = FormatFriendlyAppName(exe);
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // 2. Packaged UWP Store apps directly under ConsentStore\{capability}
                    using (RegistryKey pkgRoot = hive.OpenSubKey(capRoot))
                    {
                        if (pkgRoot != null)
                        {
                            foreach (string subName in pkgRoot.GetSubKeyNames())
                            {
                                if (subName.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
                                using RegistryKey sub = pkgRoot.OpenSubKey(subName);
                                if (sub == null) continue;
                                if (sub.GetValue("LastUsedTimeStop") is long stopTime && stopTime == 0)
                                {
                                    long startTime = sub.GetValue("LastUsedTimeStart") is long st ? st : 0;
                                    string friendly = ResolveUwpPackageFriendlyName(subName);
                                    if (!IsSensorAppIgnored(state, subName) && !IsSensorAppIgnored(state, friendly))
                                    {
                                        if (startTime >= bestStart)
                                        {
                                            bestStart = startTime;
                                            bestApp = FormatFriendlyAppName(friendly);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                return bestApp;
            }
            catch { }
            return "";
        }

        public static void RefreshAppAudioSessions(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            long now = ConfigManager.GetTickMs();
            if (!force && (now - state.LastAppAudioScanMs) < 900) return;
            state.LastAppAudioScanMs = now;
            var list = CoreAudioInterop.GetRenderAppAudioSessions();
            lock (state.SyncRoot)
            {
                state.AppAudioSessions.Clear();
                state.AppAudioSessions.AddRange(list);
            }
        }

        public static void SetAppAudioVolume(GlobalAppState state, int pid, string processName, float volume01)
        {
            float clamped = Math.Clamp(volume01, 0.0f, 1.0f);
            CoreAudioInterop.SetAppVolume(pid, processName, clamped);
            lock (state.SyncRoot)
            {
                foreach (var s in state.AppAudioSessions)
                {
                    if ((pid > 0 && s.ProcessId == pid) ||
                        (!string.IsNullOrEmpty(processName) && string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase)))
                    {
                        s.Volume01 = clamped;
                        if (clamped > 0.01f) s.Muted = false;
                    }
                }
            }
            RequestUiWake();
        }

        public static void ToggleAppAudioMute(GlobalAppState state, int pid, string processName)
        {
            bool newMuted = CoreAudioInterop.ToggleAppMute(pid, processName);
            lock (state.SyncRoot)
            {
                foreach (var s in state.AppAudioSessions)
                {
                    if ((pid > 0 && s.ProcessId == pid) ||
                        (!string.IsNullOrEmpty(processName) && string.Equals(s.ProcessName, processName, StringComparison.OrdinalIgnoreCase)))
                    {
                        s.Muted = newMuted;
                    }
                }
            }
            RequestUiWake();
        }

        private static string ResolveUwpPackageFriendlyName(string packageFamilyName)
        {
            if (string.IsNullOrWhiteSpace(packageFamilyName)) return "";
            try
            {
                var info = AppInfo.GetFromAppUserModelId(packageFamilyName + "!App");
                if (!string.IsNullOrWhiteSpace(info?.DisplayInfo?.DisplayName))
                    return info.DisplayInfo.DisplayName;
            }
            catch { }
            int under = packageFamilyName.IndexOf('_');
            string pkg = under > 0 ? packageFamilyName.Substring(0, under) : packageFamilyName;
            int dot = pkg.LastIndexOf('.');
            return (dot >= 0 && dot + 1 < pkg.Length) ? pkg.Substring(dot + 1) : pkg;
        }

        // ====================================================================
        // 1 Hz Reminders Scheduler, Repeat Rules, Focus Timer & Lyrics Index
        // ====================================================================
        private static bool _chargingBaselineInitialized = false;
        private static bool _wifiBaselineInitialized = false;
        private static bool _prevWifiUp = false;
        private static bool _btBaselineInitialized = false;
        private static readonly HashSet<string> _prevConnectedBt = new(StringComparer.OrdinalIgnoreCase);
        private static long _lastConnectivityPollMs = 0;
        private static int _connectivityPollRunning = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public int dwSize;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BLUETOOTH_DEVICE_INFO
        {
            public int dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
            public SYSTEMTIME stLastSeen;
            public SYSTEMTIME stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            public string szName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEMTIME
        {
            public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
        }

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        private static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS searchParams, ref BLUETOOTH_DEVICE_INFO deviceInfo);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BluetoothFindNextDevice(IntPtr hFind, ref BLUETOOTH_DEVICE_INFO deviceInfo);

        [DllImport("BluetoothAPIs.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

        private static string QueryCurrentWifiSsid()
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "netsh.exe",
                    Arguments = "wlan show interfaces",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                });
                if (p == null) return "";
                string txt = p.StandardOutput.ReadToEnd();
                p.WaitForExit(1500);
                foreach (string rawLine in txt.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) &&
                        !line.StartsWith("BSSID", StringComparison.OrdinalIgnoreCase))
                    {
                        int colon = line.IndexOf(':');
                        if (colon >= 0)
                        {
                            string ssid = line.Substring(colon + 1).Trim();
                            if (!string.IsNullOrWhiteSpace(ssid)) return ssid;
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        private static List<string> QueryConnectedBluetoothNames()
        {
            var list = new List<string>();
            try
            {
                var sp = new BLUETOOTH_DEVICE_SEARCH_PARAMS
                {
                    dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
                    fReturnAuthenticated = false,
                    fReturnRemembered = false,
                    fReturnUnknown = false,
                    fReturnConnected = true,
                    fIssueInquiry = false,
                    cTimeoutMultiplier = 0,
                    hRadio = IntPtr.Zero
                };
                var info = new BLUETOOTH_DEVICE_INFO { dwSize = Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>() };
                IntPtr hFind = BluetoothFindFirstDevice(ref sp, ref info);
                if (hFind != IntPtr.Zero)
                {
                    try
                    {
                        do
                        {
                            if (info.fConnected && !string.IsNullOrWhiteSpace(info.szName))
                                list.Add(info.szName.Trim());
                        }
                        while (BluetoothFindNextDevice(hFind, ref info));
                    }
                    finally
                    {
                        BluetoothFindDeviceClose(hFind);
                    }
                }
            }
            catch { }
            return list;
        }

        private static void PollHardwareConnectivityPopups(GlobalAppState state, long nowMs)
        {
            if (nowMs - _lastConnectivityPollMs < 2000) return;
            if (Interlocked.Exchange(ref _connectivityPollRunning, 1) != 0) return;
            _lastConnectivityPollMs = nowMs;

            _ = Task.Run(() =>
            {
                try
                {
                    // 1. Wi-Fi connection transition
                    bool wifiUp = false;
                    try
                    {
                        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                        {
                            if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                                nic.OperationalStatus == OperationalStatus.Up)
                            {
                                wifiUp = true;
                                break;
                            }
                        }
                    }
                    catch { }

                    if (!_wifiBaselineInitialized)
                    {
                        _wifiBaselineInitialized = true;
                        _prevWifiUp = wifiUp;
                    }
                    else if (!_prevWifiUp && wifiUp)
                    {
                        _prevWifiUp = true;
                        string ssid = QueryCurrentWifiSsid();
                        long tNow = ConfigManager.GetTickMs();
                        lock (state.SyncRoot)
                        {
                            state.ToastPopupType = TopPopupType.Wifi;
                            state.ToastTitle = "Wi-Fi Connected";
                            state.ToastSubtitle = string.IsNullOrWhiteSpace(ssid) ? "Online" : ssid;
                            state.ToastAccent = Color.FromArgb(255, 56, 189, 248);
                            state.ToastIsReminder = false;
                            state.ToastStartMs = tNow;
                            state.ToastExpireMs = tNow + 3400;
                            state.ToastActive = true;
                        }
                        RequestUiWake();
                    }
                    else
                    {
                        _prevWifiUp = wifiUp;
                    }

                    // 2. Bluetooth device connection transition (instant in-memory Windows BT stack query)
                    var btNow = QueryConnectedBluetoothNames();
                    if (!_btBaselineInitialized)
                    {
                        _btBaselineInitialized = true;
                        _prevConnectedBt.Clear();
                        foreach (string name in btNow) _prevConnectedBt.Add(name);
                    }
                    else
                    {
                        string newlyConnected = null;
                        foreach (string name in btNow)
                        {
                            if (!_prevConnectedBt.Contains(name))
                            {
                                newlyConnected = name;
                                break;
                            }
                        }
                        _prevConnectedBt.Clear();
                        foreach (string name in btNow) _prevConnectedBt.Add(name);

                        if (!string.IsNullOrWhiteSpace(newlyConnected))
                        {
                            long tNow = ConfigManager.GetTickMs();
                            lock (state.SyncRoot)
                            {
                                state.ToastPopupType = TopPopupType.Bluetooth;
                                state.ToastTitle = newlyConnected;
                                state.ToastSubtitle = "Connected";
                                state.ToastAccent = Color.FromArgb(255, 10, 132, 255);
                                state.ToastIsReminder = false;
                                state.ToastStartMs = tNow;
                                state.ToastExpireMs = tNow + 3600;
                                state.ToastActive = true;
                            }
                            RequestUiWake();
                        }
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _connectivityPollRunning, 0);
                }
            });
        }

        public static void Tick1HzRemindersAndTimers(GlobalAppState state)
        {
            if (state == null) return;
            long nowMs = ConfigManager.GetTickMs();
            long unixNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PollHardwareConnectivityPopups(state, nowMs);

            lock (state.SyncRoot)
            {
                // Advance unknown-duration SMTC elapsed position smoothly between SMTC events
                // PositionSec is now smoothly advanced at 60-120fps on the animation tick;
                // only advance here as a 1Hz fallback when the animation timer is paused.
                if (state.Media.HasSession && state.Media.IsPlaying && !state.IslandOpen &&
                    !state.Settings.ShowLyricsOnRestingNotch && MediaClockIsStale())
                {
                    // Only a fallback: never add a second clock while the 60-120fps
                    // render loop is already advancing PositionSec, or lyrics run 2x
                    // ahead and snap backwards on every provider poll.
                    AdvanceMediaClockLocked(state, 1.0);
                }

                // Focus timer countdown
                if (state.FocusTimerRunning && state.FocusTimerRemainingSec > 0)
                {
                    state.FocusTimerRemainingSec--;
                    if (state.FocusTimerRemainingSec == 0)
                    {
                        state.FocusTimerRunning = false;
                        state.ToastPopupType = TopPopupType.Reminder;
                        state.ToastTitle = "Focus session complete";
                        state.ToastSubtitle = "Take a short break";
                        state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                        state.ToastIsReminder = false;
                        state.ToastActive = true;
                        state.ToastExpireMs = nowMs + 8000;
                    }
                }

                // Reminders due check & repeat rescheduling
                for (int i = 0; i < state.Reminders.Count; ++i)
                {
                    var rem = state.Reminders[i];
                    if (rem == null) continue;

                    // Handle UI completion ("Done" hit region sets Completed=true directly)
                    if (rem.Completed)
                    {
                        if (TryRescheduleRepeatingReminder(rem, nowMs, unixNow))
                            continue;
                        continue;
                    }

                    // Keep DueUnixMs synchronized if UI snooze mutated DueTimestampMs directly
                    if (rem.DueTimestampMs > 0)
                    {
                        long expectedUnix = unixNow + (rem.DueTimestampMs - nowMs);
                        if (rem.DueUnixMs <= 0 || Math.Abs(expectedUnix - rem.DueUnixMs) > 2500)
                        {
                            rem.DueUnixMs = expectedUnix;
                        }
                    }
                    else if (rem.DueUnixMs > 0)
                    {
                        rem.DueTimestampMs = nowMs + (rem.DueUnixMs - unixNow);
                    }

                    if (!rem.Triggered && rem.DueTimestampMs > 0 && nowMs >= rem.DueTimestampMs)
                    {
                        rem.Triggered = true;
                        state.ActiveReminderId = rem.Id;
                        state.ToastPopupType = TopPopupType.Reminder;
                        state.ToastTitle = string.IsNullOrWhiteSpace(rem.Title) ? "Reminder" : rem.Title;
                        state.ToastSubtitle = rem.RepeatRule;
                        state.ToastAccent = Color.FromArgb(255, 255, 159, 10);
                        state.ToastIsReminder = true;
                        state.ToastActive = true;
                        state.ToastExpireMs = nowMs + 60000;
                        NotifyUiWake();
                    }
                }
            }
        }

        private static bool TryRescheduleRepeatingReminder(ReminderItem rem, long nowMs, long unixNow)
        {
            if (rem == null || string.IsNullOrWhiteSpace(rem.RepeatRule)) return false;
            string rule = rem.RepeatRule.Trim();
            if (rule.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                rule.Equals("Once", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            DateTimeOffset baseUtc = rem.DueUnixMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(rem.DueUnixMs)
                : DateTimeOffset.UtcNow;
            if (baseUtc < DateTimeOffset.UtcNow) baseUtc = DateTimeOffset.UtcNow;

            DateTimeOffset nextUtc;
            if (rule.Equals("Every day", StringComparison.OrdinalIgnoreCase) ||
                rule.Equals("Daily", StringComparison.OrdinalIgnoreCase))
            {
                nextUtc = baseUtc.AddDays(1);
            }
            else if (rule.Equals("Weekdays", StringComparison.OrdinalIgnoreCase))
            {
                nextUtc = baseUtc.AddDays(1);
                while (nextUtc.DayOfWeek == DayOfWeek.Saturday || nextUtc.DayOfWeek == DayOfWeek.Sunday)
                {
                    nextUtc = nextUtc.AddDays(1);
                }
            }
            else if (rule.Equals("Every week", StringComparison.OrdinalIgnoreCase) ||
                     rule.Equals("Weekly", StringComparison.OrdinalIgnoreCase))
            {
                nextUtc = baseUtc.AddDays(7);
            }
            else
            {
                return false;
            }

            long nextUnix = nextUtc.ToUnixTimeMilliseconds();
            rem.DueUnixMs = nextUnix;
            rem.DueTimestampMs = nowMs + (nextUnix - unixNow);
            rem.Triggered = false;
            rem.Completed = false;
            return true;
        }

        public static void SnoozeReminder(GlobalAppState state, long reminderId, int minutes = 10)
        {
            long nowMs = ConfigManager.GetTickMs();
            long unixNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long deltaMs = Math.Max(1, minutes) * 60_000L;
            lock (state.SyncRoot)
            {
                foreach (var rem in state.Reminders)
                {
                    if (rem.Id == reminderId)
                    {
                        rem.DueTimestampMs = nowMs + deltaMs;
                        rem.DueUnixMs = unixNow + deltaMs;
                        rem.Triggered = false;
                        rem.Completed = false;
                    }
                }
                if (state.ActiveReminderId == reminderId)
                {
                    state.ToastActive = false;
                    state.ToastIsReminder = false;
                }
            }
            ConfigManager.SaveRemindersAtomic(state);
        }

        public static void CompleteReminder(GlobalAppState state, long reminderId)
        {
            long nowMs = ConfigManager.GetTickMs();
            long unixNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (state.SyncRoot)
            {
                foreach (var rem in state.Reminders)
                {
                    if (rem.Id == reminderId)
                    {
                        rem.Completed = true;
                        TryRescheduleRepeatingReminder(rem, nowMs, unixNow);
                    }
                }
                if (state.ActiveReminderId == reminderId)
                {
                    state.ToastActive = false;
                    state.ToastIsReminder = false;
                }
            }
            ConfigManager.SaveRemindersAtomic(state);
        }

        // ====================================================================
        // Launcher Slots (Ctrl+Alt+1..6 + UI Clicks)
        // ====================================================================
        public static void ExecuteLauncherSlot(GlobalAppState state, int slotIndex)
        {
            if (state == null || slotIndex < 0 || slotIndex >= 6) return;
            string target;
            lock (state.SyncRoot) target = state.LauncherSlots[slotIndex]?.TargetPath ?? "";

            if (!string.IsNullOrWhiteSpace(target))
            {
                // Launch asynchronously on a background worker so ShellExecuteExW never blocks the notch UI thread!
                string launchTarget = target;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { Process.Start(new ProcessStartInfo(launchTarget) { UseShellExecute = true }); }
                    catch { }
                });
                return;
            }

            // Unconfigured slot: let user pick an app/file cleanly
            ConfigureLauncherSlot(state, slotIndex);
        }

        public static void ConfigureLauncherSlot(GlobalAppState state, int slotIndex)
        {
            if (state == null || slotIndex < 0 || slotIndex >= 6) return;
            var sync = System.Threading.SynchronizationContext.Current;
            void OpenPicker()
            {
                try
                {
                    using var dlg = new OpenFileDialog
                    {
                        Title = $"Configure Launcher Slot {slotIndex + 1} (Ctrl+Alt+{slotIndex + 1})",
                        Filter = "Apps & Files (*.exe;*.lnk;*.bat;*.cmd;*.*)|*.exe;*.lnk;*.bat;*.cmd;*.*"
                    };
                    if (dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.FileName))
                    {
                        Color[] palette =
                        {
                            Color.FromArgb(255, 64, 156, 255),
                            Color.FromArgb(255, 48, 209, 88),
                            Color.FromArgb(255, 255, 159, 10),
                            Color.FromArgb(255, 191, 90, 242),
                            Color.FromArgb(255, 255, 55, 95),
                            Color.FromArgb(255, 100, 210, 255)
                        };
                        lock (state.SyncRoot)
                        {
                            state.LauncherSlots[slotIndex] ??= new LauncherSlot();
                            state.LauncherSlots[slotIndex].TargetPath = dlg.FileName;
                            state.LauncherSlots[slotIndex].Label = Path.GetFileNameWithoutExtension(dlg.FileName);
                            state.LauncherSlots[slotIndex].BadgeColor = palette[slotIndex % palette.Length];
                        }
                        ConfigManager.SaveAtomic(state);
                        RequestUiWake();
                    }
                }
                catch { }
            }
            // Defer off the layered notch click stack so OpenFileDialog never deadlocks or freezes!
            if (sync != null) sync.Post(_ => OpenPicker(), null);
            else OpenPicker();
        }

        // ====================================================================
        // Persistent Tabbed Clipboard (Text, Links, Images + OCR, Files)
        // ====================================================================
        public static void SuppressNextClipboardUpdate(int ms = 1200)
        {
            _suppressClipboardUntilMs = ConfigManager.GetTickMs() + ms;
        }

        public static void OnClipboardUpdated(GlobalAppState state)
        {
            if (state == null || !state.Settings.ClipboardHistoryEnabled) return;
            long nowMs = ConfigManager.GetTickMs();
            if (nowMs < _suppressClipboardUntilMs) return;

            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var files = Clipboard.GetFileDropList();
                    if (files != null && files.Count > 0)
                    {
                        var list = new List<string>(files.Count);
                        foreach (string f in files) if (!string.IsNullOrEmpty(f)) list.Add(f);
                        if (list.Count == 0) return;
                        string sig = "FILES:" + string.Join("|", list);
                        if (sig == _lastClipboardSignature) return;
                        _lastClipboardSignature = sig;

                        string first = Path.GetFileName(list[0]);
                        string preview = list.Count == 1 ? first : $"{first} (+{list.Count - 1} more)";
                        InsertClipboardEntry(state, new ClipboardEntry
                        {
                            Id = nowMs,
                            Category = ClipboardCategory.Files,
                            Text = string.Join("\n", list),
                            Preview = preview.Length > 72 ? preview.Substring(0, 72) : preview,
                            SourceInfo = $"{list.Count} file{(list.Count == 1 ? "" : "s")}",
                            FilePaths = list,
                            IsCurrent = true,
                            TimestampMs = nowMs
                        });
                        return;
                    }
                }

                if (Clipboard.ContainsImage())
                {
                    using Image img = Clipboard.GetImage();
                    if (img != null)
                    {
                        string dir = ConfigManager.GetClipboardImagesDirectory();
                        string imgPath = Path.Combine(dir, $"clip_{nowMs}.png");
                        using var bmp = new Bitmap(img);
                        bmp.Save(imgPath, ImageFormat.Png);

                        string sig = $"IMG:{bmp.Width}x{bmp.Height}:{new FileInfo(imgPath).Length}";
                        if (sig == _lastClipboardSignature)
                        {
                            try { File.Delete(imgPath); } catch { }
                            return;
                        }
                        _lastClipboardSignature = sig;

                        var entry = new ClipboardEntry
                        {
                            Id = nowMs,
                            Category = ClipboardCategory.Images,
                            Text = imgPath,
                            ImagePath = imgPath,
                            Preview = $"Image {bmp.Width}\u00D7{bmp.Height}",
                            SourceInfo = "PNG",
                            IsCurrent = true,
                            TimestampMs = nowMs
                        };
                        InsertClipboardEntry(state, entry);
                        RunClipboardOcrAsync(state, entry, imgPath);
                        return;
                    }
                }

                if (Clipboard.ContainsText())
                {
                    string txt = Clipboard.GetText();
                    if (string.IsNullOrWhiteSpace(txt)) return;
                    string sig = "TXT:" + txt;
                    if (sig == _lastClipboardSignature) return;
                    _lastClipboardSignature = sig;

                    bool isLink = txt.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                  txt.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                    InsertClipboardEntry(state, new ClipboardEntry
                    {
                        Id = nowMs,
                        Category = isLink ? ClipboardCategory.Links : ClipboardCategory.Text,
                        Text = txt,
                        Preview = txt.Length > 72 ? txt.Substring(0, 72) : txt,
                        SourceInfo = isLink ? "Link" : "Clipboard",
                        IsCurrent = true,
                        TimestampMs = nowMs
                    });
                }
            }
            catch { }
        }

        private static void InsertClipboardEntry(GlobalAppState state, ClipboardEntry entry)
        {
            lock (state.SyncRoot)
            {
                foreach (var e in state.ClipboardHistory) e.IsCurrent = false;

                // Deduplicate identical unpinned entry by moving it to top
                int existingIdx = state.ClipboardHistory.FindIndex(e =>
                    e.Category == entry.Category &&
                    string.Equals(e.Text ?? "", entry.Text ?? "", StringComparison.Ordinal));
                if (existingIdx >= 0)
                {
                    var ex = state.ClipboardHistory[existingIdx];
                    ex.IsCurrent = true;
                    ex.TimestampMs = entry.TimestampMs;
                    state.ClipboardHistory.RemoveAt(existingIdx);
                    state.ClipboardHistory.Insert(0, ex);
                    return;
                }

                state.ClipboardHistory.Insert(0, entry);

                // Keep up to 50 non-pinned items (always preserve pinned & snippets)
                int nonPinned = 0;
                for (int i = 0; i < state.ClipboardHistory.Count; ++i)
                {
                    var item = state.ClipboardHistory[i];
                    if (item.IsPinned || item.Category == ClipboardCategory.Snippets) continue;
                    nonPinned++;
                    if (nonPinned > 50)
                    {
                        state.ClipboardHistory.RemoveAt(i);
                        i--;
                    }
                }
            }
        }

        private static void RunClipboardOcrAsync(GlobalAppState state, ClipboardEntry entry, string imgPath)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!File.Exists(imgPath)) return;
                    var engine = OcrEngine.TryCreateFromUserProfileLanguages();
                    if (engine == null) return;

                    using var fs = File.OpenRead(imgPath);
                    using var ras = fs.AsRandomAccessStream();
                    var decoder = await BitmapDecoder.CreateAsync(ras);
                    using var swBmp = await decoder.GetSoftwareBitmapAsync();
                    var result = await engine.RecognizeAsync(swBmp);
                    if (!string.IsNullOrWhiteSpace(result?.Text))
                    {
                        lock (state.SyncRoot)
                        {
                            entry.OcrText = result.Text.Trim();
                        }
                    }
                }
                catch { }
            });
        }

        // ====================================================================
        // File Shelf Drag-In / Multi-Drag-Out / Copy
        // ====================================================================
        public static int AddFilesToShelf(GlobalAppState state, IEnumerable<string> paths)
        {
            if (state == null || paths == null) return 0;
            int added = 0;
            lock (state.SyncRoot)
            {
                foreach (string raw in paths)
                {
                    if (state.ShelfFiles.Count >= 12) break;
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string full = raw.Trim();
                    bool isFile = File.Exists(full);
                    bool isDir = !isFile && Directory.Exists(full);
                    if (!isFile && !isDir) continue;
                    if (state.ShelfFiles.Exists(x => x.FullPath.Equals(full, StringComparison.OrdinalIgnoreCase))) continue;

                    long size = 0;
                    if (isFile)
                    {
                        try { size = new FileInfo(full).Length; } catch { }
                    }
                    string ext = Path.GetExtension(full).ToLowerInvariant();
                    bool isImg = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp";

                    state.ShelfFiles.Add(new ShelfFileItem
                    {
                        FullPath = full,
                        DisplayName = Path.GetFileName(full),
                        Extension = ext,
                        FileSize = size,
                        IsImage = isImg,
                        Selected = false
                    });
                    added++;
                }
            }
            return added;
        }

        // ---- Drag OUT of the shelf ------------------------------------------
        // DoDragDrop runs a nested message loop, so the island keeps taking paint
        // and timer messages while the file is carried to a folder. Two rules keep
        // that loop safe:
        //   1. the drag starts from a posted message, never inside the mouse
        //      handler, so a pointer event is not held for the whole drag;
        //   2. while the drag is in flight no frame asks the window under the
        //      pointer (usually Explorer, the drop target) for a picture.
        // Without rule 2 the frame and the drop wait on each other. The island
        // froze, went black, and Windows drew its "not responding" box around it.
        public static volatile bool IsShelfDragActive;
        public static long ShelfDragStarts;
        public static long ShelfDragLastMs;

        public static string[] CollectShelfDragPaths(GlobalAppState state)
        {
            if (state == null) return Array.Empty<string>();
            lock (state.SyncRoot)
            {
                var selected = state.ShelfFiles.FindAll(f => f.Selected && (File.Exists(f.FullPath) || Directory.Exists(f.FullPath)));
                if (selected.Count == 0)
                    selected = state.ShelfFiles.FindAll(f => File.Exists(f.FullPath) || Directory.Exists(f.FullPath));
                if (selected.Count == 0) return Array.Empty<string>();
                var paths = new string[selected.Count];
                for (int i = 0; i < selected.Count; ++i) paths[i] = selected[i].FullPath;
                return paths;
            }
        }

        public static void StartShelfDragOut(Control source, GlobalAppState state)
        {
            if (source == null || state == null) return;
            string[] paths = CollectShelfDragPaths(state);
            if (paths.Length == 0) return;
            long t0 = Environment.TickCount64;
            IsShelfDragActive = true;
            Interlocked.Increment(ref ShelfDragStarts);
            try
            {
                var data = new DataObject(DataFormats.FileDrop, paths);
                source.DoDragDrop(data, DragDropEffects.Copy);
            }
            catch { }
            finally
            {
                Volatile.Write(ref ShelfDragLastMs, Environment.TickCount64 - t0);
                IsShelfDragActive = false;
                // One fresh frame now that the drop target is free again.
                try { RequestUiWake(); } catch { }
            }
        }

        // Harness hooks (`--shelf-drag-test`): the drag session without a mouse.
        internal static void TestShelfDragBegin()
        {
            IsShelfDragActive = true;
            Interlocked.Increment(ref ShelfDragStarts);
        }

        internal static void TestShelfDragEnd()
        {
            IsShelfDragActive = false;
            try { RequestUiWake(); } catch { }
        }

        // Copying shelf files used to run Clipboard.SetFileDropList on the UI
        // thread with no time limit. When another app held the clipboard, the
        // island froze with that call. The write now runs on one STA worker and
        // the caller waits for the handoff for at most 60 ms.
        private static readonly System.Collections.Concurrent.BlockingCollection<(string[] Paths, System.Threading.ManualResetEventSlim Done)> ShelfClipJobs = new();
        private static Thread _shelfClipThread;
        public static long ShelfClipboardWrites;
        public static long ShelfClipboardFails;
        public static long ShelfClipboardSlow;

        private static void EnsureShelfClipboardWorker()
        {
            if (_shelfClipThread != null) return;
            lock (ShelfClipJobs)
            {
                if (_shelfClipThread != null) return;
                var worker = new Thread(() =>
                {
                    foreach (var job in ShelfClipJobs.GetConsumingEnumerable())
                    {
                        try
                        {
                            if (job.Paths != null && job.Paths.Length > 0)
                            {
                                var sc = new StringCollection();
                                foreach (string p in job.Paths) sc.Add(p);
                                SuppressNextClipboardUpdate();
                                Clipboard.SetFileDropList(sc);
                                Interlocked.Increment(ref ShelfClipboardWrites);
                            }
                        }
                        catch { Interlocked.Increment(ref ShelfClipboardFails); }
                        finally { try { job.Done?.Set(); } catch { } }
                    }
                }) { IsBackground = true, Name = "OpenPixelShelfClipboard" };
                try { worker.SetApartmentState(ApartmentState.STA); } catch { }
                worker.Start();
                _shelfClipThread = worker;
            }
        }

        public static bool CopyShelfSelectionToClipboard(GlobalAppState state)
        {
            if (state == null) return false;
            string[] paths = CollectShelfDragPaths(state);
            if (paths.Length == 0) return false;
            var done = new ManualResetEventSlim(false);
            try
            {
                EnsureShelfClipboardWorker();
                ShelfClipJobs.Add((paths, done));
                // Bounded: a clipboard held by another app costs one frame, never
                // the whole app. The write finishes in the worker either way.
                if (!done.Wait(60)) Interlocked.Increment(ref ShelfClipboardSlow);
                return true;
            }
            catch { return false; }
        }

        // Harness hook (`--shelf-drag-test`): the handoff itself must be bounded.
        // It queues a no-op job, so the test never overwrites the user's clipboard.
        internal static long TestShelfCopyHandoffMs()
        {
            var done = new ManualResetEventSlim(false);
            long t0 = Environment.TickCount64;
            try
            {
                EnsureShelfClipboardWorker();
                ShelfClipJobs.Add((Array.Empty<string>(), done));
                done.Wait(60);
            }
            catch { }
            return Environment.TickCount64 - t0;
        }

        // ====================================================================
        // Colour Picker, Full Screenshot, Region Snip & Media Foundation MP4 Recorder
        // ====================================================================
        public static string PickScreenColorUnderCursor(GlobalAppState state)
        {
            Point pt = Cursor.Position;
            IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
            uint col = 0x00F07A1A;
            if (screenDc != IntPtr.Zero)
            {
                col = Win32Layered.GetPixel(screenDc, pt.X, pt.Y);
                Win32Layered.ReleaseDC(IntPtr.Zero, screenDc);
            }
            int r = (int)(col & 0xFF);
            int g = (int)((col >> 8) & 0xFF);
            int b = (int)((col >> 16) & 0xFF);
            string hex = $"#{r:X2}{g:X2}{b:X2}";

            try
            {
                SuppressNextClipboardUpdate(500);
                Clipboard.SetText(hex);
            }
            catch { }

            lock (state.SyncRoot)
            {
                state.LastPickedColorHex = hex;
                state.ToastPopupType = TopPopupType.ColorPicker;
                state.ToastTitle = $"Copied {hex}";
                state.ToastSubtitle = "Colour Picker";
                state.ToastAccent = Color.FromArgb(255, r, g, b);
                state.ToastIsReminder = false;
                state.ToastActive = true;
                state.ToastExpireMs = ConfigManager.GetTickMs() + 3200;
            }
            return hex;
        }

        public static void CaptureFullScreenshot(GlobalAppState state)
        {
            try
            {
                Screen scr = GetTargetScreen(state);
                Rectangle bounds = scr?.Bounds ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
                SaveRegionScreenshot(state, bounds, "Screenshot");
            }
            catch { }
        }

        public static void LaunchRegionSnip(GlobalAppState state)
        {
            try
            {
                // Freeze glass and switch all OpenPixel windows to WDA_NONE BEFORE launching
                // the real Windows Snipping Tool (ms-screenclip:) so the notch & widgets stay visible!
                lock (state.SyncRoot) { state.Settings.ScreenshotModeBypass = true; }
                ApplyCaptureAffinityToOwnedWindows(state);
                Thread.Sleep(65);
                Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true });
            }
            catch { }
        }

        private static void SaveRegionScreenshot(GlobalAppState state, Rectangle bounds, string prefix)
        {
            // Temporarily freeze glass and clear WDA_EXCLUDEFROMCAPTURE for 1 DWM frame so
            // Ctrl+Alt+S and Region Snip capture the notch, taskbar, and all widgets cleanly!
            bool prevBypass;
            lock (state.SyncRoot)
            {
                prevBypass = state.Settings.ScreenshotModeBypass;
                state.Settings.ScreenshotModeBypass = true;
            }
            ApplyCaptureAffinityToOwnedWindows(state);
            Thread.Sleep(45);

            using var bmp = new Bitmap(bounds.Width, bounds.Height);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                }
            }
            finally
            {
                lock (state.SyncRoot) { state.Settings.ScreenshotModeBypass = prevBypass; }
                ApplyCaptureAffinityToOwnedWindows(state);
            }
            try
            {
                SuppressNextClipboardUpdate(500);
                Clipboard.SetImage(bmp);
            }
            catch { }

            string dir = ConfigManager.GetCapturesDirectory();
            try { Directory.CreateDirectory(dir); } catch { }
            string path = Path.Combine(dir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{ConfigManager.GetTickMs() % 1000}.png");
            bmp.Save(path, ImageFormat.Png);
            long fileSize = 0;
            try { fileSize = new FileInfo(path).Length; } catch { }

            lock (state.SyncRoot)
            {
                if (!state.Settings.KeepCapturesOffShelf && state.ShelfFiles.Count < 12)
                {
                    state.ShelfFiles.Add(new ShelfFileItem
                    {
                        FullPath = path,
                        DisplayName = Path.GetFileName(path),
                        Extension = ".png",
                        FileSize = fileSize,
                        IsImage = true
                    });
                }
                state.ToastPopupType = TopPopupType.Notice;
                state.ToastTitle = $"{prefix} captured";
                state.ToastSubtitle = "Copied to clipboard";
                state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                state.ToastIsReminder = false;
                state.ToastActive = true;
                state.ToastExpireMs = ConfigManager.GetTickMs() + 3800;
            }
        }

        public static void StartScreenRecording(GlobalAppState state)
        {
            if (state == null) return;
            lock (RecLock)
            {
                if (_recThread != null && _recThread.IsAlive) return;
                Screen scr = GetTargetScreen(state);
                Rectangle bounds = scr?.Bounds ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
                int srcW = Math.Max(64, bounds.Width);
                int srcH = Math.Max(64, bounds.Height);
                // Windows inbox H.264 MFT defaults to Level 4.1 (max 1920x1080 / 2048x1088).
                // Preserve exact aspect ratio and cap to 1920x1080 (even dimensions) so 1440p/4K/ultrawide
                // monitors NEVER fail SetInputMediaType and produce 0-byte MP4 files!
                float encScale = MathF.Min(1.0f, MathF.Min(1920.0f / srcW, 1080.0f / srcH));
                int width = Math.Max(64, ((int)MathF.Round(srcW * encScale)) & ~1);
                int height = Math.Max(64, ((int)MathF.Round(srcH * encScale)) & ~1);
                string recDir = ConfigManager.GetCapturesDirectory();
                try { Directory.CreateDirectory(recDir); } catch { }
                string outPath = Path.Combine(recDir, $"Recording_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
                _activeRecPath = outPath;
                _recStopRequested = false;

                lock (state.SyncRoot)
                {
                    state.IsRecordingScreen = true;
                    state.RecordingStartMs = ConfigManager.GetTickMs();
                    state.RecSpring.SetTarget(100.0f, state.Settings.ReduceMotion);
                    _lastSyncedRecording = true;
                }

                _recThread = new Thread(() => RecordScreenLoop(state, bounds.Left, bounds.Top, srcW, srcH, width, height, outPath))
                {
                    IsBackground = true,
                    Name = "OpenPixelScreenRecorder"
                };
                _recThread.SetApartmentState(ApartmentState.MTA);
                _recThread.Start();
            }
        }

        public static void StopScreenRecording(GlobalAppState state)
        {
            Thread toJoin;
            lock (RecLock)
            {
                _recStopRequested = true;
                toJoin = _recThread;
            }
            if (toJoin != null && toJoin.IsAlive && Thread.CurrentThread != toJoin)
            {
                toJoin.Join(4000);
            }
            lock (state.SyncRoot)
            {
                state.IsRecordingScreen = false;
                state.RecSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                _lastSyncedRecording = false;
            }
        }

        private static unsafe void RecordScreenLoop(GlobalAppState state, int srcX, int srcY, int srcW, int srcH, int width, int height, string outPath)
        {
            bool mfStarted = false;
            MediaFoundationInterop.IMFSinkWriter writer = null;
            IntPtr hdcScreen = IntPtr.Zero;
            IntPtr hdcMem = IntPtr.Zero;
            IntPtr hDib = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;
            IntPtr dibBits = IntPtr.Zero;
            long framesWritten = 0;

            static bool TryInitWriter(string path, int w, int h, uint fps, bool enableHw, bool setStride, out MediaFoundationInterop.IMFSinkWriter outWriter, out uint outStreamIdx)
            {
                outWriter = null;
                outStreamIdx = 0;
                MediaFoundationInterop.IMFAttributes attrs = null;
                try
                {
                    if (MediaFoundationInterop.MFCreateAttributes(out attrs, 2) >= 0 && attrs != null)
                    {
                        Guid hwAttr = MediaFoundationInterop.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
                        Guid noThrottle = MediaFoundationInterop.MF_SINK_WRITER_DISABLE_THROTTLING;
                        attrs.SetUINT32(ref hwAttr, enableHw ? 1u : 0u);
                        attrs.SetUINT32(ref noThrottle, 1u);
                    }

                    int hr = MediaFoundationInterop.MFCreateSinkWriterFromURL(path, IntPtr.Zero, attrs, out outWriter);
                    if (hr < 0 || outWriter == null) return false;

                    Guid gMajor = MediaFoundationInterop.MF_MT_MAJOR_TYPE;
                    Guid gSub = MediaFoundationInterop.MF_MT_SUBTYPE;
                    Guid gBitrate = MediaFoundationInterop.MF_MT_AVG_BITRATE;
                    Guid gInterlace = MediaFoundationInterop.MF_MT_INTERLACE_MODE;
                    Guid gFrameSize = MediaFoundationInterop.MF_MT_FRAME_SIZE;
                    Guid gFrameRate = MediaFoundationInterop.MF_MT_FRAME_RATE;
                    Guid gPar = MediaFoundationInterop.MF_MT_PIXEL_ASPECT_RATIO;
                    Guid gStride = MediaFoundationInterop.MF_MT_DEFAULT_STRIDE;

                    Guid majorVideo = MediaFoundationInterop.MFMediaType_Video;
                    Guid h264Sub = MediaFoundationInterop.MFVideoFormat_H264;
                    Guid rgb32Sub = MediaFoundationInterop.MFVideoFormat_RGB32;

                    ulong frameSizeVal = ((ulong)(uint)w << 32) | (uint)h;
                    ulong frameRateVal = ((ulong)fps << 32) | 1u;
                    ulong parVal = (1UL << 32) | 1u;

                    MediaFoundationInterop.MFCreateMediaType(out var outType);
                    outType.SetGUID(ref gMajor, ref majorVideo);
                    outType.SetGUID(ref gSub, ref h264Sub);
                    outType.SetUINT32(ref gBitrate, 8_000_000);
                    outType.SetUINT32(ref gInterlace, 2); // Progressive
                    outType.SetUINT64(ref gFrameSize, frameSizeVal);
                    outType.SetUINT64(ref gFrameRate, frameRateVal);
                    outType.SetUINT64(ref gPar, parVal);

                    hr = outWriter.AddStream(outType, out outStreamIdx);
                    Marshal.ReleaseComObject(outType);
                    if (hr < 0) { Marshal.ReleaseComObject(outWriter); outWriter = null; return false; }

                    MediaFoundationInterop.MFCreateMediaType(out var inType);
                    inType.SetGUID(ref gMajor, ref majorVideo);
                    inType.SetGUID(ref gSub, ref rgb32Sub);
                    inType.SetUINT32(ref gInterlace, 2);
                    inType.SetUINT64(ref gFrameSize, frameSizeVal);
                    inType.SetUINT64(ref gFrameRate, frameRateVal);
                    inType.SetUINT64(ref gPar, parVal);
                    if (setStride) inType.SetUINT32(ref gStride, (uint)(w * 4));

                    hr = outWriter.SetInputMediaType(outStreamIdx, inType, IntPtr.Zero);
                    Marshal.ReleaseComObject(inType);
                    if (hr < 0) { Marshal.ReleaseComObject(outWriter); outWriter = null; return false; }

                    hr = outWriter.BeginWriting();
                    if (hr < 0) { Marshal.ReleaseComObject(outWriter); outWriter = null; return false; }
                    return true;
                }
                catch
                {
                    if (outWriter != null) { try { Marshal.ReleaseComObject(outWriter); } catch { } outWriter = null; }
                    return false;
                }
                finally
                {
                    if (attrs != null) { try { Marshal.ReleaseComObject(attrs); } catch { } }
                }
            }

            try
            {
                int hr = MediaFoundationInterop.MFStartup(MediaFoundationInterop.MF_VERSION, 0);
                if (hr < 0) return;
                mfStarted = true;

                const uint fps = 30;
                // Try Software MFT + RGB32 first (most universally compatible with Color Converter DSP on all GPUs),
                // then Hardware MFT, then default-stride variant if needed — eliminates 0-byte MP4 failures!
                uint streamIndex = 0;
                bool useTopDown = true;
                if (!TryInitWriter(outPath, width, height, fps, enableHw: false, setStride: true, out writer, out streamIndex))
                {
                    if (!TryInitWriter(outPath, width, height, fps, enableHw: true, setStride: true, out writer, out streamIndex))
                    {
                        useTopDown = false;
                        if (!TryInitWriter(outPath, width, height, fps, enableHw: false, setStride: false, out writer, out streamIndex))
                        {
                            // Media Foundation H.264 unavailable on this system: fall back to native Win+Alt+R (Game Bar) and notify user.
                            lock (state.SyncRoot)
                            {
                                state.IsRecordingScreen = false;
                                state.RecSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                                _lastSyncedRecording = false;
                                state.ToastPopupType = TopPopupType.Notice;
                                state.ToastAppName = "Recorder";
                                state.ToastTitle = "Started Windows Game Bar";
                                state.ToastSubtitle = "Using built-in Win+Alt+R recorder";
                                state.ToastAccent = Color.FromArgb(255, 255, 69, 58);
                                state.ToastStartMs = ConfigManager.GetTickMs();
                                state.ToastExpireMs = ConfigManager.GetTickMs() + 3000;
                                state.ToastActive = true;
                            }
                            try
                            {
                                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN
                                Win32Layered.keybd_event(0x12, 0, 0, UIntPtr.Zero); // ALT
                                Win32Layered.keybd_event(0x52, 0, 0, UIntPtr.Zero); // R
                                Win32Layered.keybd_event(0x52, 0, 2, UIntPtr.Zero);
                                Win32Layered.keybd_event(0x12, 0, 2, UIntPtr.Zero);
                                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero);
                            }
                            catch { }
                            RequestUiWake();
                            return;
                        }
                    }
                }

                // 32bpp DIB section (negative height => top-down, positive => bottom-up)
                hdcScreen = Win32Layered.GetDC(IntPtr.Zero);
                hdcMem = Win32Layered.CreateCompatibleDC(hdcScreen);
                var bmi = new Win32Layered.BITMAPINFO
                {
                    bmiHeader = new Win32Layered.BITMAPINFOHEADER
                    {
                        biSize = Marshal.SizeOf<Win32Layered.BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = useTopDown ? -height : height,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0
                    }
                };
                hDib = Win32Layered.CreateDIBSection(hdcMem, ref bmi, 0, out dibBits, IntPtr.Zero, 0);
                if (hDib == IntPtr.Zero || dibBits == IntPtr.Zero) return;
                oldObj = Win32Layered.SelectObject(hdcMem, hDib);

                uint bufLen = (uint)(width * height * 4);
                long frameDurationHns = 10_000_000L / fps;
                long rtStart = 0;
                var sw = Stopwatch.StartNew();
                long frameIndex = 0;

                while (!_recStopRequested)
                {
                    Win32Layered.StretchBlt(hdcMem, 0, 0, width, height, hdcScreen, srcX, srcY, srcW, srcH, 0x00CC0020 /* SRCCOPY */);

                    if (MediaFoundationInterop.MFCreateMemoryBuffer(bufLen, out var mfBuf) >= 0 && mfBuf != null)
                    {
                        try
                        {
                            if (mfBuf.Lock(out IntPtr dstPtr, out _, out _) >= 0)
                            {
                                try
                                {
                                    System.Buffer.MemoryCopy((void*)dibBits, (void*)dstPtr, bufLen, bufLen);
                                }
                                finally { mfBuf.Unlock(); }
                                mfBuf.SetCurrentLength(bufLen);

                                if (MediaFoundationInterop.MFCreateSample(out var sample) >= 0 && sample != null)
                                {
                                    try
                                    {
                                        sample.AddBuffer(mfBuf);
                                        sample.SetSampleTime(rtStart);
                                        sample.SetSampleDuration(frameDurationHns);
                                        if (writer.WriteSample(streamIndex, sample) >= 0)
                                            framesWritten++;
                                    }
                                    finally { Marshal.ReleaseComObject(sample); }
                                }
                            }
                        }
                        finally { Marshal.ReleaseComObject(mfBuf); }
                    }

                    rtStart += frameDurationHns;
                    frameIndex++;
                    long targetMs = (frameIndex * 1000L) / fps;
                    int sleepMs = (int)(targetMs - sw.ElapsedMilliseconds);
                    if (sleepMs > 1) Thread.Sleep(sleepMs);
                }

                if (framesWritten > 0)
                    writer.DoFinalize();
            }
            catch { }
            finally
            {
                if (oldObj != IntPtr.Zero && hdcMem != IntPtr.Zero) Win32Layered.SelectObject(hdcMem, oldObj);
                if (hDib != IntPtr.Zero) Win32Layered.DeleteObject(hDib);
                if (hdcMem != IntPtr.Zero) Win32Layered.DeleteDC(hdcMem);
                if (hdcScreen != IntPtr.Zero) Win32Layered.ReleaseDC(IntPtr.Zero, hdcScreen);
                if (writer != null) { try { Marshal.ReleaseComObject(writer); } catch { } }
                if (mfStarted) { try { MediaFoundationInterop.MFShutdown(); } catch { } }

                lock (state.SyncRoot)
                {
                    state.IsRecordingScreen = false;
                    state.RecSpring.SetTarget(0.0f, state.Settings.ReduceMotion);
                    _lastSyncedRecording = false;
                }

                if (File.Exists(outPath))
                {
                    long fsize = 0;
                    try { fsize = new FileInfo(outPath).Length; } catch { }
                    if (fsize == 0 || framesWritten == 0)
                    {
                        try { File.Delete(outPath); } catch { }
                    }
                    else if (fsize > 0)
                    {
                        lock (state.SyncRoot)
                        {
                            if (!state.Settings.KeepCapturesOffShelf && state.ShelfFiles.Count < 12)
                            {
                                state.ShelfFiles.Add(new ShelfFileItem
                                {
                                    FullPath = outPath,
                                    DisplayName = Path.GetFileName(outPath),
                                    Extension = ".mp4",
                                    FileSize = fsize,
                                    IsImage = false
                                });
                            }
                            state.ToastPopupType = TopPopupType.Notice;
                            state.ToastTitle = "Recording saved";
                            state.ToastSubtitle = Path.GetFileName(outPath);
                            state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                            state.ToastIsReminder = false;
                            state.ToastActive = true;
                            state.ToastExpireMs = ConfigManager.GetTickMs() + 3800;
                        }
                    }
                }
            }
        }

        public static void SaveDiagnosticReportToDesktop(GlobalAppState state)
        {
            try
            {
                string logPath = ConfigManager.GetDiagnosticLogPath();
                string report = $"OpenPixel {AutoUpdater.CurrentVersion} Diagnostic Report\nGenerated: {DateTime.Now:O}\n" +
                                $"OS: {Environment.OSVersion}\nTheme: {state.Settings.Theme}\n" +
                                $"Blur: {state.Settings.GlassBlurRadius}px\nDrawWithProcessor: {state.Settings.DrawWithProcessor}\n" +
                                $"GPU Available: {state.Telemetry.GpuPercentAvailable} ({state.Telemetry.GpuPercent:F1}%)\n" +
                                $"FPS Available: {state.Telemetry.FpsAvailable} ({state.Telemetry.Fps:F1})\n" +
                                $"Brightness Supported: {state.BrightnessSupported} ({state.MonitorBrightness:F0}%)\n";
                File.WriteAllText(logPath, report);
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrEmpty(desktop))
                {
                    File.WriteAllText(Path.Combine(desktop, "OpenPixel-Report.txt"), report);
                }
            }
            catch { }
        }

        // Translucent interactive region snipping overlay
        private sealed class RegionSnipOverlayForm : Form
        {
            private Point _dragStart;
            private Point _dragCurrent;
            private bool _dragging;
            public Rectangle SelectedScreenRect { get; private set; }

            public RegionSnipOverlayForm(Rectangle monitorBounds)
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                Bounds = monitorBounds;
                TopMost = true;
                ShowInTaskbar = false;
                DoubleBuffered = true;
                BackColor = Color.Black;
                Opacity = 0.28;
                Cursor = Cursors.Cross;
                KeyPreview = true;
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    DialogResult = DialogResult.Cancel;
                    Close();
                }
                base.OnKeyDown(e);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right)
                {
                    DialogResult = DialogResult.Cancel;
                    Close();
                    return;
                }
                if (e.Button == MouseButtons.Left)
                {
                    _dragging = true;
                    _dragStart = e.Location;
                    _dragCurrent = e.Location;
                    Invalidate();
                }
                base.OnMouseDown(e);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                if (_dragging)
                {
                    _dragCurrent = e.Location;
                    Invalidate();
                }
                base.OnMouseMove(e);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                if (_dragging && e.Button == MouseButtons.Left)
                {
                    _dragging = false;
                    var rc = GetLocalRect();
                    SelectedScreenRect = new Rectangle(Bounds.Left + rc.Left, Bounds.Top + rc.Top, rc.Width, rc.Height);
                    DialogResult = rc.Width >= 4 && rc.Height >= 4 ? DialogResult.OK : DialogResult.Cancel;
                    Close();
                }
                base.OnMouseUp(e);
            }

            private Rectangle GetLocalRect()
            {
                int x = Math.Min(_dragStart.X, _dragCurrent.X);
                int y = Math.Min(_dragStart.Y, _dragCurrent.Y);
                int w = Math.Abs(_dragCurrent.X - _dragStart.X);
                int h = Math.Abs(_dragCurrent.Y - _dragStart.Y);
                return new Rectangle(x, y, w, h);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (_dragging)
                {
                    var rc = GetLocalRect();
                    using var fill = new SolidBrush(Color.FromArgb(65, 255, 255, 255));
                    using var pen = new Pen(Color.White, 2.0f);
                    e.Graphics.FillRectangle(fill, rc);
                    e.Graphics.DrawRectangle(pen, rc);
                }
            }
        }

        // Native P/Invokes
        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }
        private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Win32Layered.POINT pt, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
        [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);
        [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);
        [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);
        [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);
        [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        // PDH P/Invokes
        private const uint PDH_FMT_DOUBLE = 0x00000200;

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE
        {
            public uint CStatus;
            private uint _pad;
            public double doubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE_ITEM_DOUBLE
        {
            public IntPtr szName;
            public PDH_FMT_COUNTERVALUE FmtValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string szDataSource, IntPtr dwUserData, out IntPtr phQuery);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);
        [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr hQuery);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);
        [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr hQuery);

        // DWM Timing Info
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct UNSIGNED_RATIO { public uint uiNumerator; public uint uiDenominator; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct DWM_TIMING_INFO
        {
            public int cbSize;
            public UNSIGNED_RATIO rateRefresh;
            public ulong qpcRefreshPeriod;
            public UNSIGNED_RATIO rateCompose;
            public ulong qpcVBlank;
            public ulong cRefresh;
            public uint cDXRefresh;
            public ulong qpcCompose;
            public ulong cFrame;
            public uint cDXPresent;
            public ulong cRefreshFrame;
            public ulong cFrameSubmitted;
            public uint cDXPresentSubmitted;
            public ulong cFrameConfirmed;
            public uint cDXPresentConfirmed;
            public ulong cRefreshConfirmed;
            public uint cDXRefreshConfirmed;
            public ulong cFramesLate;
            public uint cFramesOutstanding;
            public ulong cFrameDisplayed;
            public ulong qpcFrameDisplayed;
            public ulong cRefreshFrameDisplayed;
            public ulong cFrameComplete;
            public ulong qpcFrameComplete;
            public ulong cFramePending;
            public ulong qpcFramePending;
            public ulong cFramesDisplayed;
            public ulong cFramesComplete;
            public ulong cFramesPending;
            public ulong cFramesAvailable;
            public ulong cFramesDropped;
            public ulong cFramesMissed;
            public ulong cRefreshNextDisplayed;
            public ulong cRefreshNextPresented;
            public ulong cRefreshesDisplayed;
            public ulong cRefreshesPresented;
            public ulong cRefreshStarted;
            public ulong cPixelsReceived;
            public ulong cPixelsDrawn;
            public ulong cBuffersEmpty;
        }
        [DllImport("dwmapi.dll")] private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DWM_TIMING_INFO pTimingInfo);

        // Display-present FPS (D3DKMT per-process VidPn source statistics)
        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public LUID AdapterLuid;
            public uint Flags;
        }

        private delegate int EnumAdapters1Delegate(IntPtr self, uint index, out IntPtr adapter);
        private delegate int GetDesc1Delegate(IntPtr self, IntPtr desc);
        private delegate uint ReleaseDelegate(IntPtr self);

        [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryStatistics([In, Out] byte[] data);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

        // Power & Quiet Hours WNF
        [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid EffectiveOverlayPolicyGuid);
        [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid OverlayPolicyGuid);
        [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);
        [DllImport("ntdll.dll")] private static extern int RtlPublishWnfStateData(ulong StateName, IntPtr TypeId, ref int Buffer, int Length, IntPtr ExplicitScope);
    }

    // ========================================================================
    // Direct CoreAudio COM Interop (Callbacks, NotificationClient, Meter, Multi-Mic)
    // ========================================================================
    internal static class CoreAudioInterop
    {
        private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
        private static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
        private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        private static readonly Guid SelfEventContextGuid = new("D3487E2A-91B5-4C94-9022-8F03A864415A");

        private static PROPERTYKEY PKEY_AudioEndpoint_FormFactor = new() { fmtid = new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), pid = 0 };
        private static PROPERTYKEY PKEY_Device_FriendlyName = new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };

        private static readonly object AudioLock = new();
        private static IMMDeviceEnumerator _enumerator;
        private static NotificationClient _notifClient;
        private static IAudioEndpointVolume _boundRenderVol;
        private static VolumeCallback _volumeCallback;
        private static IAudioMeterInformation _captureMeter;
        private static IAudioMeterInformation _renderMeter;
        private static GlobalAppState _boundState;
        private static Action _wakeUi;
        private static long _lastRenderSwitchMs = 0;

        public static bool HasActiveVolumeCallback => _volumeCallback != null && _boundRenderVol != null;
        public static bool IsInDeviceSwitchGuard() => (ConfigManager.GetTickMs() - _lastRenderSwitchMs) < 900;

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPERTYKEY { public Guid fmtid; public uint pid; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr p1;
            public IntPtr p2;
        }

        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pvar);

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIO_VOLUME_NOTIFICATION_DATA
        {
            public Guid guidEventContext;
            [MarshalAs(UnmanagedType.Bool)] public bool bMuted;
            public float fMasterVolume;
            public uint nChannels;
            public float afChannelVolumes0;
        }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint pcDevices);
            [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out uint pdwState);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolumeCallback
        {
            [PreserveSig] int OnNotify(IntPtr pNotifyData);
        }

        [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMNotificationClient
        {
            [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);
            [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
            [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
            [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
            [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float pfPeak);
            [PreserveSig] int GetMeteringChannelCount(out uint pnChannels);
            [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, IntPtr afPeakValues);
            [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr SessionControl);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr AudioSessionGuid, uint StreamFlags, out ISimpleAudioVolume AudioVolume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
            [PreserveSig] int RegisterSessionNotification(IntPtr SessionNotification);
            [PreserveSig] int UnregisterSessionNotification(IntPtr SessionNotification);
            [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionID, IntPtr duckNotification);
            [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int SessionCount);
            [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl2 Session);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int pRetVal);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            [PreserveSig] int GetGroupingParam(out Guid pRetVal);
            [PreserveSig] int SetGroupingParam(ref Guid Override, ref Guid EventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr NewNotifications);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr NewNotifications);
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            [PreserveSig] int GetProcessId(out uint pRetVal);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float fLevel, ref Guid EventContext);
            [PreserveSig] int GetMasterVolume(out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [ComVisible(true)]
        private sealed class VolumeCallback : IAudioEndpointVolumeCallback
        {
            public int OnNotify(IntPtr pNotifyData)
            {
                if (pNotifyData == IntPtr.Zero) return 0;
                try
                {
                    var data = Marshal.PtrToStructure<AUDIO_VOLUME_NOTIFICATION_DATA>(pNotifyData);
                    var st = _boundState;
                    if (st == null) return 0;

                    float newVolPct = MathF.Round(Math.Clamp(data.fMasterVolume, 0.0f, 1.0f) * 100.0f);
                    bool muted = data.bMuted;
                    bool selfInitiated = data.guidEventContext == SelfEventContextGuid;
                    bool inSwitchGuard = IsInDeviceSwitchGuard();

                    bool wake = false;
                    lock (st.SyncRoot)
                    {
                        bool changed = MathF.Abs(newVolPct - st.MasterVolume) >= 1.0f || muted != st.MasterOutputMuted;
                        st.MasterVolume = newVolPct;
                        st.MasterOutputMuted = muted;

                        if (!selfInitiated && !inSwitchGuard && st.AudioBaselineInitialized && changed && !st.IslandOpen)
                        {
                            WindowsSystemHooks.ShowVolumeToastLocked(st, newVolPct, muted);
                            wake = true;
                        }
                    }
                    if (wake) _wakeUi?.Invoke();
                }
                catch { }
                return 0;
            }
        }

        [ComVisible(true)]
        private sealed class NotificationClient : IMMNotificationClient
        {
            public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
            {
                if (dwNewState == 1 /* DEVICE_STATE_ACTIVE */) ReapplyMicMuteIfNeeded();
                return 0;
            }

            public int OnDeviceAdded(string pwstrDeviceId)
            {
                System.Threading.ThreadPool.QueueUserWorkItem(_ => ReapplyMicMuteIfNeeded());
                return 0;
            }

            public int OnDeviceRemoved(string pwstrDeviceId) => 0;

            public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
            {
                // CoreAudio callbacks must NEVER block, acquire AudioLock, or release MMDevice objects inline
                // (doing so deadlocks the UI thread when switching Bluetooth off). Queue async work and return at once.
                var st = _boundState;
                if (st == null) return 0;
                if (flow == 0 && role == 1) // eRender, eMultimedia
                {
                    _lastRenderSwitchMs = ConfigManager.GetTickMs();
                    string devId = pwstrDefaultDeviceId ?? "";
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            lock (st.SyncRoot) st.ActiveAudioRenderDeviceId = devId;
                            RebindRenderCallback();
                            WindowsSystemHooks.SyncSystemAudioState(st, allowPopup: false);
                        }
                        catch { }
                    });
                }
                else if (flow == 1) // eCapture
                {
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            RebindCaptureMeter();
                            ReapplyMicMuteIfNeeded();
                        }
                        catch { }
                    });
                }
                return 0;
            }

            public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;

            private static void ReapplyMicMuteIfNeeded()
            {
                var st = _boundState;
                if (st == null) return;
                bool muted;
                lock (st.SyncRoot) muted = st.GlobalMicMuted;
                if (muted)
                {
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { TrySetAllCaptureEndpointsMute(true); } catch { }
                    });
                }
            }
        }

        public static void EnsureRegistered(GlobalAppState state, Action wakeUi)
        {
            lock (AudioLock)
            {
                _boundState = state;
                _wakeUi = wakeUi;
                try
                {
                    if (_enumerator == null)
                    {
                        Type t = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                        if (t != null) _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(t);
                    }
                    if (_enumerator != null && _notifClient == null)
                    {
                        _notifClient = new NotificationClient();
                        _enumerator.RegisterEndpointNotificationCallback(_notifClient);
                    }
                    RebindRenderCallbackLocked();
                    RebindCaptureMeterLocked();
                }
                catch { }
            }
        }

        public static void Shutdown()
        {
            lock (AudioLock)
            {
                try
                {
                    if (_boundRenderVol != null && _volumeCallback != null)
                        _boundRenderVol.UnregisterControlChangeNotify(_volumeCallback);
                }
                catch { }
                try
                {
                    if (_enumerator != null && _notifClient != null)
                        _enumerator.UnregisterEndpointNotificationCallback(_notifClient);
                }
                catch { }
                if (_boundRenderVol != null) { try { Marshal.ReleaseComObject(_boundRenderVol); } catch { } _boundRenderVol = null; }
                if (_captureMeter != null) { try { Marshal.ReleaseComObject(_captureMeter); } catch { } _captureMeter = null; }
                if (_enumerator != null) { try { Marshal.ReleaseComObject(_enumerator); } catch { } _enumerator = null; }
                _volumeCallback = null;
                _notifClient = null;
            }
        }

        private static void RebindRenderCallback()
        {
            lock (AudioLock) RebindRenderCallbackLocked();
        }

        private static void RebindRenderCallbackLocked()
        {
            try
            {
                if (_boundRenderVol != null && _volumeCallback != null)
                {
                    try { _boundRenderVol.UnregisterControlChangeNotify(_volumeCallback); } catch { }
                    try { Marshal.ReleaseComObject(_boundRenderVol); } catch { }
                    _boundRenderVol = null;
                }
                if (_enumerator == null) return;
                if (_enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice dev) == 0 && dev != null)
                {
                    try
                    {
                        Guid iid = IID_IAudioEndpointVolume;
                        if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                        {
                            _volumeCallback ??= new VolumeCallback();
                            if (epVol.RegisterControlChangeNotify(_volumeCallback) == 0)
                                _boundRenderVol = epVol;
                            else
                                Marshal.ReleaseComObject(epVol);
                        }
                        if (_renderMeter != null)
                        {
                            try { Marshal.ReleaseComObject(_renderMeter); } catch { }
                            _renderMeter = null;
                        }
                        Guid meterIid = IID_IAudioMeterInformation;
                        if (dev.Activate(ref meterIid, 23, IntPtr.Zero, out object mObj) == 0 && mObj is IAudioMeterInformation rMeter)
                        {
                            _renderMeter = rMeter;
                        }
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            catch { }
        }

        private static void RebindCaptureMeter()
        {
            lock (AudioLock) RebindCaptureMeterLocked();
        }

        private static void RebindCaptureMeterLocked()
        {
            try
            {
                if (_captureMeter != null)
                {
                    try { Marshal.ReleaseComObject(_captureMeter); } catch { }
                    _captureMeter = null;
                }
                if (_enumerator == null) return;
                if (_enumerator.GetDefaultAudioEndpoint(1, 2, out IMMDevice dev) == 0 && dev != null)
                {
                    try
                    {
                        Guid iid = IID_IAudioMeterInformation;
                        if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioMeterInformation meter)
                            _captureMeter = meter;
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            catch { }
        }

        public static float TryGetCapturePeakLevel()
        {
            if (!System.Threading.Monitor.TryEnter(AudioLock)) return 0.0f;
            try
            {
                try
                {
                    if (_captureMeter == null) RebindCaptureMeterLocked();
                    if (_captureMeter != null && _captureMeter.GetPeakValue(out float peak) == 0)
                        return Math.Clamp(peak, 0.0f, 1.0f);
                }
                catch { _captureMeter = null; }
            }
            finally { System.Threading.Monitor.Exit(AudioLock); }
            return 0.0f;
        }

        public static float TryGetRenderPeakLevel()
        {
            if (!System.Threading.Monitor.TryEnter(AudioLock)) return 0.0f;
            try
            {
                try
                {
                    if (_renderMeter == null)
                    {
                        _enumerator ??= GetOrCreateEnumerator();
                        if (_enumerator != null && _enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice dev) == 0 && dev != null)
                        {
                            try
                            {
                                Guid meterIid = IID_IAudioMeterInformation;
                                if (dev.Activate(ref meterIid, 23, IntPtr.Zero, out object mObj) == 0 && mObj is IAudioMeterInformation rMeter)
                                    _renderMeter = rMeter;
                            }
                            finally { Marshal.ReleaseComObject(dev); }
                        }
                    }
                    if (_renderMeter != null && _renderMeter.GetPeakValue(out float peak) == 0)
                        return Math.Clamp(peak, 0.0f, 1.0f);
                }
                catch { _renderMeter = null; }
            }
            finally { System.Threading.Monitor.Exit(AudioLock); }
            return 0.0f;
        }

        private static IMMDeviceEnumerator GetOrCreateEnumerator()
        {
            if (_enumerator != null) return _enumerator;
            Type t = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            return t != null ? (IMMDeviceEnumerator)Activator.CreateInstance(t) : null;
        }

        /// <summary>
        /// Checks BOTH default Console (0) and Communications (2) capture endpoints.
        /// Reports muted ONLY when every checked default capture endpoint is muted —
        /// preventing false "Muted" badges when an unused webcam/virtual mic is muted
        /// while the user's active microphone is live.
        /// </summary>
        public static bool TryGetEffectiveMicMuted(out bool muted)
        {
            muted = false;
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return false;

                bool foundAny = false;
                bool anyUnmuted = false;
                int[] roles = { 0, 2 }; // eConsole (Default Device) & eCommunications (Default Comm Device)
                foreach (int role in roles)
                {
                    if (enumerator.GetDefaultAudioEndpoint(1, role, out IMMDevice dev) == 0 && dev != null)
                    {
                        try
                        {
                            Guid iid = IID_IAudioEndpointVolume;
                            if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                            {
                                try
                                {
                                    epVol.GetMute(out bool epMuted);
                                    foundAny = true;
                                    if (!epMuted) anyUnmuted = true;
                                }
                                finally { Marshal.ReleaseComObject(epVol); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(dev); }
                    }
                }
                if (!foundAny) return false;
                muted = !anyUnmuted;
                return true;
            }
            catch { return false; }
        }

        public static bool TryGetDefaultEndpointState(bool isCapture, out string deviceId, out float scalar, out bool muted)
        {
            deviceId = "";
            scalar = 0.5f;
            muted = false;
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return false;

                int flow = isCapture ? 1 : 0; // eCapture = 1, eRender = 0
                int role = isCapture ? 2 : 1; // eCommunications = 2, eMultimedia = 1
                if (enumerator.GetDefaultAudioEndpoint(flow, role, out IMMDevice dev) == 0 && dev != null)
                {
                    try
                    {
                        dev.GetId(out deviceId);
                        Guid iid = IID_IAudioEndpointVolume;
                        if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                        {
                            try
                            {
                                epVol.GetMasterVolumeLevelScalar(out scalar);
                                epVol.GetMute(out muted);
                                return true;
                            }
                            finally { Marshal.ReleaseComObject(epVol); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            catch { }
            return false;
        }

        public static bool TrySetDefaultEndpointVolume(bool isCapture, float scalar01, bool unmuteIfPositive)
        {
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return false;

                int flow = isCapture ? 1 : 0;
                if (enumerator.GetDefaultAudioEndpoint(flow, 1, out IMMDevice dev) == 0 && dev != null)
                {
                    try
                    {
                        Guid iid = IID_IAudioEndpointVolume;
                        if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                        {
                            try
                            {
                                Guid ctx = SelfEventContextGuid;
                                epVol.SetMasterVolumeLevelScalar(Math.Clamp(scalar01, 0.0f, 1.0f), ref ctx);
                                if (unmuteIfPositive) epVol.SetMute(false, ref ctx);
                                return true;
                            }
                            finally { Marshal.ReleaseComObject(epVol); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
            }
            catch { }
            return false;
        }

        private static bool IsMixerOrLoopbackEndpoint(IMMDevice dev)
        {
            try
            {
                if (dev.OpenPropertyStore(0 /* STGM_READ */, out IPropertyStore props) == 0 && props != null)
                {
                    try
                    {
                        var pvName = new PROPVARIANT();
                        try
                        {
                            if (props.GetValue(ref PKEY_Device_FriendlyName, out pvName) == 0 && pvName.vt == 31 && pvName.p1 != IntPtr.Zero)
                            {
                                string name = Marshal.PtrToStringUni(pvName.p1) ?? "";
                                if (name.Contains("Stereo Mix", StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains("What U Hear", StringComparison.OrdinalIgnoreCase) ||
                                    name.Contains("Wave Out", StringComparison.OrdinalIgnoreCase))
                                {
                                    return true;
                                }
                            }
                        }
                        finally { PropVariantClear(ref pvName); }

                        var pvForm = new PROPVARIANT();
                        try
                        {
                            if (props.GetValue(ref PKEY_AudioEndpoint_FormFactor, out pvForm) == 0 && pvForm.vt == 19)
                            {
                                uint ff = (uint)pvForm.p1.ToInt64();
                                // DigitalAudioDisplayDevice=9, Spdif=7 — skip non-mic render/loopback capture jacks
                                if (ff == 7 || ff == 9) return true;
                            }
                        }
                        finally { PropVariantClear(ref pvForm); }
                    }
                    finally { Marshal.ReleaseComObject(props); }
                }
            }
            catch { }
            return false;
        }

        public static bool TrySetAllCaptureEndpointsMute(bool mute)
        {
            bool anyOk = false;
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return false;
                Guid ctx = SelfEventContextGuid;

                if (enumerator.EnumAudioEndpoints(1 /* eCapture */, 1 /* DEVICE_STATE_ACTIVE */, out IMMDeviceCollection col) == 0 && col != null)
                {
                    try
                    {
                        if (col.GetCount(out uint count) == 0)
                        {
                            for (uint i = 0; i < count; ++i)
                            {
                                try
                                {
                                    if (col.Item(i, out IMMDevice dev) == 0 && dev != null)
                                    {
                                        try
                                        {
                                            if (IsMixerOrLoopbackEndpoint(dev)) continue;
                                            Guid iid = IID_IAudioEndpointVolume;
                                            if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                                            {
                                                try
                                                {
                                                    if (epVol.SetMute(mute, ref ctx) == 0) anyOk = true;
                                                }
                                                finally { Marshal.ReleaseComObject(epVol); }
                                            }
                                        }
                                        finally { Marshal.ReleaseComObject(dev); }
                                    }
                                }
                                catch (COMException) { }
                                catch { }
                            }
                        }
                    }
                    finally { Marshal.ReleaseComObject(col); }
                }

                // Fallback on default capture roles if collection was empty
                if (!anyOk)
                {
                    for (int role = 0; role <= 2; ++role)
                    {
                        try
                        {
                            if (enumerator.GetDefaultAudioEndpoint(1, role, out IMMDevice dev) == 0 && dev != null)
                            {
                                try
                                {
                                    Guid iid = IID_IAudioEndpointVolume;
                                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                                    {
                                        try { if (epVol.SetMute(mute, ref ctx) == 0) anyOk = true; }
                                        finally { Marshal.ReleaseComObject(epVol); }
                                    }
                                }
                                finally { Marshal.ReleaseComObject(dev); }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return anyOk;
        }

        public static bool TrySetDefaultEndpointMute(bool isCapture, bool mute)
        {
            if (isCapture) return TrySetAllCaptureEndpointsMute(mute);
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return false;
                Guid ctx = SelfEventContextGuid;
                bool ok = false;
                for (int role = 0; role <= 2; ++role)
                {
                    if (enumerator.GetDefaultAudioEndpoint(0, role, out IMMDevice dev) == 0 && dev != null)
                    {
                        try
                        {
                            Guid iid = IID_IAudioEndpointVolume;
                            if (dev.Activate(ref iid, 23, IntPtr.Zero, out object obj) == 0 && obj is IAudioEndpointVolume epVol)
                            {
                                try { if (epVol.SetMute(mute, ref ctx) == 0) ok = true; }
                                finally { Marshal.ReleaseComObject(epVol); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(dev); }
                    }
                }
                return ok;
            }
            catch { return false; }
        }

        public static string TryGetActiveCaptureAppName(GlobalAppState state)
        {
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return "";
                string fallbackApp = "";
                string obsFallback = "";
                int[] roles = { 2, 1, 0 }; // eCommunications, eMultimedia, eConsole
                foreach (int role in roles)
                {
                    if (enumerator.GetDefaultAudioEndpoint(1 /* eCapture */, role, out IMMDevice dev) != 0 || dev == null)
                        continue;
                    try
                    {
                        Guid smIid = IID_IAudioSessionManager2;
                        if (dev.Activate(ref smIid, 23, IntPtr.Zero, out object smObj) != 0 || smObj is not IAudioSessionManager2 mgr)
                            continue;
                        try
                        {
                            if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator sEnum) != 0 || sEnum == null)
                                continue;
                            try
                            {
                                sEnum.GetCount(out int count);
                                for (int i = 0; i < count; ++i)
                                {
                                    if (sEnum.GetSession(i, out IAudioSessionControl2 ctrl) != 0 || ctrl == null) continue;
                                    try
                                    {
                                        if (ctrl.GetState(out int st) != 0 || st != 1 /* Active */) continue;
                                        if (ctrl.GetProcessId(out uint pid) != 0 || pid == 0) continue;
                                        if (pid == (uint)Environment.ProcessId) continue;
                                        try
                                        {
                                            using var p = Process.GetProcessById((int)pid);
                                            string pName = p.ProcessName;
                                            if (string.IsNullOrWhiteSpace(pName)) continue;
                                            string exe = pName + ".exe";
                                            if (WindowsSystemHooks.IsSensorAppIgnored(state, exe)) continue;
                                            string friendly = WindowsSystemHooks.FormatFriendlyAppName(pName, (int)pid);
                                            if (WindowsSystemHooks.IsDiscordMicApp(friendly))
                                                return friendly; // Discord always wins over background OBS sessions!
                                            bool isObs = pName.Equals("obs64", StringComparison.OrdinalIgnoreCase) ||
                                                         pName.Equals("obs32", StringComparison.OrdinalIgnoreCase) ||
                                                         friendly.Equals("OBS Studio", StringComparison.OrdinalIgnoreCase);
                                            if (isObs)
                                            {
                                                if (string.IsNullOrEmpty(obsFallback)) obsFallback = friendly;
                                            }
                                            else if (string.IsNullOrEmpty(fallbackApp))
                                            {
                                                fallbackApp = friendly;
                                            }
                                        }
                                        catch { }
                                    }
                                    finally { Marshal.ReleaseComObject(ctrl); }
                                }
                            }
                            finally { Marshal.ReleaseComObject(sEnum); }
                        }
                        finally { Marshal.ReleaseComObject(mgr); }
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
                if (state != null && state.Discord.InVoice) return "Discord";
                if (!string.IsNullOrEmpty(fallbackApp)) return fallbackApp;
                return obsFallback;
            }
            catch { }
            return "";
        }

        public static List<AppAudioSession> GetRenderAppAudioSessions()
        {
            var result = new List<AppAudioSession>();
            var seenByProc = new Dictionary<string, AppAudioSession>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return result;
                if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out IMMDevice dev) != 0 || dev == null)
                    return result;
                try
                {
                    Guid smIid = IID_IAudioSessionManager2;
                    if (dev.Activate(ref smIid, 23, IntPtr.Zero, out object smObj) != 0 || smObj is not IAudioSessionManager2 mgr)
                        return result;
                    try
                    {
                        if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator sEnum) != 0 || sEnum == null)
                            return result;
                        try
                        {
                            sEnum.GetCount(out int count);
                            for (int i = 0; i < count; ++i)
                            {
                                if (sEnum.GetSession(i, out IAudioSessionControl2 ctrl) != 0 || ctrl == null) continue;
                                try
                                {
                                    if (ctrl.IsSystemSoundsSession() == 0) continue; // S_OK means system sounds
                                    if (ctrl.GetState(out int st) != 0 || st == 2 /* Expired */) continue;
                                    if (ctrl.GetProcessId(out uint pid) != 0 || pid == 0) continue;

                                    string procName = "";
                                    try
                                    {
                                        using var p = Process.GetProcessById((int)pid);
                                        procName = p.ProcessName;
                                    }
                                    catch { continue; }
                                    if (string.IsNullOrWhiteSpace(procName)) continue;

                                    float vol = 1.0f;
                                    bool muted = false;
                                    if (ctrl is ISimpleAudioVolume sav)
                                    {
                                        sav.GetMasterVolume(out vol);
                                        sav.GetMute(out muted);
                                    }

                                    string display = WindowsSystemHooks.FormatFriendlyAppName(procName, (int)pid);
                                    if (seenByProc.TryGetValue(procName, out var existing))
                                    {
                                        // Prefer active session's values if duplicate process has multiple audio streams
                                        if (st == 1)
                                        {
                                            existing.Volume01 = Math.Clamp(vol, 0.0f, 1.0f);
                                            existing.Muted = muted;
                                            existing.DisplayName = display;
                                        }
                                    }
                                    else
                                    {
                                        var item = new AppAudioSession
                                        {
                                            ProcessId = (int)pid,
                                            ProcessName = procName,
                                            DisplayName = display,
                                            Volume01 = Math.Clamp(vol, 0.0f, 1.0f),
                                            Muted = muted
                                        };
                                        seenByProc[procName] = item;
                                        result.Add(item);
                                    }
                                }
                                finally { Marshal.ReleaseComObject(ctrl); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(sEnum); }
                    }
                    finally { Marshal.ReleaseComObject(mgr); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            catch { }
            return result;
        }

        public static void SetAppVolume(int pid, string processName, float volume01)
        {
            float clamped = Math.Clamp(volume01, 0.0f, 1.0f);
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return;
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice dev) != 0 || dev == null) return;
                try
                {
                    Guid smIid = IID_IAudioSessionManager2;
                    if (dev.Activate(ref smIid, 23, IntPtr.Zero, out object smObj) != 0 || smObj is not IAudioSessionManager2 mgr) return;
                    try
                    {
                        if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator sEnum) != 0 || sEnum == null) return;
                        try
                        {
                            Guid ctx = SelfEventContextGuid;
                            sEnum.GetCount(out int count);
                            for (int i = 0; i < count; ++i)
                            {
                                if (sEnum.GetSession(i, out IAudioSessionControl2 ctrl) != 0 || ctrl == null) continue;
                                try
                                {
                                    if (ctrl.GetProcessId(out uint spid) != 0 || spid == 0) continue;
                                    bool match = pid > 0 && (int)spid == pid;
                                    if (!match && !string.IsNullOrEmpty(processName))
                                    {
                                        try
                                        {
                                            using var p = Process.GetProcessById((int)spid);
                                            match = string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase);
                                        }
                                        catch { }
                                    }
                                    if (match && ctrl is ISimpleAudioVolume sav)
                                    {
                                        sav.SetMasterVolume(clamped, ref ctx);
                                        if (clamped > 0.01f) sav.SetMute(false, ref ctx);
                                    }
                                }
                                finally { Marshal.ReleaseComObject(ctrl); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(sEnum); }
                    }
                    finally { Marshal.ReleaseComObject(mgr); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            catch { }
        }

        public static bool ToggleAppMute(int pid, string processName)
        {
            bool targetMute = true;
            bool determined = false;
            try
            {
                var enumerator = GetOrCreateEnumerator();
                if (enumerator == null) return false;
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice dev) != 0 || dev == null) return false;
                try
                {
                    Guid smIid = IID_IAudioSessionManager2;
                    if (dev.Activate(ref smIid, 23, IntPtr.Zero, out object smObj) != 0 || smObj is not IAudioSessionManager2 mgr) return false;
                    try
                    {
                        if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator sEnum) != 0 || sEnum == null) return false;
                        try
                        {
                            Guid ctx = SelfEventContextGuid;
                            sEnum.GetCount(out int count);
                            for (int i = 0; i < count; ++i)
                            {
                                if (sEnum.GetSession(i, out IAudioSessionControl2 ctrl) != 0 || ctrl == null) continue;
                                try
                                {
                                    if (ctrl.GetProcessId(out uint spid) != 0 || spid == 0) continue;
                                    bool match = pid > 0 && (int)spid == pid;
                                    if (!match && !string.IsNullOrEmpty(processName))
                                    {
                                        try
                                        {
                                            using var p = Process.GetProcessById((int)spid);
                                            match = string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase);
                                        }
                                        catch { }
                                    }
                                    if (match && ctrl is ISimpleAudioVolume sav)
                                    {
                                        if (!determined)
                                        {
                                            sav.GetMute(out bool curMute);
                                            targetMute = !curMute;
                                            determined = true;
                                        }
                                        sav.SetMute(targetMute, ref ctx);
                                    }
                                }
                                finally { Marshal.ReleaseComObject(ctrl); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(sEnum); }
                    }
                    finally { Marshal.ReleaseComObject(mgr); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            catch { }
            return determined && targetMute;
        }
    }

    // ========================================================================
    // Windows Media Foundation H.264 MP4 SinkWriter Interop
    // ========================================================================
    internal static class MediaFoundationInterop
    {
        public const uint MF_VERSION = 0x00020070;

        public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-feef521167cf");
        public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        public static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-4fb8-9494-4de4b551f39f");
        public static readonly Guid MF_SINK_WRITER_DISABLE_THROTTLING = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");

        public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        public static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");

        [DllImport("mfplat.dll")] public static extern int MFStartup(uint version, uint dwFlags);
        [DllImport("mfplat.dll")] public static extern int MFShutdown();
        [DllImport("mfplat.dll")] public static extern int MFCreateMediaType(out IMFMediaType ppMFType);
        [DllImport("mfplat.dll")] public static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);
        [DllImport("mfplat.dll")] public static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);
        [DllImport("mfplat.dll")] public static extern int MFCreateSample(out IMFSample ppIMFSample);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
        public static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, IntPtr pByteStream, IMFAttributes pAttributes, out IMFSinkWriter ppSinkWriter);

        [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFAttributes
        {
            [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
            [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
            [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString(ref Guid guidKey, StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
            [PreserveSig] int DeleteItem(ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        }

        [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFMediaType
        {
            [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
            [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
            [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString(ref Guid guidKey, StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
            [PreserveSig] int DeleteItem(ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IMFAttributes pDest);

            // IMFMediaType methods
            [PreserveSig] int GetMajorType(out Guid pguidMajorType);
            [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
            [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
            [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
            [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
        }

        [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
            [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
        }

        [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFSample
        {
            [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
            [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
            [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString(ref Guid guidKey, StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
            [PreserveSig] int DeleteItem(ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
            [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob(ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IMFAttributes pDest);

            // IMFSample methods
            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        }

        [ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMFSinkWriter
        {
            [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
            [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IntPtr pEncodingParameters);
            [PreserveSig] int BeginWriting();
            [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
            [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
            [PreserveSig] int PlaceMarker(int eMarkerType, IntPtr pvContext);
            [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
            [PreserveSig] int Flush(uint dwStreamIndex);
            [PreserveSig] int DoFinalize();
            [PreserveSig] int GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
            [PreserveSig] int GetStatistics(uint dwStreamIndex, IntPtr pStats);
        }
    }
}
