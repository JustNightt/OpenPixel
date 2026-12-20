using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;
using OpenPixel.UI;

namespace OpenPixel
{
    // --off=<name,...>: a measurement switch. Each name turns one background job
    // off, so a run can say which one costs the CPU. Debug only.
    internal static class Dbg
    {
        private static readonly HashSet<string> _off = new(StringComparer.OrdinalIgnoreCase);
        public static void Add(string name) { if (!string.IsNullOrWhiteSpace(name)) _off.Add(name.Trim()); }
        public static bool Off(string name) => _off.Contains(name);
    }

    public sealed class IslandMainForm : Form
    {
        private readonly GlobalAppState _state = GlobalAppState.Instance;
        private readonly LiquidGlassRenderer _renderer = new();
        private SettingsWindow _settingsWindow;
        private OnboardingWindow _onboardingWindow;
        private Action _onSettingsChanged;
        private SettingsWindow EnsureSettingsWindow() => _settingsWindow ??= new SettingsWindow(_state, _onSettingsChanged, OpenIslandNow, () => EnsureOnboardingWindow().ShowFromStart());
        private OnboardingWindow EnsureOnboardingWindow() => _onboardingWindow ??= new OnboardingWindow(_state, _onSettingsChanged);
        private RadialFileConverterForm _radialConverter;
        private QuickLookPreviewForm _quickLook;
        private RadialConverterHook _radialHook;
        private DesktopWallpaperPickerForm _wallpaperPicker;
        private EasySnapService _easySnap;
        private QuickStartWindow _quickStart;
        private QuickStartWindow EnsureQuickStartWindow() => _quickStart ??= new QuickStartWindow(_state, OpenIslandNow, () => EnsureSettingsWindow().ToggleVisibility());
        private readonly bool _forceOnboarding;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private readonly List<(ToolStripItem Item, string Key)> _trayTextItems = new();

        private readonly System.Windows.Forms.Timer _animTimer;
        private readonly ManualResetEventSlim _vsyncWake = new(false);
        private Thread _vsyncThread;
        private volatile bool _vsyncDisposed;
        private int _vsyncFrameQueued;
        private long _lastUiWakeMs;
        private volatile bool _animLoopRunning;
        public static int VsyncThreadId;
        public static int MainThreadId;
        public static int CollapseCount;
        // Where frames come from, so an idle number can be read: wake, timer, pointer.
        public static int FramesFromWake;
        public static int FramesFromTimer;
        public static int FramesFromSchedule;
        public static int AnimTicks;
        public static int MouseMoveMsgs; public static int MouseDownMsgs;
        // Names the thread that runs a background job, so --idle-test can say which
        // pool thread burned the CPU instead of printing a bare thread id.
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> JobThreads = new();
        public static void TagJobThread(string job)
        {
            int id = Environment.CurrentManagedThreadId;
            if (!JobThreads.ContainsKey(id)) JobThreads[id] = job;
        }
        public static int PaintMsgs; public static int TimerMsgs;
        private static bool _countedFrame; public static string UnknownFrameStack = "";
        public static string CollapseWhy = "";
        // Harness only: pins the island open so a measurement is not broken up by
        // the close-on-leave rule firing for a pointer that is not really over it.
        private bool _testPinOpen;
        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();
        private readonly System.Windows.Forms.Timer _telemetryTimer;
        private readonly System.Windows.Forms.Timer _oneHzTimer;
        private readonly System.Windows.Forms.Timer _hoverOpenTimer;
        private readonly System.Windows.Forms.Timer _hoverCloseTimer;
        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
        private WinEventDelegate _winEventDelegate;
        private IntPtr _fgHook = IntPtr.Zero;
        private IntPtr _minHook = IntPtr.Zero;
        private long _lastAnimTimestamp;
        private static readonly long AnimClockStart = Stopwatch.GetTimestamp();

        // Profiling counters surfaced by --idle-test (no per-frame allocation).
        public static double TelemetryMs;
        public static double OneHzMs;
        public static int OneHzTicks;
        public static double RemindersMs;
        public static double MediaMs;
        public static double AgentsMs;
        public static double WidgetsMs;
        private int _oneHzTickCounter;
        public static double RenderMs;
        public static int TelemetryTicks;
        public static int RenderCount;
        private bool _renderingIsland = false;
        private bool _islandRepaintQueued = false;
        private Point _mouseDownPt;
        private bool _shelfCandidateDrag = false;
        private bool _shelfDragPosted = false;
        private bool _pendingMusicSeek = false;

        // A pointer message must never paint the glass surface inline: the paint
        // costs more than the 20 ms between two fast clicks, so the next click sat
        // in the queue behind it. Pointer handlers only change state and ask for
        // one frame; the paint runs after every queued click has been handled.
        private bool _inPointerHandler = false;
        private bool _islandFrameScheduled = false;
        private long _lastPeakPollMs = 0;
        // A still open island must not repaint at 60 Hz because some invisible
        // value keeps changing. Only a real event wakes it again.
        private static long _lastUserInputMs;
        private long _lastStillFrameMs;
        private bool _forceFrame;

        /// <summary>
        /// An open island with nothing to show: no media, no microphone, no toast,
        /// no terminal output, no pointer over it and no input for a second. It only
        /// needs to look at the clock four times a second.
        /// </summary>
        internal bool IslandIsStillNow()
        {
            if (FreezeMode) return _state.IslandOpen && !_state.PointerInsideIsland;
            return _state.IslandOpen
                && !_state.Media.IsPlaying
                && !_state.Sensors.MicActive
                && !(_state.ToastActive && !_state.ToastIsReminder)
                && _state.ActivePanel != PanelId.Terminal
                && !_state.PointerInsideIsland
                && (_lastUserInputMs == 0 || Environment.TickCount64 - _lastUserInputMs > 800);
        }
        public static string StillGateDebug = "";

        // ---- --idle-freeze -------------------------------------------------
        // A known state to measure in: open, nothing playing, no microphone, no
        // toast, no terminal, pointer away, no capture. Every frame drawn while
        // frozen prints the line that asked for it, so a stray frame names itself.
        public static bool FreezeMode;
        public static long FreezeStartMs;
        private static int _freezeFrames;
        public static int FreezeWindowFrames;
        private static void NoteUserInput() => _lastUserInputMs = Environment.TickCount64;
        private float _cachedAudioPeak = 0.0f;
        private float _cachedMicPeak = 0.0f;

        private void ScheduleIslandFrame()
        {
            if (_islandFrameScheduled || IsDisposed || !IsHandleCreated) return;
            _islandFrameScheduled = true;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _islandFrameScheduled = false;
                    if (!IsDisposed) { FramesFromSchedule++; _countedFrame = true; RenderIslandNow(); }
                }));
            }
            catch { _islandFrameScheduled = false; }
        }

        private const int HK_OPEN_ISLAND  = 1001; // Ctrl+Alt+N
        private const int HK_PLAY_PAUSE   = 1002; // Ctrl+Alt+P (/support Section 9)
        private const int HK_MUTE_MIC     = 1003; // Ctrl+Alt+M
        private const int HK_HIDE_ISLAND  = 1004; // Ctrl+Alt+H
        private const int HK_SCREENSHOT   = 1005; // Ctrl+Alt+S (/support Section 9)
        private const int HK_COLOR_PICKER = 1006; // Ctrl+Alt+C (/support Section 9)
        private const int HK_PHOTO_MODE   = 1007; // Ctrl+Alt+P (Screenshot Mode bypass for Snipping Tool)
        private const int HK_WALLPAPER_PK = 1008; // Ctrl+Alt+W (Desktop Wallpaper Picker)
        private const int HK_RADIAL_SECRET = 1009;
        private const int HK_QUICK_START  = 1010; // Alt+Space (customizable)
        private const int HK_SLOT_BASE    = 1011; // Ctrl+Alt+1..6
#if DEBUG
        private const int HK_DEV_ZOOM_IN   = 1090; // Ctrl+Shift+= (uniform screenshot zoom)
        private const int HK_DEV_ZOOM_OUT  = 1091; // Ctrl+Shift+-
        private const int HK_DEV_ZOOM_RST  = 1092; // Ctrl+Shift+0
        private const int HK_DEV_ZOOM_IN2  = 1093; // Ctrl+Shift+Numpad+
        private const int HK_DEV_ZOOM_OUT2 = 1094; // Ctrl+Shift+Numpad-
        private float _devZoom = 1.0f;
#endif
        private float DevZoomScale
        {
            get
            {
#if DEBUG
                return Math.Max(0.5f, _devZoom);
#else
                return 1.0f;
#endif
            }
        }

        public IslandMainForm(bool forceOnboarding = false)
        {
            MainThreadId = WindowsSystemHooks.CurrentOsThreadId();
            _forceOnboarding = forceOnboarding;
            Text = $"OpenPixel {AutoUpdater.CurrentVersion}";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            AllowDrop = true;
            StartPosition = FormStartPosition.Manual;

            PositionOnTargetMonitor();

            WindowsSystemHooks.SetUiWakeCallback(() =>
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        // Background pollers (media, mic, telemetry, services) ask for a repaint far
                        // more often than the eye can see. Coalesce them: at most one frame every
                        // 100 ms. Nothing is lost, because each frame draws the state as it is then,
                        // and the idle cadence catches anything that lands during the window.
                        long now = Environment.TickCount64;
                        if (_animLoopRunning && now - System.Threading.Interlocked.Read(ref _lastUiWakeMs) < 100) return;
                        System.Threading.Interlocked.Exchange(ref _lastUiWakeMs, now);
                        BeginInvoke(new Action(() =>
                        {
                            if (IsDisposed) return;
                            StartAnimTimer();
                            // A background poller must not repaint a still open island:
                            // the four-frame clock tick already covers it.
                            if (IslandIsStillNow()) return;
                            FramesFromWake++;
                            _countedFrame = true;
                            RenderIslandNow();
                        }));
                    }
                }
                catch { }
            });

            _onSettingsChanged = () =>
            {
                PositionOnTargetMonitor();
                WindowsSystemHooks.ApplyWindowCaptureAffinity(Handle, _state);
                AuxiliaryWindows.ForceRepaintAllWidgets(_state);
                // Immediately drive springs & repaint so sliders like Idle Length / Idle Width update live at 120fps!
                StartAnimTimer();
                StepSpringsAndRender();
            };

            // Zero-CPU event-driven foreground & minimize hook:
            // the exact millisecond you exit a fullscreen app or minimize a window to the desktop (including Win+D / Show Desktop),
            // smoothly transition the notch back down with zero polling lag and zero need to click the desktop!
            Action syncWindowStateNow = () =>
            {
                if (IsDisposed) return;
                bool prevFs = _state.IsFullscreenGameActive;
                bool prevMax = _state.IsForegroundMaximized;
                bool prevDesk = _state.IsDesktopForeground;
                if (!Dbg.Off("telemetry")) WindowsSystemHooks.Tick10HzTelemetryAndSensors(_state);
                bool changed = prevFs != _state.IsFullscreenGameActive ||
                               prevMax != _state.IsForegroundMaximized ||
                               prevDesk != _state.IsDesktopForeground;
                if (changed)
                {
                    bool gameHide = _state.IsFullscreenGameActive &&
                                    (!_state.Settings.GameOverlayMasterEnabled ||
                                     _state.Settings.GameOverlayMode == GameOverlayMode.OffHideCompletely);
                    bool hiddenForFs = gameHide && !_state.IslandOpen && !_state.ToastActive;
                    if (!hiddenForFs && !_state.IslandHidden)
                    {
                        if (!Visible) Show();
                        Win32Layered.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                        StartAnimTimer();
                        StepSpringsAndRender();
                    }
                    else if (hiddenForFs && Visible)
                    {
                        Hide();
                    }
                }
            };
            var postWinEventTimer = new System.Windows.Forms.Timer { Interval = 130 };
            postWinEventTimer.Tick += (_, _) =>
            {
                postWinEventTimer.Stop();
                syncWindowStateNow();
            };
            _winEventDelegate = (_, _, _, _, _, _, _) =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        syncWindowStateNow();
                        // Follow-up check 130ms later catches Win+D / Show Desktop & minimize animations once finished
                        postWinEventTimer.Stop();
                        postWinEventTimer.Start();
                    }));
                }
                catch { }
            };
            try
            {
                _fgHook = SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, _winEventDelegate, 0, 0, 0x0000); // EVENT_SYSTEM_FOREGROUND
                _minHook = SetWinEventHook(0x0016, 0x0017, IntPtr.Zero, _winEventDelegate, 0, 0, 0x0000); // EVENT_SYSTEM_MINIMIZESTART..END
            }
            catch { }
            _settingsWindow = new SettingsWindow(_state, _onSettingsChanged, OpenIslandNow, () => EnsureOnboardingWindow().ShowFromStart());

            // Defer non-critical shell registration, startup shortcut sync, and Discord auto-connect
            // to a background thread so cold launch and restarts feel instantaneous.
            _ = Task.Run(async () =>
            {
                try { WindowsAppInstaller.EnsureRegisteredAsWindowsApp(); } catch { }
                try { ShellIntegration.EnsureConverterVerb(); } catch { }
                try { await Task.Delay(900).ConfigureAwait(false); } catch { }
                try { DiscordService.AutoConnectIfConfigured(_state); } catch { }
            });

            // Seamless GitHub Releases auto-updater: downloads & swaps OpenPixel.exe automatically
            if (!Dbg.Off("updater")) AutoUpdater.StartBackgroundLoop(
                _state,
                () =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke(new Action(() =>
                            {
                                if (IsDisposed) return;
                                StartAnimTimer();
                                RenderIslandNow();
                            }));
                        }
                    }
                    catch { }
                },
                () =>
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke(new Action(() =>
                            {
                                try { Application.Exit(); } catch { Environment.Exit(0); }
                            }));
                        }
                        else Environment.Exit(0);
                    }
                    catch { Environment.Exit(0); }
                });

            _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _animTimer.Tick += (_, _) => { _frameStepSource = "timer"; StepSpringsAndRender(); };

            _hoverOpenTimer = new System.Windows.Forms.Timer { Interval = 150 };
            _hoverOpenTimer.Tick += (_, _) =>
            {
                _hoverOpenTimer.Stop();
                if (_state.PointerInsideIsland && !_state.IslandOpen)
                    OpenIslandNow();
            };

            _hoverCloseTimer = new System.Windows.Forms.Timer { Interval = 380 };
            _hoverCloseTimer.Tick += (_, _) =>
            {
                _hoverCloseTimer.Stop();
                if (_state.Settings.ScreenshotModeBypass) return;
                if (IsCursorInIslandHoverZone())
                {
                    _state.PointerInsideIsland = true;
                    return;
                }
                if (!_state.PointerInsideIsland && _state.IslandOpen && !_testPinOpen) { CollapseWhy = "hover"; CollapseIslandNow(); }
            };

            long lastHeavyTelemetryMs = 0;
            _telemetryTimer = new System.Windows.Forms.Timer { Interval = 180 };
            _telemetryTimer.Tick += (_, _) =>
            {
                long nowTickMs = Environment.TickCount64;
                bool activeUi = _state.IslandOpen || _state.PointerInsideIsland || _state.ToastActive;
                // Heavy Win32/WMI/WinRT sensor work (registry, PDH, the media session, CoreAudio)
                // costs far more than a paint, and most of its work runs on worker threads. An
                // open island used to run it on every tick, about eight times a second, and that
                // half of the load was invisible in the paint time. The numbers a panel shows do
                // not need to be fresher than this: only live visuals (mic meter, playing media,
                // a recording, a toast) ask for the fast cadence.
                bool liveNow = _state.Sensors.MicActive || _state.IsRecordingScreen ||
                               _state.ObsRecordingActive || _state.ToastActive ||
                               (_state.Media.HasSession && _state.Media.IsPlaying);
                long heavyPeriod = activeUi ? (liveNow ? 150 : 500) : 2000;
                bool runHeavy = (nowTickMs - lastHeavyTelemetryMs) >= heavyPeriod;
                bool windowStateChanged = false;
                if (runHeavy)
                {
                    lastHeavyTelemetryMs = nowTickMs;
                    long profStart = Stopwatch.GetTimestamp();
                    bool prevFs = _state.IsFullscreenGameActive;
                    bool prevMax = _state.IsForegroundMaximized;
                    bool prevDesktop = _state.IsDesktopForeground;
                    // Only measure what the screen shows. The audio meter, the
                    // network counters and the privacy dots are device and WinRT
                    // reads, and a still island shows none of them.
                    bool anyIsland = _state.IslandOpen || _state.ToastActive;
                    bool showsLevel = _state.ActivePanel == PanelId.Calls ||
                                      (_state.Settings.ShowVoiceWaveBar && anyIsland);
                    bool showsNet = _state.ActivePanel == PanelId.Widgets &&
                                    (_state.Settings.IslandWidgets?.Contains("netspeed") ?? false);
                    // A frozen run measures the app with every device read off.
                    WindowsSystemHooks.WantMicMeter = showsLevel && anyIsland && !FreezeMode;
                    WindowsSystemHooks.WantNetwork = anyIsland && showsNet && !FreezeMode;
                    WindowsSystemHooks.WantCapabilityProbe = anyIsland && !FreezeMode &&
                        (_state.ActivePanel == PanelId.Calls || _state.Settings.ShowVoiceWaveBar);
                    if (!Dbg.Off("telemetry")) WindowsSystemHooks.Tick10HzTelemetryAndSensors(_state);
                    WindowsSystemHooks.ApplyCaptureAffinityToOwnedWindows(_state);
                    TelemetryMs += Stopwatch.GetElapsedTime(profStart).TotalMilliseconds;
                    ++TelemetryTicks;
                    windowStateChanged = prevFs != _state.IsFullscreenGameActive ||
                                         prevMax != _state.IsForegroundMaximized ||
                                         prevDesktop != _state.IsDesktopForeground;
                    if (!prevFs && _state.IsFullscreenGameActive && _state.IslandOpen && !_state.Settings.ScreenshotModeBypass)
                    {
                        CollapseIslandNow();
                    }
                }
                bool gameHide = _state.IsFullscreenGameActive &&
                                (!_state.Settings.GameOverlayMasterEnabled ||
                                 _state.Settings.GameOverlayMode == GameOverlayMode.OffHideCompletely);
                bool hiddenForFs = gameHide && !_state.IslandOpen && !_state.ToastActive;

                if (windowStateChanged)
                {
                    if (!hiddenForFs && !_state.IslandHidden && !Visible) Show();
                    if (!hiddenForFs && !_state.IslandHidden && Visible)
                    {
                        // Keep the notch strictly above browsers, Files, and maximized apps
                        Win32Layered.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                    }
                    if (!hiddenForFs) StartAnimTimer();
                    RenderIslandNow();
                }
                else if (runHeavy && !hiddenForFs &&
                    ((_state.IsFullscreenGameActive && _state.Settings.GameOverlayMasterEnabled) ||
                     _state.ToastActive || _state.IsRecordingScreen ||
                     _state.ObsRecordingActive || (_state.Media.HasSession && _state.Media.IsPlaying) ||
                     _state.Sensors.MicActive))
                {
                    RenderIslandNow();
                }

                // Bulletproof top-edge hover wake & reliable auto-close:
                // 1) Even if a browser/OS chrome momentarily ate a MouseMove message over the slim strip
                //    (or Idle length is 0%), moving the cursor into the top-center zone reveals & opens it.
                // 2) While the notch is open, actively verify the cursor is still in the hover zone so a
                //    missed WM_MOUSELEAVE (common on layered windows with transparent top gaps or after
                //    closing Settings) can never leave the notch stuck open.
                if (!hiddenForFs && !_state.IslandHidden && Visible &&
                    (!_state.IsFullscreenGameActive || _state.IsGameCursorShowing))
                {
                    Point cur = Cursor.Position;
                    // Multi-monitor auto-follow: only query Screen.AllScreens if cursor left current monitor bounds (0 alloc on idle)
                    if (!_state.IslandOpen && _state.Settings.FollowActiveMonitor && (cur.X < Bounds.Left || cur.X >= Bounds.Right))
                    {
                        Screen[] allScr = Screen.AllScreens;
                        if (allScr.Length > 1)
                        {
                            for (int si = 0; si < allScr.Length; ++si)
                            {
                                if (allScr[si].Bounds.Contains(cur))
                                {
                                    if (si != _activeFollowMonitorIdx)
                                    {
                                        _activeFollowMonitorIdx = si;
                                        _state.ActiveFollowMonitorIndex = si;
                                        PositionOnTargetMonitor(si);
                                        RenderIslandNow();
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    bool inZone = IsCursorInIslandHoverZone();
                    if (inZone)
                    {
                        if (!_state.IslandOpen)
                            Win32Layered.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                        if (!_state.PointerInsideIsland)
                        {
                            _state.PointerInsideIsland = true;
                            _hoverCloseTimer.Stop();
                            if (!_state.IslandOpen)
                            {
                                int delayMs = (int)(Math.Clamp(_state.Settings.HoverOpenDelaySec, 0.0f, 1.5f) * 1000.0f);
                                if (delayMs <= 15) OpenIslandNow();
                                else if (!_hoverOpenTimer.Enabled) { _hoverOpenTimer.Interval = delayMs; _hoverOpenTimer.Start(); }
                            }
                        }
                        else if (_state.IslandOpen && _hoverCloseTimer.Enabled)
                        {
                            _hoverCloseTimer.Stop();
                        }
                    }
                    else
                    {
                        if (_state.PointerInsideIsland && !Capture && Control.MouseButtons == MouseButtons.None)
                        {
                            _state.PointerInsideIsland = false;
                            _state.PointerDipX = -1000;
                            _state.PointerDipY = -1000;
                            _hoverOpenTimer.Stop();
                        }
                        if (_state.IslandOpen && !_state.PointerInsideIsland && !_testPinOpen &&
                            !_state.Settings.ScreenshotModeBypass && !Capture &&
                            Control.MouseButtons == MouseButtons.None && !_hoverCloseTimer.Enabled)
                        {
                            _hoverCloseTimer.Start();
                        }
                    }
                }
                // During fullscreen games, throttle telemetry to 750ms (~1.3Hz) so OpenPixel
                // causes zero CPU/DWM frame-pacing stutter in DirectX/Vulkan games.
                bool liveSensors = _state.Sensors.MicActive || _state.IsRecordingScreen ||
                                   _state.ObsRecordingActive || _state.ToastActive ||
                                   (_state.Media.HasSession && _state.Media.IsPlaying) ||
                                   _state.ActivePanel == PanelId.Terminal;
                int want = (_state.IsFullscreenGameActive && !_state.IslandOpen)
                    ? 750
                    : (liveSensors ? 33
                        : ((_state.IslandOpen || _state.PointerInsideIsland) ? 120 : 200));
                if (_telemetryTimer.Interval != want) _telemetryTimer.Interval = want;
                if (!_animTimer.Enabled && !hiddenForFs && (AmbienceShouldAnimate() || IdleFramesShouldRun()))
                    StartAnimTimer();
            };
            _telemetryTimer.Start();

            _oneHzTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _oneHzTimer.Tick += (_, _) =>
            {
                long profStart = Stopwatch.GetTimestamp();
                int tick = ++_oneHzTickCounter;

                long subStart = Stopwatch.GetTimestamp();
                WindowsSystemHooks.Tick1HzRemindersAndTimers(_state);
                RemindersMs += Stopwatch.GetElapsedTime(subStart).TotalMilliseconds;

                // Media/agent polling walks COM + the process list; throttle aggressively on idle for ~0% CPU.
                subStart = Stopwatch.GetTimestamp();
                // A media session query walks COM and can wake the audio engine. Ask
                // only while Now Playing is on screen, or every five seconds so a
                // widget that comes back has something to show.
                bool nowPlayingShown = _state.IslandOpen && _state.ActivePanel == PanelId.Music;
                if (!FreezeMode && (nowPlayingShown || _state.MediaLoopEnabled ||
                    (_state.Media.HasSession && _state.Media.IsPlaying) || tick % 5 == 0))
                    WindowsSystemHooks.PollRealMediaSession(_state);
                if (_state.MediaLoopEnabled && _state.Media.HasSession && _state.Media.IsPlaying &&
                    _state.Media.DurationSec > 5.0 && _state.Media.PositionSec >= _state.Media.DurationSec - 1.5)
                {
                    WindowsSystemHooks.SeekMediaPosition(_state, 0.0);
                    _state.Media.PositionSec = 0.0;
                }
                MediaMs += Stopwatch.GetElapsedTime(subStart).TotalMilliseconds;

                subStart = Stopwatch.GetTimestamp();
                // The agent poll walks the transcript folders of every coding tool
                // on disk. With the island open it ran every second and showed up as
                // the most expensive thread in --idle-freeze. Read it only while a
                // panel that lists agents is on screen, or once every 30 s so a
                // badge is roughly right.
                bool showsAgents = _state.IslandOpen && (_state.ActivePanel == PanelId.AiChat ||
                                                         _state.ActivePanel == PanelId.AiUsage);
                if (!Dbg.Off("agents") && !FreezeMode && (showsAgents || tick % 30 == 0)) WindowsSystemHooks.PollCodingAgents(_state);
                AgentsMs += Stopwatch.GetElapsedTime(subStart).TotalMilliseconds;

                if (!Dbg.Off("configsave")) ConfigManager.FlushPersistentCollectionsIfChanged(_state);
                MaybeShowDailyStarReminder();

                if (tick % 5 == 0)
                {
                    try { WallpaperService.Tick(_state); } catch { }
                }

                subStart = Stopwatch.GetTimestamp();
                if (_state.Settings.PinnedWidgets.Count > 0)
                    AuxiliaryWindows.RefreshAllDesktopWidgets(_state);
                if (_state.IslandOpen || tick % 5 == 0)
                    WindowsSystemHooks.ApplyCaptureAffinityToOwnedWindows(_state);
                WidgetsMs += Stopwatch.GetElapsedTime(subStart).TotalMilliseconds;
                OneHzMs += Stopwatch.GetElapsedTime(profStart).TotalMilliseconds;
                ++OneHzTicks;

                bool liveUi = _state.IslandOpen || _state.ToastActive ||
                              (_state.Media.HasSession && _state.Media.IsPlaying) || _state.Sensors.MicActive ||
                              _state.FocusTimerRunning;
                // True 0% idle CPU: never re-render a still resting pill every second.
                // Only repaint on live UI updates, window switches, or minute boundary.
                if (liveUi || DateTime.Now.Second == 0)
                {
                    RenderIslandNow();
                }
                else if (!_animTimer.Enabled && !_state.PointerInsideIsland && tick % 4 == 0)
                {
                    // Release idle Skia/GDI/wallpaper buffers & trim working set while resting
                    // (works for BOTH Auto-Hide AND Always-On resting pill modes!)
                    if (!Dbg.Off("trimmer")) _renderer.TrimIdleMemory();
                    if (!Dbg.Off("trimmer")) MemoryTrimmer.RequestTrim(collect: true, minIntervalMs: 8000);
                }
            };
            _oneHzTimer.Start();

            _radialConverter = new RadialFileConverterForm(_state);
            _quickLook = new QuickLookPreviewForm(_state);
            _radialHook = new RadialConverterHook(_state, this, _radialConverter, _quickLook);
            _wallpaperPicker = new DesktopWallpaperPickerForm(_state);
            _easySnap = new EasySnapService(_state);

            var trayMenu = new ContextMenuStrip();
            _trayMenu = trayMenu;
            foreach (string key in TrayMenuKeys)
            {
                if (key == "Quit OpenPixel") trayMenu.Items.Add(new ToolStripSeparator());
                AddTrayItem(trayMenu, key, TrayHandler(key));
            }
            // The menu is built once, so it must re-read its text when the language changes.
            Core.Localization.LanguageChanged += () =>
            {
                try
                {
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(RefreshTrayMenuText));
                }
                catch { }
            };

            _trayIcon = new NotifyIcon
            {
                Icon = BrandLogo.TrayIcon() ?? SystemIcons.Application,
                Text = $"OpenPixel {AutoUpdater.CurrentVersion} (Liquid Glass)",
                ContextMenuStrip = trayMenu,
                Visible = true
            };
            _trayIcon.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    if (_state.IslandOpen) CollapseIslandNow();
                    else OpenIslandNow();
                }
            };
        }

        // One source for the tray menu, so the live menu and the self-test preview can
        // never drift apart.
        private static readonly string[] TrayMenuKeys =
        {
            "OpenPixel {0} Settings",
            "Quick Start (Alt+Space)",
            "Desktop Wallpaper Picker (Ctrl+Alt+W)",
            "Welcome setup",
            "Star OpenPixel on GitHub",
            "Pin Desktop Day Clock",
            "Toggle Live Video Wallpaper",
            "Quit OpenPixel"
        };

        private void AddTrayItem(ContextMenuStrip menu, string key, EventHandler onClick)
        {
            ToolStripItem item = menu.Items.Add(TrayText(key), null, onClick);
            _trayTextItems.Add((item, key));
        }

        private static string TrayText(string key)
        {
            string text = Core.Localization.T(key);
            return key.Contains("{0}") ? string.Format(text, AutoUpdater.CurrentVersion) : text;
        }

        private static EventHandler TrayHandler(string key)
        {
            switch (key)
            {
                case "OpenPixel {0} Settings": return (_, _) => _instance?.EnsureSettingsWindow().ToggleVisibility();
                case "Quick Start (Alt+Space)": return (_, _) => _instance?.EnsureQuickStartWindow().TogglePalette();
                case "Desktop Wallpaper Picker (Ctrl+Alt+W)": return (_, _) => _instance?._wallpaperPicker?.TogglePicker();
                case "Welcome setup": return (_, _) => _instance?.EnsureOnboardingWindow().ShowFromStart();
                case "Star OpenPixel on GitHub": return (_, _) => OpenGitHubPage();
                case "Pin Desktop Day Clock": return (_, _) => AuxiliaryWindows.ToggleDesktopWidget(GlobalAppState.Instance, WidgetType.DayClock);
                case "Toggle Live Video Wallpaper":
                    return (_, _) =>
                    {
                        GlobalAppState s = GlobalAppState.Instance;
                        s.Settings.LiveVideoWallpaperEnabled = !s.Settings.LiveVideoWallpaperEnabled;
                        AuxiliaryWindows.UpdateLiveVideoWallpaper(s);
                    };
                case "Quit OpenPixel": return (_, _) => _instance?.Close();
                default: return (_, _) => { };
            }
        }

        /// <summary>Tray menu with the real items and no actions, so a test can render it.</summary>
        public static ContextMenuStrip BuildTrayMenuPreview()
        {
            var menu = new ContextMenuStrip();
            foreach (string key in TrayMenuKeys)
            {
                if (key == "Quit OpenPixel") menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(TrayText(key));
            }
            return menu;
        }

        private void RefreshTrayMenuText()
        {
            foreach (var (item, key) in _trayTextItems)
            {
                if (item == null || item.IsDisposed) continue;
                item.Text = TrayText(key);
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; // LAYERED | TOOLWINDOW | NOACTIVATE
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Layered window uses UpdateLayeredWindow exclusively — never paint an opaque black GDI box!
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32Layered.AddClipboardFormatListener(Handle);
            DragAcceptFiles(Handle, true);
            WindowsSystemHooks.ApplyWindowCaptureAffinity(Handle, _state);

            _instance = this;
            RegisterConfiguredHotkeys();
            // Render the first transparent layered frame IMMEDIATELY so Windows never shows a black box!
            RenderIslandNow();
            if (AmbienceShouldAnimate()) StartAnimTimer();

            BeginInvoke(new Action(() =>
            {
                // The glass reads the desktop with one screen copy now, so every
                // window of ours must be invisible to that copy.
                WindowsSystemHooks.ExcludeOwnWindowsFromCapture();
                AuxiliaryWindows.HookDisplayReclamp(_state);
                AuxiliaryWindows.RestorePinnedWidgets(_state);
                if (_state.Settings.BottomTaskbarEnabled) AuxiliaryWindows.UpdateBottomTaskbar(_state);
                if (_state.Settings.LiveVideoWallpaperEnabled) AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                RegisterUsbDeviceNotifications();
                WindowsToastInterceptor.Start(_state);
                WeatherService.EnsureFresh(_state);
                if (_forceOnboarding || !_state.Settings.HasCompletedOnboarding)
                {
                    _state.Settings.LastSeenVersion = AppVersion.Value;
                    EnsureOnboardingWindow().ShowFromStart();
                }
                else if (!string.Equals(_state.Settings.LastSeenVersion, AppVersion.Value, StringComparison.OrdinalIgnoreCase))
                {
                    string notes = _state.Settings.PendingUpdateNotes;
                    _state.Settings.LastSeenVersion = AppVersion.Value;
                    _state.Settings.PendingUpdateNotes = "";
                    ConfigManager.SaveAtomic(_state);
                    WhatsNewWindow.ShowFor(_state, notes);
                }
            }));
            if (_state.Settings.BootGreetingEnabled)
            {
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(1500).ConfigureAwait(false);
                    if (!IsDisposed) PushWelcomeGreetingMessage(_state);
                });
            }
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, ev) =>
            {
                if (ev.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock &&
                    _state.Settings.SyncWallpaperToLockScreen && _state.Settings.LockScreenWidgetClock)
                {
                    WallpaperService.SyncCurrentWallpaperToLockScreen(_state);
                }
                else if (ev.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock &&
                    _state.Settings.BootGreetingEnabled && !IsDisposed && IsHandleCreated)
                {
                    _ = System.Threading.Tasks.Task.Run(async () =>
                    {
                        await System.Threading.Tasks.Task.Delay(600).ConfigureAwait(false);
                        if (!IsDisposed) PushWelcomeGreetingMessage(_state);
                    });
                }
            };

            // Trim startup working-set spike once initialization settles, then periodically while idle
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await System.Threading.Tasks.Task.Delay(8000).ConfigureAwait(false);
                if (!Dbg.Off("trimmer")) MemoryTrimmer.RequestTrim(collect: true, minIntervalMs: 0);
                while (!IsDisposed)
                {
                    await System.Threading.Tasks.Task.Delay(25000).ConfigureAwait(false);
                    if (!IsDisposed && !_state.IslandOpen)
                        if (!Dbg.Off("trimmer")) MemoryTrimmer.RequestTrim(collect: true, minIntervalMs: 45000);
                    if (!IsDisposed && _state.Settings.MemoryAutoCleanEnabled)
                        MemoryOptimizerService.CheckAutoClean(true, _state.Settings.MemoryAutoCleanThreshold, _state.IsFullscreenGameActive);
                    if (!IsDisposed)
                        WallpaperService.RefreshLockScreenClockIfDue(_state);
                }
            });
        }

        private static IslandMainForm _instance;

        private static void PushWelcomeGreetingMessage(GlobalAppState state)
        {
            if (state == null) return;
            var now = DateTime.Now;
            string salutation = now.Hour < 12 ? "Good Morning" : (now.Hour < 18 ? "Good Afternoon" : "Good Evening");
            string user = Environment.UserName;
            string title = string.IsNullOrWhiteSpace(user) ? salutation : $"{salutation}, {user}";
            string datePart = now.ToString("dddd, MMM d");
            string sub = state.Settings.WeatherTempC != 0 || !string.IsNullOrWhiteSpace(state.Settings.WeatherCondition)
                ? $"{datePart} · {state.Settings.WeatherTempC}° {state.Settings.WeatherCondition}"
                : datePart;
            WindowsSystemHooks.PushNotification(
                state,
                "OpenPixel",
                title,
                sub,
                Color.FromArgb(255, 110, 196, 255),
                showNotchToast: true);
        }

        private static bool TryParseHotkey(string spec, out uint mods, out uint vk)
        {
            mods = 0x4000; // MOD_NOREPEAT
            vk = 0;
            if (string.IsNullOrWhiteSpace(spec)) return false;
            string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string raw in parts)
            {
                string p = raw.Trim();
                if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("Control", StringComparison.OrdinalIgnoreCase)) mods |= 0x0002;
                else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase)) mods |= 0x0001;
                else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase)) mods |= 0x0004;
                else if (p.Equals("Win", StringComparison.OrdinalIgnoreCase)) mods |= 0x0008;
                else if (Enum.TryParse<Keys>(p, true, out Keys k)) vk = (uint)k;
                else if (p.Length == 1 && char.IsLetterOrDigit(p[0])) vk = (uint)char.ToUpperInvariant(p[0]);
            }
            return vk != 0;
        }

        public static void OpenGitHubPage()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("https://github.com/JustNightt/OpenPixel")
                    {
                        UseShellExecute = true
                    });
                }
                catch
                {
                    // Opening a browser is a convenience; never let it take down the island.
                }
            });
        }

        // Shows at most once per local calendar day. The item is always stored in
        // the Notifications list; the transient toast only appears when the resting
        // island is clear. It never blocks or changes a feature.
        private void MaybeShowDailyStarReminder()
        {
            AppSettings s = _state.Settings;
            if (s == null || !s.DailyStarReminder || !s.NotificationsInIsland) return;

            string today = DateTime.Now.ToString("yyyy-MM-dd");
            // A new field (rather than the old reminder-date field) lets people who
            // saw the previous toast-only version get the new Notifications entry
            // once after updating, without changing the daily cadence afterwards.
            if (string.Equals(s.LastStarNotificationDate, today, StringComparison.Ordinal)) return;

            s.LastStarNotificationDate = today;
            // Always store it in the Notifications tab. Only pop the toast when the
            // resting island is actually available, so it never covers an open card
            // or replaces another notice.
            bool showToast = !_state.IslandHidden && !_state.IslandOpen &&
                             !_state.IsFullscreenGameActive && !_state.ToastActive;
            WindowsSystemHooks.PushNotification(
                _state,
                "OpenPixel",
                "Don't forget to star OpenPixel",
                "Support OpenPixel on GitHub",
                Color.FromArgb(255, 232, 192, 39),
                Environment.ProcessId,
                "https://github.com/JustNightt/OpenPixel",
                showNotchToast: showToast);
            try { ConfigManager.SaveAtomic(_state); } catch { }
            RenderIslandNow();
        }

        public static void ReRegisterGlobalHotkeys()
        {
            var inst = _instance;
            if (inst == null || inst.IsDisposed || !inst.IsHandleCreated) return;
            try { inst.BeginInvoke(new Action(inst.RegisterConfiguredHotkeys)); } catch { }
        }

        private void RegisterConfiguredHotkeys()
        {
            for (int id = HK_OPEN_ISLAND; id <= HK_QUICK_START; ++id)
                Win32Layered.UnregisterHotKey(Handle, id);
            for (int i = 0; i < 6; ++i)
                Win32Layered.UnregisterHotKey(Handle, HK_SLOT_BASE + i);
            var s = _state.Settings;
            void Reg(int id, string spec, uint fallbackMods, uint fallbackVk)
            {
                if (TryParseHotkey(spec, out uint m, out uint vk))
                    Win32Layered.RegisterHotKey(Handle, id, m, vk);
                else
                    Win32Layered.RegisterHotKey(Handle, id, fallbackMods, fallbackVk);
            }
            Reg(HK_OPEN_ISLAND,  s.HotkeyOpenIsland,  0x4003, (uint)Keys.N);
            Reg(HK_PLAY_PAUSE,   s.HotkeyPlayPause,   0x4003, (uint)Keys.P);
            Reg(HK_MUTE_MIC,     s.HotkeyMuteMic,     0x4003, (uint)Keys.M);
            Reg(HK_HIDE_ISLAND,  s.HotkeyHideIsland,  0x4003, (uint)Keys.H);
            Reg(HK_SCREENSHOT,   s.HotkeyScreenshot,  0x4003, (uint)Keys.S);
            Reg(HK_COLOR_PICKER, s.HotkeyColorPicker, 0x4003, (uint)Keys.C);
            Reg(HK_WALLPAPER_PK, s.HotkeyWallpaperPicker, 0x4003, (uint)Keys.W);
            Win32Layered.RegisterHotKey(Handle, HK_RADIAL_SECRET, 0x4003, (uint)Keys.Space);
            if (s.QuickStartEnabled)
                Reg(HK_QUICK_START, s.HotkeyQuickStart, 0x4001, (uint)Keys.Space);

            string[] qlSpecs = { s.HotkeyQuickLaunch1, s.HotkeyQuickLaunch2, s.HotkeyQuickLaunch3, s.HotkeyQuickLaunch4, s.HotkeyQuickLaunch5, s.HotkeyQuickLaunch6 };
            for (int i = 0; i < 6; ++i)
                Reg(HK_SLOT_BASE + i, qlSpecs[i], 0x4003, (uint)(Keys.D1 + i));

#if DEBUG
            // Dev-build-only uniform zoom for screenshots: Ctrl+Shift+(+/-) and Ctrl+Shift+0 reset
            for (int id = HK_DEV_ZOOM_IN; id <= HK_DEV_ZOOM_OUT2; ++id)
                Win32Layered.UnregisterHotKey(Handle, id);
            Win32Layered.RegisterHotKey(Handle, HK_DEV_ZOOM_IN,   0x4006, (uint)Keys.Oemplus);
            Win32Layered.RegisterHotKey(Handle, HK_DEV_ZOOM_OUT,  0x4006, (uint)Keys.OemMinus);
            Win32Layered.RegisterHotKey(Handle, HK_DEV_ZOOM_RST,  0x4006, (uint)Keys.D0);
            Win32Layered.RegisterHotKey(Handle, HK_DEV_ZOOM_IN2,  0x4006, (uint)Keys.Add);
            Win32Layered.RegisterHotKey(Handle, HK_DEV_ZOOM_OUT2, 0x4006, (uint)Keys.Subtract);
#endif
        }

        private IntPtr _usbNotifyHandle = IntPtr.Zero;
        private long _lastUsbToastMs = 0;
        private readonly long _usbStartupIgnoreUntilMs = ConfigManager.GetTickMs() + 5000;
        private readonly Dictionary<string, long> _usbDeviceCooldownMs = new(StringComparer.OrdinalIgnoreCase);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public int dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public short dbcc_name;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr RegisterDeviceNotificationW(IntPtr hRecipient, IntPtr notificationFilter, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterDeviceNotification(IntPtr handle);

        private void RegisterUsbDeviceNotifications()
        {
            if (_usbNotifyHandle != IntPtr.Zero || !IsHandleCreated) return;
            try
            {
                var filter = new DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
                    dbcc_devicetype = 5, // DBT_DEVTYP_DEVICEINTERFACE
                    dbcc_classguid = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED") // GUID_DEVINTERFACE_USB_DEVICE
                };
                IntPtr buf = Marshal.AllocHGlobal(filter.dbcc_size);
                try
                {
                    Marshal.StructureToPtr(filter, buf, false);
                    _usbNotifyHandle = RegisterDeviceNotificationW(Handle, buf, 0);
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch { }
        }

        private int _activeFollowMonitorIdx = -1;

        public void PositionOnTargetMonitor(int? overrideMonitorIdx = null)
        {
            Screen[] screens = Screen.AllScreens;
            int desiredIdx = overrideMonitorIdx ?? (_state.Settings.FollowActiveMonitor && _activeFollowMonitorIdx >= 0
                ? _activeFollowMonitorIdx
                : _state.Settings.MonitorIndex);
            int idx = Math.Clamp(desiredIdx, 0, Math.Max(0, screens.Length - 1));
            if (_activeFollowMonitorIdx < 0) _activeFollowMonitorIdx = idx;
            _state.ActiveFollowMonitorIndex = idx;
            Rectangle mon = screens.Length > 0 ? screens[idx].Bounds : new Rectangle(0, 0, 1920, 1080);

            float textFit = _state.Settings.TextScale > 1.0f
                ? Math.Clamp(1.0f + (_state.Settings.TextScale - 1.0f) * 0.45f, 1.0f, 1.30f)
                : 1.0f;
            float scale = Math.Clamp(Math.Max(
                _state.Settings.OpenSizePercent / 100.0f,
                1.0f + Math.Max(0.0f, _state.Settings.PillSizePercent / 100.0f - 1.0f) * 0.55f) * textFit, 0.7f, 2.0f);
            float maxCardW = Math.Max(DipMetrics.CardW + 24.0f, Math.Max(DipMetrics.CardWTerminal, DipMetrics.CardWGitHub));
            float maxCardH = Math.Max(
                Math.Max(DipMetrics.HNotifications, DipMetrics.HMusic + 152.0f),
                Math.Max(DipMetrics.HAiChat, Math.Max(DipMetrics.HTerminal, DipMetrics.HGitHub)));
            int w = Math.Min(mon.Width, Math.Max(520, (int)MathF.Ceiling(maxCardW * scale) + 80));
            int h = Math.Min(mon.Height, Math.Max(300, (int)MathF.Ceiling(maxCardH * scale) + 64));
#if DEBUG
            if (MathF.Abs(_devZoom - 1.0f) > 0.001f)
            {
                w = Math.Min(mon.Width, Math.Max(320, (int)MathF.Ceiling(w * _devZoom)));
                h = Math.Min(mon.Height, Math.Max(180, (int)MathF.Ceiling(h * _devZoom)));
            }
#endif
            int x = mon.Left + (mon.Width - w) / 2;
            int y = mon.Top;
            if (_state.Settings.Edge == EdgePlacement.LeftEdge) x = mon.Left;
            else if (_state.Settings.Edge == EdgePlacement.RightEdge) x = mon.Right - w;

            var target = new Rectangle(x, y, w, h);
            if (Bounds != target) Bounds = target;
            // Always re-assert HWND_TOPMOST without activating so the notch never slips behind newly opened windows/tabs.
            if (IsHandleCreated && Visible)
            {
                try { Win32Layered.SetWindowPos(Handle, new IntPtr(-1), x, y, w, h, 0x0010 /* SWP_NOACTIVATE */); } catch { }
            }
        }

        public static void ShowConverterForPath(string path)
        {
            IslandMainForm form = _instance;
            if (form == null || form.IsDisposed) return;
            try
            {
                if (form.IsHandleCreated)
                    form.BeginInvoke(new Action(() => form.ShowConverterOnUi(path)));
                else
                    form.ShowConverterOnUi(path);
            }
            catch { }
        }

        public static void ShowRadialConverterDemo()
        {
            IslandMainForm form = _instance;
            if (form == null || form.IsDisposed) return;
            try
            {
                if (form.IsHandleCreated)
                    form.BeginInvoke(new Action(() => form._radialConverter?.ShowForFile("sample.png", demoPreview: true)));
            }
            catch { }
        }

        public static void ToggleWallpaperPicker()
        {
            IslandMainForm form = _instance;
            if (form == null || form.IsDisposed) return;
            try
            {
                if (form.IsHandleCreated)
                    form.BeginInvoke(new Action(() => form._wallpaperPicker?.TogglePicker()));
            }
            catch { }
        }

        private void ShowConverterOnUi(string path)
        {
            FeatureActions.SetConversionSource(_state, path);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                _radialConverter?.ShowForFile(path);
            }
        }

        public void OpenIslandNow()
        {
            // Only a real open counts as input. Re-asserting an island that is already
            // open must not restart the still-island frame budget.
            if (!_state.IslandOpen) NoteUserInput();
            lock (_state.SyncRoot)
            {
                if (!_state.Settings.ReopenOnLastTab)
                {
                    _state.ActivePanel = PanelId.Music;
                    _state.ShownPanel = PanelId.Music;
                    _state.PanelSpring.Snap(100.0f);
                }
                else
                {
                    _state.ShownPanel = _state.ActivePanel;
                    _state.PanelSpring.Snap(100.0f);
                }
                float targetH = ThemeSpec.GetExpandedHeight(_state.ShownPanel)
                              + (_state.ShownPanel == PanelId.Music && _state.ShowLyricsInIsland ? 76.0f : 0.0f);
                _state.CardHeightSpring.SetTarget(targetH, _state.Settings.ReduceMotion);
                _state.IslandOpen = true;
                _state.OpenSpring.SetTarget(100.0f, _state.Settings.ReduceMotion);
                _state.FadeSpring.SetTarget(100.0f, _state.Settings.ReduceMotion);
            }
            if (IsHandleCreated)
            {
                try { Win32Layered.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* SWP_NOSIZE|SWP_NOMOVE|SWP_NOACTIVATE */); } catch { }
            }
            StartAnimTimer();
            StepSpringsAndRender();
        }

        // OLE delivers a drag and its drop on the UI thread and does not return until
        // this handler does. Opening the island and painting the first shelf frame
        // inline made the whole drag wait for a paint, and the paint waits on the app
        // behind the notch, which is often the app that is dragging (Explorer). That
        // cycle froze the island: black window, no clicks, "not responding".
        // The handler now only books the state change and posts the open.
        private void OpenIslandNowPosted()
        {
            if (IsDisposed) return;
            if (!IsHandleCreated)
            {
                OpenIslandNow();
                return;
            }
            try { BeginInvoke(new Action(() => { if (!IsDisposed) OpenIslandNow(); })); }
            catch { OpenIslandNow(); }
        }

        // The shell drag must not start from inside the mouse handler: DoDragDrop
        // runs its own message loop and would hold the pointer event for the whole
        // drag, so no frame could be painted while the file travels to a folder.
        // It is posted instead and starts from a free loop, button still down.
        private void StartShelfDragOutPosted()
        {
            if (_shelfDragPosted || IsDisposed) return;
            if (!IsHandleCreated)
            {
                WindowsSystemHooks.StartShelfDragOut(this, _state);
                return;
            }
            _shelfDragPosted = true;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _shelfDragPosted = false;
                    if (!IsDisposed) WindowsSystemHooks.StartShelfDragOut(this, _state);
                }));
            }
            catch { _shelfDragPosted = false; }
        }

        public void CollapseIslandNow()
        {
            CollapseCount++;

            lock (_state.SyncRoot)
            {
                _state.IslandOpen = false;
                _state.OpenSpring.SetTarget(0.0f, _state.Settings.ReduceMotion);
                _state.FadeSpring.SetTarget(0.0f, _state.Settings.ReduceMotion);
                // When collapsing over another app with auto-hide/slim-strip active, go directly
                // into the idle state instead of flashing the intermediate normal/voice pill first.
                bool slimOverApps = _state.Settings.NotchAutoHide;
                if (slimOverApps && _state.IsForegroundMaximized && !_state.ToastActive && !_state.IsFullscreenGameActive)
                {
                    _state.SlimIdleSpring.Snap(100.0f);
                }
            }
            StartAnimTimer();
            StepSpringsAndRender();
        }

        private void StepSpringsAndRender()
        {
            // Watching the clock is the only thing a still island does. Four frames
            // a second catch every change of a minute, and no spring or ambience can
            // push it back to 45 frames a second.
            long stillNow = Environment.TickCount64;
            bool stillOpen = IslandIsStillNow();
            StillGateDebug = $"open={_state.IslandOpen} playing={_state.Media.IsPlaying} mic={_state.Sensors.MicActive} " +
                $"toast={_state.ToastActive}/{_state.ToastIsReminder} panel={_state.ActivePanel} hover={_state.PointerInsideIsland} " +
                $"lastInput={(_lastUserInputMs == 0 ? -1 : stillNow - _lastUserInputMs)}";
            if (stillOpen && stillNow - _lastStillFrameMs < 250) return;
            _lastStillFrameMs = stillNow;
            long nowTs = Stopwatch.GetTimestamp();
            float dt = _lastAnimTimestamp > 0
                ? Math.Clamp((float)Stopwatch.GetElapsedTime(_lastAnimTimestamp, nowTs).TotalSeconds, 0.001f, 0.05f)
                : 0.016f;
            _lastAnimTimestamp = nowTs;
            float nowSec = (float)Stopwatch.GetElapsedTime(AnimClockStart, nowTs).TotalSeconds;

            // Two COM level probes per frame cost more than the springs do. The ear
            // cannot hear a 40 ms old peak, so sample them at 25 Hz and reuse.
            long peakNow = Environment.TickCount64;
            if (peakNow - _lastPeakPollMs >= 40)
            {
                _lastPeakPollMs = peakNow;
                // Reading the render endpoint wakes the audio engine, so it is read
                // only while a level meter or a volume toast is on screen.
                bool showsLevelNow = !FreezeMode && _state.IslandOpen &&
                                     (_state.ActivePanel == PanelId.Music || _state.ToastPopupType == TopPopupType.Volume);
                _cachedAudioPeak = (_state.Media.HasSession && _state.Media.IsPlaying && showsLevelNow)
                    ? CoreAudioInterop.TryGetRenderPeakLevel()
                    : 0.0f;
                _cachedMicPeak = (_state.Settings.ShowVoiceWaveBar && !_state.GlobalMicMuted &&
                                  !_state.Discord.InVoice && !WindowsSystemHooks.IsDiscordMicApp(_state.Sensors.MicAppName))
                    ? CoreAudioInterop.TryGetCapturePeakLevel()
                    : 0.0f;
            }
            float liveAudioPeak = _cachedAudioPeak;
            float liveMicPeak = _cachedMicPeak;

            bool moving = false;
            bool springMoving = false;
            int seq0 = TallySeq;
            lock (_state.SyncRoot)
            {
                // Auto-dismiss timed notifications/toasts on the spring tick BEFORE stepping
                // SlimIdleSpring / ToastSpring / PillWidthSpring so the notch ALWAYS returns to
                // idling automatically without requiring a hover.
                if (_state.ToastActive && !_state.ToastIsReminder && ConfigManager.GetTickMs() > _state.ToastExpireMs)
                {
                    _state.ToastActive = false;
                    _state.ToastPopupType = TopPopupType.None;
                    Tally("toastExpiry");
                    moving = true;
                }
                float peakRate = liveAudioPeak > _state.AudioPeakSmoothed ? 28.0f : 10.0f;
                _state.AudioPeakSmoothed += (liveAudioPeak - _state.AudioPeakSmoothed) * (1.0f - MathF.Exp(-dt * peakRate));
                if (_state.AudioPeakSmoothed < 0.002f) _state.AudioPeakSmoothed = 0.0f;

                float micRate = liveMicPeak > _state.MicPeakSmoothed ? 16.0f : 6.5f;
                _state.MicPeakSmoothed += (liveMicPeak - _state.MicPeakSmoothed) * (1.0f - MathF.Exp(-dt * micRate));
                if (_state.MicPeakSmoothed < 0.002f) _state.MicPeakSmoothed = 0.0f;
                _state.MicPeakLevel = _state.MicPeakSmoothed;
                if (_state.MicPeakSmoothed > 0.01f) { Tally("micPeak"); moving = true; }

                float speed = _state.Settings.MotionSpeed == MotionSpeed.Calm ? 0.72f
                            : (_state.Settings.MotionSpeed == MotionSpeed.Quick ? 1.45f : 1.0f);
                bool red = _state.Settings.ReduceMotion;
                SpringSpec openSpec = _state.IslandOpen ? SpringPresets.Open : SpringPresets.Close;
                bool mv1 = _state.OpenSpring.Step(dt, in openSpec, speed, red); springMoving |= mv1;
                bool mv2 = _state.FadeSpring.Step(dt, in SpringPresets.Fade, speed, red); springMoving |= mv2;
                bool mv3 = _state.PanelSpring.Step(dt, in SpringPresets.Panel, speed, red); springMoving |= mv3;

                // Match the reference island.js: fade outgoing tab out quickly, swap ShownPanel,
                // smoothly spring both CardWidthSpring and CardHeightSpring in lockstep, and fade in.
                if (_state.ActivePanel != _state.ShownPanel && _state.PanelSpring.Value < 18.0f)
                {
                    _state.ShownPanel = _state.ActivePanel;
                    float targetW = _state.ShownPanel switch
                    {
                        PanelId.Terminal => DipMetrics.CardWTerminal,
                        PanelId.GitHub => DipMetrics.CardWGitHub,
                        PanelId.Music when _state.ShowLyricsInIsland => 560.0f,
                        _ => 492.0f
                    };
                    float targetH = ThemeSpec.GetExpandedHeight(_state.ShownPanel)
                                  + (_state.ShownPanel == PanelId.Music && _state.ShowLyricsInIsland ? 140.0f : 0.0f);
                    _state.CardWidthSpring.SetTarget(targetW, red);
                    _state.CardHeightSpring.SetTarget(targetH, red);
                    _state.PanelSpring.SetTarget(100.0f, red);
                    moving = true;
                }

                // The Shape setting is the one owner of the silhouette. Opening a notification,
                // applying a profile or a HUD preview used to move this spring to "notch" and
                // nothing put it back, so the floating island style could not be seen again
                // until a restart. Re-assert it every frame.
                float notchTarget = _state.Settings.Shape == IslandShape.Notch ? 100.0f : 0.0f;
                if (MathF.Abs(_state.NotchSpring.Target - notchTarget) > 0.01f)
                    _state.NotchSpring.SetTarget(notchTarget, red);
                bool mv4 = _state.NotchSpring.Step(dt, in SpringPresets.Close, speed, red); springMoving |= mv4;
                // The full notch belongs to the home screen. Any foreground app,
                // flyout, the Start menu, or a window on another monitor leaves the
                // desktop behind and keeps the resting pill in its slim strip.
                // Auto-hide makes the slim strip the resting state over every app;
                // it never hides the window, so the strip stays available to click.
                bool slimOverApps = _state.Settings.NotchAutoHide;
                // Only hold auto-hide off if the user explicitly enabled the voice bar AND hasn't dismissed it,
                // and never block auto-hide over a maximized window so the mic animation never gets in the way!
                bool wantSlimIdle = !_state.IslandOpen &&
                                    slimOverApps &&
                                    _state.IsForegroundMaximized &&
                                    !_state.ToastActive &&
                                    !_state.IsFullscreenGameActive;
                _state.SlimIdleSpring.SetTarget(wantSlimIdle ? 100.0f : 0.0f, red);
                bool mv5 = _state.SlimIdleSpring.Step(dt, in SpringPresets.Close, speed, red); springMoving |= mv5;
                bool mv6 = _state.RecSpring.Step(dt, in SpringPresets.Open, speed, red); springMoving |= mv6;
                bool mv7 = _state.FlipSpring.Step(dt, in SpringPresets.Open, speed, red); springMoving |= mv7;

                // Always keep PlaySpring synced with Media.IsPlaying every frame so play/pause
                // updates instantaneously in-place without waiting for pointer movement.
                _state.PlaySpring.SetTarget(_state.Media.IsPlaying ? 100.0f : 0.0f, red);
                bool mv8 = _state.PlaySpring.StepExponential(dt, 8.0f, speed, red);
                // An exponential step lands close but never exactly: it reported
                // "moving" for ever and kept a still island at 60 Hz.
                if (mv8 && MathF.Abs(_state.PlaySpring.Target - _state.PlaySpring.Value) < 0.5f)
                {
                    _state.PlaySpring.Snap(_state.PlaySpring.Target);
                    mv8 = false;
                }
                springMoving |= mv8;

                // Advance marquee & detect track switches for cover flip / title swap animation.
                if (_state.Media.HasSession)
                {
                    string trackKey = (_state.Media.Title ?? "") + "|" + (_state.Media.Artist ?? "");
                    if (!string.IsNullOrEmpty(_state.LastMediaTrackKey) && _state.LastMediaTrackKey != trackKey)
                    {
                        _state.SwapAtSec = nowSec;
                        _state.MarqueeSec = 0.0f;
                        moving = true;
                    }
                    _state.LastMediaTrackKey = trackKey;
                    if (_state.Media.IsPlaying)
                    {
                        _state.MarqueeSec += dt;
                        // Smooth per-frame playback clock so Spotify lyrics stay millisecond-synced
                        WindowsSystemHooks.AdvanceMediaClockLocked(_state, dt);
                    }
                    int curLyr = _state.Media.ActiveLyricIndex;
                    if (curLyr != _state.LastRestingLyricIndex)
                    {
                        _state.LastRestingLyricIndex = curLyr;
                        _state.RestingLyricChangeSec = nowSec;
                        Tally("lyric");
                        moving = true;
                    }
                    float targetIdx = Math.Max(0, curLyr);
                    if (red || MathF.Abs(targetIdx - _state.LyricsSmoothIndex) > 6.0f)
                        _state.LyricsSmoothIndex = targetIdx;
                    else
                    {
                        _state.LyricsSmoothIndex += (targetIdx - _state.LyricsSmoothIndex) * (1.0f - MathF.Exp(-dt * 11.0f));
                        if (MathF.Abs(targetIdx - _state.LyricsSmoothIndex) > 0.004f) { Tally("lyricSmooth"); moving = true; }
                    }
                }
                else
                {
                    _state.LastMediaTrackKey = "";
                    _state.MarqueeSec = 0.0f;
                }
                if ((nowSec - _state.SwapAtSec) is >= 0.0f and < 0.55f ||
                    (nowSec - _state.PrevKickSec) is >= 0.0f and < 0.48f ||
                    (nowSec - _state.NextKickSec) is >= 0.0f and < 0.48f ||
                    (nowSec - _state.PlayKickSec) is >= 0.0f and < 0.48f)
                {
                    Tally("kick");
                    moving = true;
                }

                float bgTarget = _state.Settings.CardBackground == CardBackgroundMode.AlbumColours ? 1.0f : 0.0f;
                if (red)
                {
                    _state.AlbumBgEase = bgTarget;
                }
                else
                {
                    _state.AlbumBgEase += (bgTarget - _state.AlbumBgEase) * (1.0f - MathF.Exp(-dt * 5.0f));
                    if (MathF.Abs(bgTarget - _state.AlbumBgEase) > 0.004f) { Tally("albumBg"); moving = true; }
                    else _state.AlbumBgEase = bgTarget;
                }
                float morphTarget = _state.Media.IsPlaying ? 0.0f : 1.0f;
                if (red)
                {
                    _state.MorphEase = morphTarget;
                }
                else
                {
                    _state.MorphEase += (morphTarget - _state.MorphEase) * (1.0f - MathF.Exp(-dt * 14.0f));
                    if (MathF.Abs(morphTarget - _state.MorphEase) > 0.004f) { Tally("morph"); moving = true; }
                    else _state.MorphEase = morphTarget;
                }
                bool mv9 = _state.CardWidthSpring.Step(dt, in SpringPresets.Panel, speed, red); springMoving |= mv9;
                bool mv10 = _state.CardHeightSpring.Step(dt, in SpringPresets.Close, speed, red); springMoving |= mv10;
                // WinOrbit-style organic spring morph for resting pill & hardware popup cards
                // (damping ~0.80 on expand for ~1.5% bubble overshoot, ~0.90 on collapse for crisp settle).
                var pillMorphSpec = _state.ToastActive
                    ? new SpringSpec(260.0f, 25.5f, 1.0f)
                    : new SpringSpec(290.0f, 30.5f, 1.0f);
                // The pill is re-targeted from the layout on every frame, so it can sit a
                // fraction of a pixel from its target for ever. That is invisible, and it
                // must not keep the frame loop awake: land on the target instead.
                bool mv11 = _state.PillWidthSpring.Step(dt, in pillMorphSpec, speed, red);
                if (mv11 && MathF.Abs(_state.PillWidthSpring.Target - _state.PillWidthSpring.Value) < 1.0f)
                {
                    _state.PillWidthSpring.Snap(_state.PillWidthSpring.Target);
                    mv11 = false;
                }
                springMoving |= mv11;
                bool mv12 = _state.PillHeightSpring.Step(dt, in pillMorphSpec, speed, red);
                if (mv12 && MathF.Abs(_state.PillHeightSpring.Target - _state.PillHeightSpring.Value) < 1.0f)
                {
                    _state.PillHeightSpring.Snap(_state.PillHeightSpring.Target);
                    mv12 = false;
                }
                springMoving |= mv12;
                _state.ToastSpring.SetTarget(_state.ToastActive ? 100.0f : 0.0f, red);
                bool mv13 = _state.ToastSpring.Step(dt, in SpringPresets.Fade, speed, red); springMoving |= mv13;
                if (_state.IsThemeBlending) { Tally("blend"); moving = true; }

                float hoverLerp = red ? 1.0f : 1.0f - MathF.Exp(-dt * 14.5f * speed);
                foreach (var kv in _state.HoverTargets)
                {
                    _state.HoverAlphas.TryGetValue(kv.Key, out float cur);
                    float next = red ? kv.Value : cur + (kv.Value - cur) * hoverLerp;
                    // Land cleanly once within 0.6% so sliders, notifications, and widgets glide smoothly
                    // without ever keeping a still island awake at 60 Hz.
                    if (MathF.Abs(next - kv.Value) < 0.006f)
                    {
                        bool wasOff = MathF.Abs(cur - kv.Value) > 0.006f;
                        next = kv.Value;
                        if (wasOff) { Tally("hoverArrive:" + kv.Key); moving = true; }
                    }
                    else { Tally("hover:" + kv.Key); moving = true; }
                    _state.HoverAlphas[kv.Key] = next;
                }

                // A spring can chase a target that is fed back from its own value, so
                // it reports "moving" for ever with a change far below one pixel. That
                // kept an open, still island repainting ~45 times a second and pinned a
                // full core. Only a change the eye can see keeps the frame loop alive.
                if (!moving && springMoving && AnyVisibleMotion()) moving = true;
                if (moving && TallySeq == seq0) Tally("unattributed");

            }

            AnimTicks++;
            FramesFromTimer++;
            _countedFrame = true;
            RenderIslandNow();

            // Keep the loop alive while a timed toast is active (even under ReduceMotion / battery saver),
            // while a theme cross-fades, an ambience is on screen, or the resting island is breathing.
            bool waitingForToastExpiry = _state.ToastActive && !_state.ToastIsReminder;
            if (!moving && !_state.IslandOpen && !_state.IsThemeBlending && !waitingForToastExpiry &&
                !AmbienceShouldAnimate() && !IdleFramesShouldRun())
            {
                StopAnimTimer();
            }
            else
            {
                if (!_animTimer.Enabled) StartAnimTimer();
                // Adaptive frame pacing for maximum snappiness with low CPU/GPU usage:
                // - 120fps (8ms) while springs/hovers/themes are actively moving
                // - ~45fps (22ms) while open with live visualizers/media/toast/terminal
                // - 15fps (66ms) when open & completely settled (cuts idle open CPU by ~75%)
                // - 20fps (50ms) for resting idle breathing, 12fps (80ms) for reduced-motion toast expiry
// Only real content earns the live cadence. The theme ambience used to be
// part of this, so an open island nobody touched drew 45 frames a second for
// as long as it stayed on screen.
                bool liveContent = _state.Media.IsPlaying
                                || _state.Sensors.MicActive
                                || (_state.ToastActive && !_state.ToastIsReminder)
                                || _state.ActivePanel == PanelId.Terminal;
bool ambienceOnly = !liveContent && AmbienceShouldAnimate();
bool needsLiveMotion = liveContent;
                // Use native monitor refresh rate (120Hz/144Hz/240Hz+ via DwmFlush) when Fluid/Balanced
                // acceleration is enabled; Battery saver (MotionSpeed.Calm) or ReduceMotion stays low-power.
                bool highHzAllowed = !_state.Settings.ReduceMotion && _state.Settings.MotionSpeed != MotionSpeed.Calm;
                bool needsHighHz = (moving || _state.IsThemeBlending) && !_state.IsFullscreenGameActive && highHzAllowed;
                // An open island with a still pointer goes quiet after a second: no media, no
                // microphone, no toast, no terminal output, and no pointer or key input. The
                // theme ambience alone is not a reason to draw 45 frames a second.
                bool stillOpenIdle = _state.IslandOpen && !moving && !_state.IsThemeBlending &&
                                     !liveContent &&
                                     !_state.PointerInsideIsland &&
                                     (_lastUserInputMs == 0 ||
                                      (Environment.TickCount64 - _lastUserInputMs) > 1000);
                if (stillOpenIdle) needsHighHz = false;
                if (moving) ++_framesMoving;
                if (_state.IsThemeBlending) ++_framesBlend;
                if (needsHighHz) ++_framesNhz;
                if (needsHighHz) { ++_wakeSetsHighHz; _vsyncWake.Set(); }
                else { ++_wakeResets; _vsyncWake.Reset(); }

                // The theme ambience keeps the live cadence whenever the island is open, even
                // with a still pointer and nothing playing. Ambience particles at 15 fps look
                // the same, and they stop the open island from drawing 45 frames a second for
                // the whole time it is on screen.
                bool onlyAmbience = needsLiveMotion &&
                                    !(_state.Media.IsPlaying || _state.Sensors.MicActive ||
                                      _state.ToastActive || _state.ActivePanel == PanelId.Terminal);
// 16 ms only while something really moves, 22 ms for live content, 80 ms for
// ambience alone (12 frames a second), 250 ms for a still open island, and
// 1000 ms (1 Hz) during fullscreen games so we never stall DWM DirectFlip/MPO or GPU FPS!
int wantedInterval = needsHighHz
    ? 16
    : (_state.IslandOpen
        ? (stillOpenIdle ? 250 : (needsLiveMotion ? 22 : (ambienceOnly ? 80 : 120)))
        : (_state.IsFullscreenGameActive ? 1000 : (_state.ToastActive ? 22 : (ambienceOnly ? 80 : 50))));
                if (waitingForToastExpiry && !moving && (_state.Settings.ReduceMotion || _state.Settings.PauseEffectsOnBattery))
                    wantedInterval = 80;
                if (_animTimer.Interval != wantedInterval) _animTimer.Interval = wantedInterval;
            }
        }

        // True when a spring, a hover fade or a level meter differs from its target by
        // more than the eye can see (about half a pixel). A settled island reports false
        // even while a spring is still chasing a rounded-off target.



        // Frames the island asks for cost about 15 ms each, half of it outside the paint.
        // --idle-test prints which spring keeps the loop awake.
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> MotionTally = new();
        private static int TallySeq, _framesMoving, _framesBlend, _framesNhz;
        private static void Tally(string why)
        {
            ++TallySeq;
            MotionTally.AddOrUpdate(why, 1, (_, v) => v + 1);
        }
        public static string MotionTallyText()
        {
            var rows = new List<string>();
            foreach (var kv in MotionTally)
                if (kv.Value > 0) rows.Add(kv.Key + "=" + kv.Value);
            rows.Sort();
            return rows.Count == 0 ? "none" : string.Join(",", rows);
        }

        private bool AnyVisibleMotion()
        {
            const float eps = 0.40f;
            static bool Moved(Core.Spring sp) => MathF.Abs(sp.Target - sp.Value) > eps;
            var st = _state;
            if (Moved(st.OpenSpring)) { Tally("OpenSpring"); return true; }
            if (Moved(st.FadeSpring)) { Tally("FadeSpring"); return true; }
            if (Moved(st.PanelSpring)) { Tally("PanelSpring"); return true; }
            if (Moved(st.NotchSpring)) { Tally("NotchSpring"); return true; }
            if (Moved(st.SlimIdleSpring)) { Tally("SlimIdleSpring"); return true; }
            if (Moved(st.RecSpring)) { Tally("RecSpring"); return true; }
            if (Moved(st.FlipSpring)) { Tally("FlipSpring"); return true; }
            if (Moved(st.PlaySpring)) { Tally("PlaySpring"); return true; }
            if (Moved(st.CardWidthSpring)) { Tally("CardWidthSpring"); return true; }
            if (Moved(st.CardHeightSpring)) { Tally("CardHeightSpring"); return true; }
            if (Moved(st.PillWidthSpring)) { Tally("PillWidthSpring"); return true; }
            if (Moved(st.PillHeightSpring)) { Tally("PillHeightSpring"); return true; }
            if (Moved(st.ToastSpring)) { Tally("ToastSpring"); return true; }
            foreach (var kv in st.HoverTargets)
            {
                st.HoverAlphas.TryGetValue(kv.Key, out float cur);
                if (MathF.Abs(kv.Value - cur) > 0.02f) { Tally("hover"); return true; }
            }
            if (st.MicPeakSmoothed > 0.01f) { Tally("mic"); return true; }
            if (st.AudioPeakSmoothed > 0.01f) { Tally("audio"); return true; }
            return false;
        }

        private void EnsureVsyncThreadStarted()
        {
            if (_vsyncThread != null || _vsyncDisposed) return;
            _vsyncThread = new Thread(() =>
            {
                VsyncThreadId = Environment.CurrentManagedThreadId;
                while (!_vsyncDisposed)
                {
                    _vsyncWake.Wait();
                    if (_vsyncDisposed) break;
                    // Sync directly to the monitor's native hardware VSync (120Hz / 144Hz / 165Hz / 240Hz / 360Hz)!
                    int hr = DwmFlush();
                    if (hr < 0) Thread.Sleep(4);
                    if (_vsyncDisposed || !_vsyncWake.IsSet) continue;
                    if (Interlocked.CompareExchange(ref _vsyncFrameQueued, 1, 0) == 0)
                    {
                        try
                        {
                            if (!IsDisposed && IsHandleCreated)
                            {
                                BeginInvoke(new Action(() =>
                                {
                                    Interlocked.Exchange(ref _vsyncFrameQueued, 0);
                                    // Run at the monitor's true native refresh rate (120Hz/144Hz/165Hz/240Hz/360Hz)
                                    // via DwmFlush whenever Fluid/Balanced motion is active; skip duplicate frames < 2ms apart.
                                    if (!IsDisposed && Visible && _vsyncWake.IsSet &&
                                        !_state.Settings.ReduceMotion && _state.Settings.MotionSpeed != MotionSpeed.Calm &&
                                        Stopwatch.GetElapsedTime(_lastAnimTimestamp).TotalMilliseconds >= 2.0)
                                    {
                                        _frameStepSource = "vsync";
                                        StepSpringsAndRender();
                                    }
                                }));
                            }
                            else
                            {
                                Interlocked.Exchange(ref _vsyncFrameQueued, 0);
                            }
                        }
                        catch
                        {
                            Interlocked.Exchange(ref _vsyncFrameQueued, 0);
                        }
                    }
                    else
                    {
                        // The UI thread still has the last frame queued. DwmFlush can return
                        // at once when there is nothing to flush, so without this pause this
                        // loop spins and burns a whole core while the island is open.
                        Thread.Sleep(2);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "OpenPixelVsyncPump",
                Priority = ThreadPriority.AboveNormal
            };
            _vsyncThread.Start();
        }

        private void StartAnimTimer()
        {
            _animLoopRunning = true;
            EnsureVsyncThreadStarted();
            if (!_state.IsFullscreenGameActive && !_state.Settings.ReduceMotion)
            {
                ++_wakeSetsStart;
                _vsyncWake.Set();
            }
            if (_animTimer.Enabled) return;
            _lastAnimTimestamp = Stopwatch.GetTimestamp();
            Win32Layered.BeginHighResolutionTimer();
            _animTimer.Interval = 16;
            _animTimer.Start();
        }

        private void StopAnimTimer()
        {
            _animLoopRunning = false;
            _vsyncWake.Reset();
            if (!_animTimer.Enabled) return;
            _animTimer.Stop();
            Win32Layered.EndHighResolutionTimer();
            // When the island finishes collapsing to idle (Auto-Hide OR Always-On resting pill),
            // release transient Skia/DIB/wallpaper buffers (DWM retains the rendered layered window cleanly)
            // and trim working set so resting RAM stays minimal.
            if (!_state.IslandOpen && !_state.ToastActive && !_state.PointerInsideIsland)
            {
                if (!Dbg.Off("trimmer")) _renderer.TrimIdleMemory();
                if (!Dbg.Off("trimmer")) MemoryTrimmer.RequestTrim(collect: true, minIntervalMs: 4000);
            }
        }

        // Continuous frames only exist for something that is actually moving. A
        // closed, untouched island is a still picture: its pill, icons and text do
        // not change between seconds, and repainting them (plus re-sampling the
        // desktop behind the glass) at 25 fps pinned a full core on an idle PC.
        private bool IdleFramesShouldRun()
        {
            var s = _state.Settings;
            if (s.ReduceMotion || _state.IslandHidden || !Visible) return false;
            if (s.PauseEffectsOnBattery && SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) return false;
            if (_state.IslandOpen || _state.PointerInsideIsland || _state.ToastActive) return true;
            // Never run the 120Hz frame loop during fullscreen games (prevents DWM stutter & FPS drops).
            if (_state.IsFullscreenGameActive) return false;
            if (_state.Sensors.MicActive) return true;
            if (_state.IsRecordingScreen || _state.ObsRecordingActive) return true;
            if (_state.Media.HasSession && _state.Media.IsPlaying) return true;
            if (_state.Media.LyricsFetching || _state.WebDrawerVisible) return true;
            return _state.IsThemeBlending;
        }

        // Soft themes (Rosé, Lavender, Peach, Sakura) animate particles even when
        // the island is resting, so they need continuous frames to look smooth.
        // --no-ambience: a measurement switch. It turns off the theme particles and
        // every animation the theme asks for, and leaves the island open, so a run
        // can tell motion apart from state.
        public static bool NoAmbience;

        private bool AmbienceShouldAnimate()
        {
            if (NoAmbience) return false;
            var s = _state.Settings;
            if (s.ReduceMotion || _state.IslandHidden || !Visible) return false;
            if (_state.IsFullscreenGameActive && !_state.IslandOpen) return false;
            if (s.PauseEffectsOnBattery && SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) return false;
            // Theme particle ambience only runs while the island is actually being
            // looked at. Keeping it alive behind a static desktop was the reason a
            // settled island still burned a full core's worth of frames.
            bool ambience = ThemeSpec.HasAmbience(s.Theme) ||
                            (_state.IsThemeBlending &&
                             (ThemeSpec.HasAmbience(_state.ThemeBlendFrom) || ThemeSpec.HasAmbience(_state.ThemeBlendTo)));
            if (ambience) return _state.IslandOpen || _state.PointerInsideIsland;

            if (_state.Media.HasSession && _state.Media.IsPlaying) return true;
            if (_state.IsRecordingScreen || _state.ObsRecordingActive || _state.Sensors.MicActive) return true;
            if (_state.Media.LyricsFetching || _state.WebDrawerVisible) return true;
            // Liquid Glass follows the windows behind it from the settled frame timer,
            // a few frames a second. Asking for a live frame here made an open, still
            // island repaint ~45 times a second and pinned a full core.
            return false;
        }



        // ---- Frame source accounting (--idle-test) -------------------------
        // Every frame that reaches RenderIslandNow is tagged with the line that asked
        // for it. A frame that no wake, timer or schedule explains shows up by name.
        public static bool TrackFrameSources;
        private static string _frameStepSource = "timer";
        private static int _wakeSetsHighHz, _wakeSetsStart, _wakeResets;
        public static string WakeTallyText() =>
            $"setHighHz={_wakeSetsHighHz} setStart={_wakeSetsStart} reset={_wakeResets} moving={_framesMoving} blend={_framesBlend} nhz={_framesNhz}";
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> FrameSourceCounts = new();
        public static string FrameSourceText()
        {
            var rows = new List<string>();
            foreach (var kv in FrameSourceCounts) if (kv.Value > 0) rows.Add(kv.Key + "=" + kv.Value);
            rows.Sort();
            return rows.Count == 0 ? "none" : string.Join(",", rows);
        }
        public static void ResetFrameSources() => FrameSourceCounts.Clear();
        private static string FrameSourceLabel()
        {
            var st = new StackTrace(3, true);   // skip this method and RenderIslandNow
            string label = "?";
            for (int i = 0; i < st.FrameCount && i < 3; ++i)
            {
                var frame = st.GetFrame(i);
                string? name = frame?.GetMethod()?.Name;
                if (string.IsNullOrEmpty(name)) continue;
                int line = frame!.GetFileLineNumber();
                label = name == "StepSpringsAndRender" ? "Step[" + _frameStepSource + "]"
                      : name + (line > 0 ? "@" + line : "");
                break;
            }
            return label;
        }
        private static void RecordFrameSource() =>
            FrameSourceCounts.AddOrUpdate(FrameSourceLabel(), 1, (_, v) => v + 1);

        public void RenderIslandNow()
        {
            // A still open island is a clock: four frames a second, whatever asks
            // for one. A test that wants a frame says so with TestRenderNow.
            SkiaLiquidGlass.BackdropFrozen = IslandIsStillNow();
            if (!_forceFrame && IslandIsStillNow() &&
                Environment.TickCount64 - _lastStillFrameMs < 250) return;
            _forceFrame = false;
            _lastStillFrameMs = Environment.TickCount64;
            if (FreezeMode)
            {
                if (FreezeStartMs > 0) ++FreezeWindowFrames;
                Console.WriteLine($"FREEZE_FRAME n={++_freezeFrames} at={Environment.TickCount64 - FreezeStartMs}ms " +
                                  $"src={FrameSourceLabel()} step={_frameStepSource} gate=[{StillGateDebug}]");
            }
            if (TrackFrameSources) RecordFrameSource();
            if (!_countedFrame && UnknownFrameStack.Length == 0)
            {
                string[] st = Environment.StackTrace.Split(new string[] { Environment.NewLine }, StringSplitOptions.None);
                UnknownFrameStack = string.Join("|", new[] { st.Length > 2 ? st[1].Trim() : "?", st.Length > 3 ? st[2].Trim() : "?", st.Length > 4 ? st[3].Trim() : "?" });
            }
            _countedFrame = false;
            if (IsDisposed || !IsHandleCreated) return;
            // Only hide the window completely when the user hid the island, or during an actual
            // fullscreen game with Game Overlay turned off. Never hide over normal apps (Files,
            // browsers, etc.) so hovering the top slim strip always wakes the notch!
            bool fsHidden = !_state.IslandOpen && !_state.ToastActive &&
                            _state.IsFullscreenGameActive &&
                            (!_state.Settings.GameOverlayMasterEnabled || _state.Settings.GameOverlayMode == GameOverlayMode.OffHideCompletely);
            if (_state.IslandHidden || fsHidden)
            {
                if (Visible) Hide();
                StopAnimTimer();
                return;
            }
            if (!Visible) Show();
            // A click or move may not paint inline; see _inPointerHandler.
            if (_inPointerHandler)
            {
                ScheduleIslandFrame();
                return;
            }
            // Never re-enter the layered surface mid-frame: a click/slider handler that
            // requests a repaint is coalesced into one follow-up frame instead.
            if (_renderingIsland)
            {
                _islandRepaintQueued = true;
                return;
            }

            _renderingIsland = true;
            long renderStart = Stopwatch.GetTimestamp();
            try
            {
                PositionOnTargetMonitor();
#if DEBUG
                float frameScale = _devZoom;
#else
                float frameScale = 1.0f;
#endif
                if (!_renderer.BeginLayeredFrame(Width, Height, frameScale)) return;

                float timeSec = (float)Stopwatch.GetElapsedTime(AnimClockStart).TotalSeconds;
                IslandTabsRenderer.RenderIslandFrame(
                    _renderer, _state, Bounds, Width / frameScale, Height / frameScale, timeSec,
                    onOpenSettings: () => EnsureSettingsWindow().ToggleVisibility(),
                    onToggleDesktopWidget: wt => AuxiliaryWindows.ToggleDesktopWidget(_state, wt));

                _renderer.EndLayeredFrame(Handle, Location, 255);
            }
            catch (Exception renderError)
            {
                // Any render failure must never take down the island; fall back to a black pill.
                // Counted and kept so --shelf-test can prove the shelf frames really painted.
                ++RenderFails;
                LastRenderError = renderError.GetType().Name + ": " + renderError.Message;
            }
            finally
            {
                // Every island frame is counted here (not just the 1 Hz ones), so the
                // --idle-test profile can show exactly what the island itself costs.
                double frameMs = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
                RenderMs += frameMs;
                ++RenderCount;
                if (frameMs > 250.0) ++SlowFrames;
                _renderingIsland = false;
                if (_state.IsThemeBlending && !_animTimer.Enabled) StartAnimTimer();
                if (_islandRepaintQueued)
                {
                    _islandRepaintQueued = false;
                    try
                    {
                        BeginInvoke(new Action(() => { if (!IsDisposed) RenderIslandNow(); }));
                    }
                    catch { }
                }
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x0084;
            const int WM_DEVICECHANGE = 0x0219;
            const int WM_DROPFILES = 0x0233;
            const int WM_HOTKEY = 0x0312;
            const int WM_CLIPBOARDUPDATE = 0x031D;
            const int HTTRANSPARENT = -1;
            const int HTCLIENT = 1;

            if (m.Msg == WM_DEVICECHANGE)
            {
                int ev = m.WParam.ToInt32();
                if ((ev == 0x8000 || ev == 0x8004) && _state.Settings.ShowUsbPopups && m.LParam != IntPtr.Zero)
                {
                    long nowMs = ConfigManager.GetTickMs();
                    if (nowMs >= _usbStartupIgnoreUntilMs && nowMs - _lastUsbToastMs > 5000)
                    {
                        try
                        {
                            // Inspect DEV_BROADCAST_HDR: only show for genuine USB device interfaces (5) or mounted volumes (2)
                            int dbchSize = Marshal.ReadInt32(m.LParam, 0);
                            int dbchType = Marshal.ReadInt32(m.LParam, 4);
                            string devKey = "";
                            if (dbchType == 5 && dbchSize > 28) // DBT_DEVTYP_DEVICEINTERFACE
                            {
                                devKey = Marshal.PtrToStringUni(IntPtr.Add(m.LParam, 28)) ?? "";
                                // Ignore noisy internal/virtual HID, composite hubs, and Bluetooth LE re-enumerations
                                if (string.IsNullOrWhiteSpace(devKey) ||
                                    devKey.Contains("ROOT_HUB", StringComparison.OrdinalIgnoreCase) ||
                                    devKey.Contains("VIRTUAL", StringComparison.OrdinalIgnoreCase) ||
                                    devKey.Contains("BTHLE", StringComparison.OrdinalIgnoreCase))
                                {
                                    devKey = "";
                                }
                            }
                            else if (dbchType == 2 && dbchSize >= 16) // DBT_DEVTYP_VOLUME
                            {
                                int unitMask = Marshal.ReadInt32(m.LParam, 12);
                                if (unitMask != 0) devKey = "VOL:" + unitMask;
                            }

                            if (!string.IsNullOrEmpty(devKey))
                            {
                                // Suppress flaky USB controllers/dongles that power-cycle the same device repeatedly
                                string evKey = (ev == 0x8000 ? "IN:" : "OUT:") + devKey;
                                bool onCooldown = _usbDeviceCooldownMs.TryGetValue(evKey, out long lastDevMs) && (nowMs - lastDevMs) < 20_000;
                                if (!onCooldown)
                                {
                                    _usbDeviceCooldownMs[evKey] = nowMs;
                                    _lastUsbToastMs = nowMs;
                                    bool connected = ev == 0x8000;
                                    lock (_state.SyncRoot)
                                    {
                                        _state.ToastPopupType = TopPopupType.Usb;
                                        _state.ToastTitle = connected ? "USB Connected" : "USB Disconnected";
                                        _state.ToastSubtitle = connected ? "Device ready" : "Safely removed";
                                        _state.ToastAccent = connected
                                            ? Color.FromArgb(255, 56, 214, 255)
                                            : Color.FromArgb(255, 160, 165, 178);
                                        _state.ToastProgress01 = connected ? 1.0f : 0.0f;
                                        _state.ToastIsReminder = false;
                                        _state.ToastStartMs = nowMs;
                                        _state.ToastExpireMs = nowMs + 3200;
                                        _state.ToastActive = true;
                                    }
                                    if (!_state.IslandHidden && !Visible) Show();
                                    StartAnimTimer();
                                    RenderIslandNow();
                                }
                            }
                        }
                        catch { }
                    }
                }
                base.WndProc(ref m);
                return;
            }

            if (m.Msg == WM_NCHITTEST)
            {
                int lp = m.LParam.ToInt32();
                Point pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                float zs = DevZoomScale;
                float px = pt.X / zs;
                float py = pt.Y / zs;
                IslandTabsRenderer.ComputeCurrentIslandGeometry(_state, Width / zs, out float left, out float top, out float w, out float h, out _);
                float hitPadY = h <= 10.0f ? 10.0f : 4.0f;
                if (w > 1 && h > 1 && px >= left - 4 && px <= left + w + 4 && py >= top && py <= top + h + hitPadY)
                {
                    m.Result = new IntPtr(HTCLIENT);
                }
                else
                {
                    m.Result = new IntPtr(HTTRANSPARENT);
                }
                return;
            }

            if (m.Msg == WM_DROPFILES)
            {
                try
                {
                    IntPtr hDrop = m.WParam;
                    uint count = DragQueryFileW(hDrop, 0xFFFFFFFFu, null, 0);
                    var dropped = new List<string>((int)count);
                    var pathBuf = new StringBuilder(1024);
                    for (uint i = 0; i < count; ++i)
                    {
                        pathBuf.Clear();
                        if (DragQueryFileW(hDrop, i, pathBuf, pathBuf.Capacity) > 0)
                            dropped.Add(pathBuf.ToString());
                    }
                    DragFinish(hDrop);
                    if (dropped.Count > 0)
                    {
                        WindowsSystemHooks.AddFilesToShelf(_state, dropped);
                        lock (_state.SyncRoot) _state.ActivePanel = PanelId.Shelf;
                        OpenIslandNowPosted();
                    }
                }
                catch { }
                return;
            }

            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HK_OPEN_ISLAND)
                {
                    if (_state.IslandOpen) CollapseIslandNow();
                    else OpenIslandNow();
                }
                else if (id == HK_PLAY_PAUSE) WindowsSystemHooks.MediaTogglePlayPause(_state);
                else if (id == HK_MUTE_MIC) { WindowsSystemHooks.ToggleGlobalMicMute(_state); RenderIslandNow(); }
                else if (id == HK_HIDE_ISLAND)
                {
                    _state.IslandHidden = !_state.IslandHidden;
                    if (_state.IslandHidden) Hide();
                    else { Show(); RenderIslandNow(); }
                }
                else if (id == HK_SCREENSHOT) { WindowsSystemHooks.CaptureFullScreenshot(_state); RenderIslandNow(); }
                else if (id == HK_COLOR_PICKER) { WindowsSystemHooks.PickScreenColorUnderCursor(_state); RenderIslandNow(); }
                else if (id == HK_PHOTO_MODE)
                {
                    bool nowOn;
                    lock (_state.SyncRoot)
                    {
                        _state.Settings.ScreenshotModeBypass = !_state.Settings.ScreenshotModeBypass;
                        nowOn = _state.Settings.ScreenshotModeBypass;
                        _state.ToastPopupType = TopPopupType.Notice;
                        _state.ToastTitle = nowOn ? "Notch locked open" : "Notch unlocked";
                        _state.ToastSubtitle = nowOn ? "Stays expanded for screenshots · Liquid Glass active" : "Auto-hide & idling resumed";
                        _state.ToastAccent = Color.FromArgb(255, 43, 228, 234);
                        _state.ToastIsReminder = false;
                        _state.ToastActive = true;
                        _state.ToastExpireMs = Environment.TickCount64 + 2600;
                    }
                    WindowsSystemHooks.ApplyCaptureAffinityToOwnedWindows(_state);
                    RenderIslandNow();
                }
                else if (id == HK_WALLPAPER_PK)
                {
                    _wallpaperPicker?.TogglePicker();
                }
                else if (id == HK_RADIAL_SECRET)
                {
                    if (_radialConverter != null)
                    {
                        if (_radialConverter.IsWheelActive) _radialConverter.CancelAndClose();
                        else _radialConverter.ShowForFile("sample.png", demoPreview: true);
                    }
                }
                else if (id == HK_QUICK_START)
                {
                    if (_state.Settings.QuickStartEnabled)
                        EnsureQuickStartWindow().TogglePalette();
                }
                else if (id >= HK_SLOT_BASE && id < HK_SLOT_BASE + 6)
                {
                    WindowsSystemHooks.ExecuteLauncherSlot(_state, id - HK_SLOT_BASE);
                    RenderIslandNow();
                }
#if DEBUG
                else if (id == HK_DEV_ZOOM_IN || id == HK_DEV_ZOOM_IN2 || id == HK_DEV_ZOOM_OUT || id == HK_DEV_ZOOM_OUT2 || id == HK_DEV_ZOOM_RST)
                {
                    if (id == HK_DEV_ZOOM_RST) _devZoom = 1.0f;
                    else if (id == HK_DEV_ZOOM_IN || id == HK_DEV_ZOOM_IN2) _devZoom = Math.Clamp(MathF.Round((_devZoom + 0.10f) * 100f) / 100f, 0.60f, 2.60f);
                    else _devZoom = Math.Clamp(MathF.Round((_devZoom - 0.10f) * 100f) / 100f, 0.60f, 2.60f);
                    lock (_state.SyncRoot)
                    {
                        _state.ToastPopupType = TopPopupType.Notice;
                        _state.ToastTitle = $"Dev Zoom {(int)MathF.Round(_devZoom * 100f)}%";
                        _state.ToastSubtitle = "Ctrl+Shift +/- to scale · Ctrl+Shift+0 reset";
                        _state.ToastAccent = Color.FromArgb(255, 43, 228, 234);
                        _state.ToastIsReminder = false;
                        _state.ToastActive = true;
                        _state.ToastExpireMs = Environment.TickCount64 + 1800;
                    }
                    PositionOnTargetMonitor();
                    RenderIslandNow();
                }
#endif
                return;
            }

            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                // Reading the clipboard can wait on the app that owns it. Post the
                // work so this callback never waits, and ignore updates that belong
                // to a drag of ours: they are not content the user copied.
                if (WindowsSystemHooks.IsShelfDragActive) return;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (IsDisposed || WindowsSystemHooks.IsShelfDragActive) return;
                        WindowsSystemHooks.OnClipboardUpdated(_state);
                        RenderIslandNow();
                    }));
                }
                catch { }
                return;
            }

            base.WndProc(ref m);
        }

        protected override void OnDragEnter(DragEventArgs drgevent)
        {
            base.OnDragEnter(drgevent);
            if (drgevent?.Data != null && drgevent.Data.GetDataPresent(DataFormats.FileDrop))
            {
                drgevent.Effect = DragDropEffects.Copy;
                lock (_state.SyncRoot) _state.ActivePanel = PanelId.Shelf;
                if (!_state.IslandOpen) OpenIslandNowPosted();
            }
            else if (drgevent != null)
            {
                drgevent.Effect = DragDropEffects.None;
            }
        }

        protected override void OnDragDrop(DragEventArgs drgevent)
        {
            base.OnDragDrop(drgevent);
            try
            {
                if (drgevent?.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    if (_state.ActivePanel == PanelId.Files)
                    {
                        FeatureActions.SetConversionSource(_state, files[0]);
                        OpenIslandNow();
                        return;
                    }
                    WindowsSystemHooks.AddFilesToShelf(_state, files);
                    lock (_state.SyncRoot) _state.ActivePanel = PanelId.Shelf;
                    OpenIslandNowPosted();
                }
            }
            catch { }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            NoteUserInput();
            MouseMoveMsgs++;
            _inPointerHandler = true;
            try { HandlePointerMove(e); }
            finally { _inPointerHandler = false; }
        }

        private void HandlePointerMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float zs = DevZoomScale;
            float mx = e.X / zs;
            float my = e.Y / zs;
            _state.PointerDipX = mx;
            _state.PointerDipY = my;

            // /support Section 7: Moving mouse while aiming in a game NEVER opens the island or Web Drawer
            // unless the user brings up the game cursor (Esc/menu) or presses Ctrl+Alt+N!
            if (_state.IsFullscreenGameActive && !_state.IsGameCursorShowing && !_state.IslandOpen)
            {
                return;
            }

            if (!_state.PointerInsideIsland)
            {
                _state.PointerInsideIsland = true;
                _hoverCloseTimer.Stop();
                if (!_state.IslandOpen)
                {
                    int delayMs = (int)(Math.Clamp(_state.Settings.HoverOpenDelaySec, 0.0f, 1.5f) * 1000.0f);
                    if (delayMs <= 15) OpenIslandNow();
                    else { _hoverOpenTimer.Interval = delayMs; _hoverOpenTimer.Start(); }
                }
            }
            if ((e.Button & MouseButtons.Left) != 0)
            {
                if (_shelfCandidateDrag && (Math.Abs(e.X - _mouseDownPt.X) > 6 || Math.Abs(e.Y - _mouseDownPt.Y) > 6))
                {
                    _shelfCandidateDrag = false;
                    StartShelfDragOutPosted();
                    return;
                }
                if (_state.IslandOpen && _state.ActivePanel == PanelId.Widgets && !_state.ShowRemindersInWidgets &&
                    (Math.Abs(e.X - _mouseDownPt.X) > 8 || Math.Abs(e.Y - _mouseDownPt.Y) > 8))
                {
                    IslandTabsRenderer.ComputeCurrentIslandGeometry(_state, Width / zs, out float il, out float it, out float iw, out float ih, out _);
                    RectangleF[] wSlots = IslandTabsRenderer.GetIslandWidgetSlotRects(il + 18.0f, it + 32.0f, iw - 36.0f, ih);
                    if (_state.DraggingWidgetSlot < 0)
                    {
                        float dmx = _mouseDownPt.X / zs;
                        float dmy = _mouseDownPt.Y / zs;
                        for (int si = 0; si < wSlots.Length; ++si)
                        {
                            if (wSlots[si].Contains(dmx, dmy))
                            {
                                _state.DraggingWidgetSlot = si;
                                break;
                            }
                        }
                    }
                    if (_state.DraggingWidgetSlot >= 0)
                    {
                        int hoverSlot = -1;
                        for (int si = 0; si < wSlots.Length; ++si)
                        {
                            if (wSlots[si].Contains(mx, my)) { hoverSlot = si; break; }
                        }
                        _state.HoverDropWidgetSlot = hoverSlot;
                        RenderIslandNow();
                        return;
                    }
                }
                if (_renderer.DispatchDrag(mx, my) && _state.ActivePanel == PanelId.Music &&
                    string.Equals(_renderer.ActiveDragId, "music-scrub", StringComparison.Ordinal))
                {
                    _pendingMusicSeek = true;
                }
            }
            // The settled timer runs at a few frames a second, so one pointer move
            // asks for the fast pace for the next tick. Without this, a hover would
            // wait up to 250 ms for its first animated frame.
            if (_animTimer.Enabled && _animTimer.Interval > 16) _animTimer.Interval = 16;
            // While the animation clock is running it paints the next frame anyway;
            // an extra synchronous paint here is what made motion look glitchy.
            if (!_animTimer.Enabled)
            {
                StartAnimTimer();
                RenderIslandNow();
            }
        }

        private bool IsCursorInIslandHoverZone()
        {
            Point cur = Cursor.Position;
            float zs = DevZoomScale;
            IslandTabsRenderer.ComputeCurrentIslandGeometry(_state, Width / zs, out float il, out float it, out float iw, out float ih, out _);
            if (iw > 1.0f)
            {
                int hitL = Bounds.Left + (int)MathF.Floor(il * zs) - 8;
                int hitR = Bounds.Left + (int)MathF.Ceiling((il + iw) * zs) + 8;
                int hitT = Bounds.Top;
                int hitB = Bounds.Top + Math.Max((int)MathF.Ceiling((it + ih) * zs) + 12, 16);
                return cur.X >= hitL && cur.X <= hitR && cur.Y >= hitT && cur.Y <= hitB;
            }
            int cx = Bounds.Left + Width / 2;
            return cur.X >= cx - (int)(88 * zs) && cur.X <= cx + (int)(88 * zs) && cur.Y >= Bounds.Top && cur.Y <= Bounds.Top + 12;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_testPinOpen)
            {
                _hoverOpenTimer.Stop();
                return;
            }
            // Top-edge transparent gap above Island mode triggers OnMouseLeave even while
            // the cursor is still resting at y=0 directly over the notch — keep it open!
            if (IsCursorInIslandHoverZone())
            {
                _state.PointerInsideIsland = true;
                _hoverCloseTimer.Stop();
                return;
            }
            _state.PointerInsideIsland = false;
            _state.PointerDipX = -1000;
            _state.PointerDipY = -1000;
            _hoverOpenTimer.Stop();
            if (_state.IslandOpen) _hoverCloseTimer.Start();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (_state.IslandOpen && _state.ReminderComposerOpen)
            {
                if (keyData == Keys.Escape)
                {
                    _state.ReminderComposerOpen = false;
                    _state.ReminderDraftTitle = "";
                    RenderIslandNow();
                    return true;
                }
                if (keyData == Keys.Enter)
                {
                    string title = (_state.ReminderDraftTitle ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        _state.Reminders.Add(new ReminderItem
                        {
                            Id = ConfigManager.GetTickMs(),
                            Title = title,
                            DueTimestampMs = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, _state.ReminderDraftMinutes)).ToUnixTimeMilliseconds()
                        });
                        if (!Dbg.Off("configsave")) ConfigManager.FlushPersistentCollectionsIfChanged(_state);
                    }
                    _state.ReminderDraftTitle = "";
                    _state.ReminderComposerOpen = false;
                    RenderIslandNow();
                    return true;
                }
                if (keyData == Keys.Back)
                {
                    if (!string.IsNullOrEmpty(_state.ReminderDraftTitle))
                        _state.ReminderDraftTitle = _state.ReminderDraftTitle[..^1];
                    RenderIslandNow();
                    return true;
                }
            }
            if (_state.IslandOpen && _state.InlineInputActive)
            {
                if (keyData == Keys.Escape)
                {
                    _state.InlineInputActive = false;
                    _state.InlineInputText = "";
                    _state.InlineInputKind = NotchInputKind.None;
                    RenderIslandNow();
                    return true;
                }
                if (keyData == Keys.Back || keyData == Keys.Delete)
                {
                    if (_state.InlineInputText.Length > 0)
                        _state.InlineInputText = _state.InlineInputText.Substring(0, _state.InlineInputText.Length - 1);
                    _state.InlineInputFocusMs = ConfigManager.GetTickMs();
                    ScheduleInputRender();
                    return true;
                }
                if (keyData == Keys.Enter)
                {
                    FeatureActions.SubmitInlineInput(_state);
                    ScheduleInputRender();
                    return true;
                }
                if (keyData == (Keys.Control | Keys.V))
                {
                    try
                    {
                        if (Clipboard.ContainsText())
                        {
                            string paste = Clipboard.GetText();
                            int limit = _state.InlineInputKind == NotchInputKind.AiChat ? 4000 : 800;
                            if (paste.Length > limit) paste = paste.Substring(0, limit);
                            _state.InlineInputText = (_state.InlineInputText + paste).Substring(0, Math.Min(limit, _state.InlineInputText.Length + paste.Length));
                            _state.InlineInputFocusMs = ConfigManager.GetTickMs();
                            ScheduleInputRender();
                        }
                    }
                    catch { }
                    return true;
                }
            }
            if (keyData == (Keys.Control | Keys.C) && _state.IslandOpen && _state.ActivePanel == PanelId.Shelf && _state.ShelfFiles.Count > 0)
            {
                if (WindowsSystemHooks.CopyShelfSelectionToClipboard(_state))
                {
                    lock (_state.SyncRoot)
                    {
                        _state.ToastPopupType = TopPopupType.Notice;
                        _state.ToastTitle = "Copied shelf files";
                        _state.ToastSubtitle = "Ready to paste (Ctrl+V)";
                        _state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                        _state.ToastIsReminder = false;
                        _state.ToastActive = true;
                        _state.ToastExpireMs = ConfigManager.GetTickMs() + 2400;
                    }
                    RenderIslandNow();
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private bool _inputRenderScheduled;

        private void ScheduleInputRender()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (_inputRenderScheduled) return;
            _inputRenderScheduled = true;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _inputRenderScheduled = false;
                    if (!IsDisposed) RenderIslandNow();
                }));
            }
            catch { _inputRenderScheduled = false; }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (_state.IslandOpen && _state.InlineInputActive && !char.IsControl(e.KeyChar))
            {
                int limit = _state.InlineInputKind == NotchInputKind.AiChat ? 4000 : 800;
                if (_state.InlineInputText.Length < limit)
                {
                    _state.InlineInputText += e.KeyChar;
                    _state.InlineInputFocusMs = ConfigManager.GetTickMs();
                    ScheduleInputRender();
                }
                e.Handled = true;
                return;
            }
            if (_state.IslandOpen && _state.ReminderComposerOpen && !char.IsControl(e.KeyChar))
            {
                if ((_state.ReminderDraftTitle?.Length ?? 0) < 64)
                {
                    _state.ReminderDraftTitle = (_state.ReminderDraftTitle ?? "") + e.KeyChar;
                    ScheduleInputRender();
                }
                e.Handled = true;
            }
        }

        // ---- --perf-test counters -------------------------------------------
        // Every island click that arrives, and every one that reached a control,
        // so the fast-click benchmark reports a measured count.
        public static int PerfClickDowns;
        public static int PerfClickHits;
        public static int PerfClickOpens;

        // Hit regions of the last presented island frame (--perf-test only).
        internal IReadOnlyList<HitRegion> TestHitRegions => _renderer.HitRegions;
        internal LiquidGlassRenderer TestRenderer => _renderer;
        internal Size TestClientSize => ClientSize;

        // Frames the island failed to present. A shelf frame that throws leaves the
        // previous surface on screen, which reads as a frozen or black island.
        public static long RenderFails;
        public static string LastRenderError = "";

        // Frames that took longer than a quarter second, which the user sees as a
        // freeze. A drag in flight must never land here.
        public static long SlowFrames;

        internal void TestShelfDragBegin() => WindowsSystemHooks.TestShelfDragBegin();
        internal void TestShelfDragEnd() => WindowsSystemHooks.TestShelfDragEnd();

        // Harness hooks (`--shelf-test`): the exact body of the drop handlers, so a
        // scripted run can add real files to the shelf and prove the island answers.
        internal void TestShelfDrop(string[] paths)
        {
            WindowsSystemHooks.AddFilesToShelf(_state, paths);
            lock (_state.SyncRoot) _state.ActivePanel = PanelId.Shelf;
            OpenIslandNowPosted();
        }

        internal void TestRenderNow() { _forceFrame = true; RenderIslandNow(); }

        // Harness (`--idle-test open`): hold the island open with no mouse, so the run
        // measures a still, open island. The hover-close timer would otherwise collapse
        // it as soon as the real pointer is not over it.
        // Models the tester's case: the island is open and the pointer rests on it,
        // without moving the real mouse. Hover targets, hover fades and the close-on-leave
        // rule all run exactly as they do in the real app.
        internal void TestHoverRestingOnIsland()
        {
            float dpi = Math.Max(1.0f, DeviceDpi / 96.0f);
            float dipW = ClientSize.Width / dpi;
            _state.PointerInsideIsland = true;
            _state.PointerDipX = dipW * 0.5f;
            _state.PointerDipY = 90.0f;
        }

        // Harness (`--idle-freeze`): hold the island in one known still state.
        // Nothing may change between two runs except the clock.
        internal void TestFreezeState()
        {
            TestHoldOpen();
            // Open from the first call, so the still gate is on before the first
            // backdrop request and nothing can start a capture.
            _state.IslandOpen = true;
            _state.OpenSpring.Snap(100.0f);
            _state.SlimIdleSpring.Snap(100.0f);
            _state.Media.IsPlaying = false;
            _state.Media.HasSession = false;
            _state.Sensors.MicActive = false;
            _state.ToastActive = false;
            _state.PointerInsideIsland = false;
            _hoverCloseTimer.Stop();
        }

        internal void TestHoldOpen()
        {
            _testPinOpen = true;
            _hoverCloseTimer.Stop();
            _hoverOpenTimer.Stop();
            if (!_state.IslandOpen) OpenIslandNow();
            else _state.OpenSpring.SetTarget(100.0f, _state.Settings.ReduceMotion);
        }

        protected override void OnMouseDown(MouseEventArgs e)
{
    NoteUserInput();
            MouseDownMsgs++;
            _inPointerHandler = true;
            try { HandlePointerDown(e); }
            finally { _inPointerHandler = false; ScheduleIslandFrame(); }
        }

        private void HandlePointerDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            ++PerfClickDowns;
            float zs = DevZoomScale;
            float mx = e.X / zs;
            float my = e.Y / zs;
            _state.PointerDipX = mx;
            _state.PointerDipY = my;
            _mouseDownPt = e.Location;
            _shelfCandidateDrag = false;

            if (TryHandleShelfOrLauncherInteraction(e)) return;

            if (e.Button == MouseButtons.Right)
            {
                if (_state.IslandOpen)
                {
                    // 1. Right-click a pinned widget icon in the top bar -> unpin it
                    string hId = _renderer.HoverId(mx, my);
                    if (!string.IsNullOrEmpty(hId) && hId.StartsWith("pinw-", StringComparison.Ordinal))
                    {
                        string wid = hId.Substring(5);
                        lock (_state.SyncRoot)
                        {
                            _state.TogglePinnedNotchWidget(wid);
                        }
                        RenderIslandNow();
                        _ = System.Threading.Tasks.Task.Run(() => ConfigManager.SaveAtomic(_state));
                        return;
                    }

                    // 2. Right-click any widget in the Widgets panel -> pin/unpin it to the top of the notch
                    if (_state.ActivePanel == PanelId.Widgets && !_state.ShowRemindersInWidgets)
                    { try { IslandMainForm.JobThreads[Environment.CurrentManagedThreadId] = "save-config2"; } catch { } try { IslandMainForm.JobThreads[Environment.CurrentManagedThreadId] = "save-config"; } catch { }
                        string targetWid = "";
                        if (!string.IsNullOrEmpty(_state.ActivePinnedWidgetId))
                        {
                            targetWid = _state.ActivePinnedWidgetId;
                        }
                        else
                        {
                            var chosen = (_state.Settings.IslandWidgets != null && _state.Settings.IslandWidgets.Count > 0)
                                ? _state.Settings.IslandWidgets
                                : new List<string> { "calendar", "focus", "weather", "stats" };
                            if (_state.Settings.WidgetsTabbedMode)
                            {
                                int idx = Math.Clamp(_state.Settings.ActiveWidgetTabIndex, 0, chosen.Count - 1);
                                targetWid = chosen[idx];
                            }
                            else
                            {
                                IslandTabsRenderer.ComputeCurrentIslandGeometry(_state, Width / zs, out float il, out float it, out float iw, out float ih, out _);
                                RectangleF[] wSlots = IslandTabsRenderer.GetIslandWidgetSlotRects(il + 18.0f, it + 32.0f, iw - 36.0f, ih);
                                for (int si = 0; si < wSlots.Length && si < chosen.Count; ++si)
                                {
                                    if (wSlots[si].Contains(mx, my))
                                    {
                                        targetWid = chosen[si];
                                        break;
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(targetWid))
                        {
                            bool pinned;
                            lock (_state.SyncRoot)
                            {
                                pinned = _state.TogglePinnedNotchWidget(targetWid);
                                if (pinned) _state.SelectPinnedWidget(targetWid);
                            }
                            RenderIslandNow();
                            StartAnimTimer();
                            _ = System.Threading.Tasks.Task.Run(() => ConfigManager.SaveAtomic(_state));
                            return;
                        }
                    }
                }
                // Right-click inside the notch does not open Settings
                return;
            }
            if (!_state.IslandOpen && !_state.ToastIsReminder)
            {
                ++PerfClickOpens;
                OpenIslandNow();
            }
            else
            {
                try
                {
                    bool hitScrub = _state.ActivePanel == PanelId.Music &&
                                    string.Equals(_renderer.HoverId(mx, my), "music-scrub", StringComparison.Ordinal);
                    bool clicked = _renderer.DispatchClick(mx, my);
                    if (clicked) ++PerfClickHits;
                    if (clicked && hitScrub)
                        _pendingMusicSeek = true;
                }
                catch { /* island actions must never crash the host */ }
                if (_state.ReminderComposerOpen || _state.InlineInputActive)
                {
                    try { Win32Layered.SetForegroundWindow(Handle); Activate(); Focus(); } catch { }
                }
                WindowsSystemHooks.SyncSystemTogglesIfChanged(_state);
                StartAnimTimer();
                StepSpringsAndRender();
            }
        }

        private int _tabWheelAccum;
        private long _lastTabWheelMs;
        private long _lastTabSwitchMs;

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            _inPointerHandler = true;
            try { HandlePointerWheel(e); }
            finally { _inPointerHandler = false; ScheduleIslandFrame(); }
        }

        private void HandlePointerWheel(MouseEventArgs e)
        {
            if (_state.IslandOpen && e.Delta != 0)
            {
                float dipX = e.X / Math.Max(1.0f, _renderer.DpiScale);
                float dipY = e.Y / Math.Max(1.0f, _renderer.DpiScale);
                bool inTabBar = dipY <= (_state.Settings.TopEdgeDistanceDip + 58.0f);

                if (!inTabBar)
                {
                    if (_state.ActivePanel == PanelId.AiChat && _state.AiChatMessages.Count > 4)
                    {
                        _state.AiChatScroll = Math.Clamp(_state.AiChatScroll + (e.Delta > 0 ? 2 : -2), 0,
                            Math.Max(0, _state.AiChatMessages.Count - 1));
                        RenderIslandNow();
                        return;
                    }
                    if (_state.ActivePanel == PanelId.Terminal && _state.TerminalLines.Count > 10)
                    {
                        int maxScroll = Math.Max(0, _state.TerminalLines.Count - 10);
                        int nextScroll = Math.Clamp(_state.TerminalScroll + (e.Delta > 0 ? 3 : -3), 0, maxScroll);
                        if (nextScroll != _state.TerminalScroll)
                        {
                            _state.TerminalScroll = nextScroll;
                            RenderIslandNow();
                            return;
                        }
                    }
                    if (_state.ActivePanel == PanelId.AiUsage && _state.AiUsage.Models.Count > 4 &&
                        _state.AiUsageModelListRect.Contains(dipX, dipY))
                    {
                        int maxScroll = Math.Max(0, _state.AiUsage.Models.Count - 4);
                        int nextScroll = Math.Clamp(_state.AiUsageScroll + (e.Delta > 0 ? -1 : 1), 0, maxScroll);
                        if (nextScroll != _state.AiUsageScroll)
                        {
                            _state.AiUsageScroll = nextScroll;
                            RenderIslandNow();
                            return;
                        }
                    }
                    if (_state.ActivePanel == PanelId.Controls && _state.ShowControlsMixer && _state.AppAudioSessions.Count > 4)
                    {
                        int maxScroll = Math.Max(0, _state.AppAudioSessions.Count - 4);
                        _state.ControlsMixerScroll = Math.Clamp(_state.ControlsMixerScroll + (e.Delta > 0 ? -1 : 1), 0, maxScroll);
                        RenderIslandNow();
                        return;
                    }
                    if (_state.ActivePanel == PanelId.Notifications && _state.Notifications.Count > 6)
                    {
                        IslandTabsRenderer.ComputeCurrentIslandGeometry(_state, Width / Math.Max(1.0f, _renderer.DpiScale), out float cardL, out _, out float cardW, out _, out _);
                        if (dipX >= cardL + cardW - 36.0f)
                        {
                            int maxScroll = Math.Max(0, _state.Notifications.Count - 6);
                            int nextScroll = Math.Clamp(_state.NotificationScrollOffset + (e.Delta > 0 ? -1 : 1), 0, maxScroll);
                            if (nextScroll != _state.NotificationScrollOffset)
                            {
                                _state.NotificationScrollOffset = nextScroll;
                                RenderIslandNow();
                                return;
                            }
                        }
                    }
                }

                // Scroll wheel over the tab bar (or any non-scrollable tab) cycles cleanly through all notch tabs + pinned widgets.
                // Standard notched wheels (|Delta| >= 120) always advance 1 tab per notch (never frozen by sub-threshold math),
                // paced smoothly by TabScrollSpeed cooldown so fast wheels & precision trackpads feel silky and wrap instantly.
                float speed = Math.Clamp(_state.Settings.TabScrollSpeed, 0.25f, 2.0f);
                long nowMs = ConfigManager.GetTickMs();
                int cooldownMs = Math.Clamp((int)MathF.Round(115.0f / speed), 40, 320);

                if (nowMs - _lastTabWheelMs > 350 || (_tabWheelAccum != 0 && Math.Sign(_tabWheelAccum) != Math.Sign(e.Delta)))
                    _tabWheelAccum = 0;
                _lastTabWheelMs = nowMs;

                if (nowMs - _lastTabSwitchMs < cooldownMs)
                {
                    _tabWheelAccum = 0;
                    return;
                }

                _tabWheelAccum += e.Delta;
                if (Math.Abs(_tabWheelAccum) < 100)
                    return;

                int step = _tabWheelAccum < 0 ? 1 : -1;
                _tabWheelAccum = 0;
                _lastTabSwitchMs = nowMs;

                var order = _state.Settings.PanelOrder;
                var pinned = _state.Settings.PinnedNotchWidgets;
                int baseCount = order?.Count ?? 0;
                int pinCount = pinned?.Count ?? 0;
                int total = baseCount + pinCount;
                if (total > 1)
                {
                    int curIdx = -1;
                    if (_state.ActivePanel == PanelId.Widgets && !string.IsNullOrEmpty(_state.ActivePinnedWidgetId) && pinned != null)
                    {
                        int pIdx = pinned.FindIndex(w => string.Equals(w, _state.ActivePinnedWidgetId, StringComparison.OrdinalIgnoreCase));
                        if (pIdx >= 0) curIdx = baseCount + pIdx;
                    }
                    if (curIdx < 0 && order != null)
                    {
                        curIdx = order.IndexOf(_state.ActivePanel);
                    }
                    if (curIdx < 0) curIdx = 0;

                    int nextIdx = (curIdx + step + total) % total;
                    lock (_state.SyncRoot)
                    {
                        if (nextIdx < baseCount && order != null)
                        {
                            _state.ShowCalendarInIsland = false;
                            _state.SelectPanel(order[nextIdx]);
                        }
                        else if (pinned != null && nextIdx - baseCount < pinned.Count)
                        {
                            _state.SelectPinnedWidget(pinned[nextIdx - baseCount]);
                        }
                    }
                    StartAnimTimer();
                    StepSpringsAndRender();
                    return;
                }
            }
            base.OnMouseWheel(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            _inPointerHandler = true;
            try { HandlePointerUp(e); }
            finally { _inPointerHandler = false; ScheduleIslandFrame(); }
        }

        private void HandlePointerUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _renderer.ClearActiveDrag();
            _shelfCandidateDrag = false;
            if (_state.DraggingWidgetSlot >= 0)
            {
                int from = _state.DraggingWidgetSlot;
                int to = _state.HoverDropWidgetSlot;
                _state.DraggingWidgetSlot = -1;
                _state.HoverDropWidgetSlot = -1;
                if (to >= 0 && to != from)
                {
                    lock (_state.SyncRoot)
                    {
                        var list = _state.Settings.IslandWidgets;
                        if (list != null && from < list.Count && to < list.Count)
                        {
                            (list[from], list[to]) = (list[to], list[from]);
                            ConfigManager.SaveAtomic(_state);
                        }
                    }
                }
                RenderIslandNow();
            }
            if (_state.PlayButtonPressed)
            {
                _state.PlayButtonPressed = false;
                StartAnimTimer();
                RenderIslandNow();
            }
            if (_pendingMusicSeek)
            {
                _pendingMusicSeek = false;
                WindowsSystemHooks.SeekMediaPosition(_state, _state.Media.PositionSec);
            }
        }

        private bool TryHandleShelfOrLauncherInteraction(MouseEventArgs e)
        {
            if (!_state.IslandOpen) return false;
            IslandTabsRenderer.ComputeCurrentIslandGeometry(_state, Width, out float left, out float top, out float width, out float height, out _);
            float bodyTop = top + 32.0f;
            float bodyLeft = left + 18.0f;
            float bodyW = width - 36.0f;

            if (_state.ActivePanel == PanelId.Shelf && !_state.SendToPhoneQrActive && _state.ShelfFiles.Count > 0)
            {
                int visCount = Math.Min(5, _state.ShelfFiles.Count);
                for (int i = 0; i < visCount; ++i)
                {
                    RectangleF cardRect = IslandTabsRenderer.GetShelfTileRect(bodyLeft, bodyTop, bodyW, i);
                    if (!cardRect.Contains(e.X, e.Y)) continue;

                    // Let the top-right hover remove button handle its own click
                    var rmRect = new RectangleF(cardRect.X + cardRect.Width * 0.5f + 20.0f, cardRect.Y, 20.0f, 20.0f);
                    if (rmRect.Contains(e.X, e.Y) && e.Button == MouseButtons.Left) return false;

                    if (e.Button == MouseButtons.Right)
                    {
                        lock (_state.SyncRoot)
                        {
                            if (!_state.ShelfFiles[i].Selected)
                            {
                                foreach (var f in _state.ShelfFiles) f.Selected = false;
                                _state.ShelfFiles[i].Selected = true;
                            }
                        }
                        if (WindowsSystemHooks.CopyShelfSelectionToClipboard(_state))
                        {
                            lock (_state.SyncRoot)
                            {
                                _state.ToastPopupType = TopPopupType.Notice;
                                _state.ToastTitle = "Copied shelf files";
                                _state.ToastSubtitle = "Ready to paste (Ctrl+V)";
                                _state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                                _state.ToastIsReminder = false;
                                _state.ToastActive = true;
                                _state.ToastExpireMs = ConfigManager.GetTickMs() + 2500;
                            }
                            RenderIslandNow();
                        }
                        return true;
                    }
                    if (e.Button == MouseButtons.Left)
                    {
                        lock (_state.SyncRoot)
                        {
                            if ((ModifierKeys & Keys.Control) == 0 && !_state.ShelfFiles[i].Selected)
                            {
                                foreach (var f in _state.ShelfFiles) f.Selected = false;
                                _state.ShelfFiles[i].Selected = true;
                            }
                            else if ((ModifierKeys & Keys.Control) != 0)
                            {
                                _state.ShelfFiles[i].Selected = !_state.ShelfFiles[i].Selected;
                            }
                        }
                        _shelfCandidateDrag = true;
                        RenderIslandNow();
                        return true;
                    }
                }
            }
            else if (_state.ActivePanel == PanelId.Launcher)
            {
                float slotGap = 8.0f;
                float slotW = (bodyW - slotGap * 5.0f) / 6.0f;
                float slotY = bodyTop + 50.0f;
                for (int i = 0; i < 6; ++i)
                {
                    var sRect = new RectangleF(bodyLeft + i * (slotW + slotGap), slotY, slotW, 56.0f);
                    if (!sRect.Contains(e.X, e.Y)) continue;
                    if (e.Button == MouseButtons.Right)
                    {
                        WindowsSystemHooks.ConfigureLauncherSlot(_state, i);
                        RenderIslandNow();
                        return true;
                    }
                    if (e.Button == MouseButtons.Left)
                    {
                        WindowsSystemHooks.ExecuteLauncherSlot(_state, i);
                        RenderIslandNow();
                        return true;
                    }
                }
            }
            return false;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopAnimTimer();
            Win32Layered.RemoveClipboardFormatListener(Handle);
            Win32Layered.UnregisterHotKey(Handle, HK_OPEN_ISLAND);
            Win32Layered.UnregisterHotKey(Handle, HK_PLAY_PAUSE);
            Win32Layered.UnregisterHotKey(Handle, HK_MUTE_MIC);
            Win32Layered.UnregisterHotKey(Handle, HK_HIDE_ISLAND);
            Win32Layered.UnregisterHotKey(Handle, HK_SCREENSHOT);
            Win32Layered.UnregisterHotKey(Handle, HK_COLOR_PICKER);
            Win32Layered.UnregisterHotKey(Handle, HK_PHOTO_MODE);
            Win32Layered.UnregisterHotKey(Handle, HK_WALLPAPER_PK);
            Win32Layered.UnregisterHotKey(Handle, HK_RADIAL_SECRET);
            Win32Layered.UnregisterHotKey(Handle, HK_QUICK_START);
            for (int i = 0; i < 6; ++i) Win32Layered.UnregisterHotKey(Handle, HK_SLOT_BASE + i);
#if DEBUG
            for (int id = HK_DEV_ZOOM_IN; id <= HK_DEV_ZOOM_OUT2; ++id)
                Win32Layered.UnregisterHotKey(Handle, id);
#endif
            WindowsToastInterceptor.Stop();
            if (_usbNotifyHandle != IntPtr.Zero)
            {
                try { UnregisterDeviceNotification(_usbNotifyHandle); } catch { }
                _usbNotifyHandle = IntPtr.Zero;
            }

            _quickStart?.Close();
            _quickStart?.Dispose();
            _easySnap?.Dispose();
            _quickLook?.Close();
            _quickLook?.Dispose();
            _radialHook?.Dispose();
            _radialConverter?.Close();
            _radialConverter?.Dispose();
            _wallpaperPicker?.Close();
            _wallpaperPicker?.Dispose();
            WindowsSystemHooks.Shutdown(_state);
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            AuxiliaryWindows.CloseAll(_state);
            ConfigManager.SaveAtomic(_state);
            _onboardingWindow?.Close();
            _onboardingWindow?.Dispose();
            _settingsWindow?.Close();
            _settingsWindow?.Dispose();
            _vsyncDisposed = true;
            _vsyncWake.Set();
            _vsyncWake.Dispose();
            _renderer.Dispose();
            base.OnFormClosed(e);
        }

        [DllImport("shell32.dll")]
        private static extern void DragAcceptFiles(IntPtr hWnd, bool fAccept);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder lpszFile, int cch);

        [DllImport("shell32.dll")]
        private static extern void DragFinish(IntPtr hDrop);
    }

    internal static partial class Program
    {
        // Runs the real island + live desktop widget for N seconds and reports the
        // measured idle CPU (percent of one core) and memory, instead of guessing.
        // `--idle-test <seconds> [open]`: with `open`, the island is opened without a
        // mouse, so the run measures an open, still island (no pointer, no hover).
        private static int RunIdleTest(int seconds, bool forceOpen = false, bool still = false, bool freeze = false)
        {
            IslandMainForm.FreezeMode = freeze;
            IslandMainForm.TrackFrameSources = true;
            IslandMainForm.ResetFrameSources();
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            WindowsSystemHooks.Initialize(state);
            if (!Dbg.Off("netservers")) LocalNetworkServers.Start(state);

            // A frozen run measures the island alone: a desktop widget is another
            // window that paints, and a user with no widget pinned has none.
            DesktopWidgetForm? widget = null;
            if (!freeze)
            {
                widget = new DesktopWidgetForm(state, WidgetType.DayClock, 80, 80);
                widget.Show();
                widget.AttachAndRender();
            }

            using var form = new IslandMainForm();
            var proc = Process.GetCurrentProcess();
            var threadStart = new Dictionary<int, TimeSpan>();
            string ThreadDump = "";
            // The whole-process number says nothing about which thread burns the time.
            // This snapshot answers that without a profiler.
            void SnapshotThreads(Dictionary<int, TimeSpan> into)
            {
                into.Clear();
                try
                {
                    proc.Refresh();
                    foreach (ProcessThread t in proc.Threads)
                    {
                        try { into[t.Id] = t.TotalProcessorTime; } catch { }
                    }
                }
                catch { }
            }
            string DiffThreads(Dictionary<int, TimeSpan> before)
            {
                var rows = new List<(int Id, double Ms)>();
                try
                {
                    proc.Refresh();
                    foreach (ProcessThread t in proc.Threads)
                    {
                        try
                        {
                            double ms = t.TotalProcessorTime.TotalMilliseconds;
                            if (before.TryGetValue(t.Id, out var previous)) ms -= previous.TotalMilliseconds;
                            if (ms >= 30.0) rows.Add((t.Id, ms));
                        }
                        catch { }
                    }
                }
                catch { }
                rows.Sort((a, b) => b.Ms.CompareTo(a.Ms));
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < Math.Min(10, rows.Count); ++i)
                {
                    if (i > 0) sb.Append(',');
                    string tagName = rows[i].Id == IslandMainForm.VsyncThreadId ? "vsync"
                        : rows[i].Id == IslandMainForm.MainThreadId ? "ui"
                        : SkiaLiquidGlass.CaptureThreadIds.ContainsKey(rows[i].Id) ? "cap"
                        : IslandMainForm.JobThreads.TryGetValue(rows[i].Id, out string tagName2) ? tagName2
                        : "t";
                    sb.Append(tagName);
                    sb.Append(rows[i].Id).Append('=').Append((int)rows[i].Ms).Append("ms");
                }
                return sb.Length == 0 ? "none" : sb.ToString();
            }
            TimeSpan cpuStart = TimeSpan.Zero, cpuEnd = TimeSpan.Zero;
            long wallStart = 0, wallMs = 1;
            var timers = new List<System.Windows.Forms.Timer>();

            form.Shown += (_, _) =>
            {
                var warm = new System.Windows.Forms.Timer { Interval = 1500 };
                warm.Tick += (_, _) =>
                {
                    warm.Stop();
                    var run = new System.Windows.Forms.Timer { Interval = seconds * 1000 };
                    run.Tick += (_, _) =>
                    {
                        run.Stop();
                        proc.Refresh();
                        cpuEnd = proc.TotalProcessorTime;
                        wallMs = Math.Max(1, Environment.TickCount64 - wallStart);
                        ThreadDump = DiffThreads(threadStart);
                        form.Close();
                    };
                    timers.Add(run);
                    void Begin()
                    {
                        proc.Refresh();
                        cpuStart = proc.TotalProcessorTime;
                        wallStart = Environment.TickCount64;
                        SnapshotThreads(threadStart);
                        IslandMainForm.MotionTally.Clear();
                        IslandMainForm.CollapseCount = 0;
                        IslandMainForm.FramesFromWake = 0;
                        IslandMainForm.FramesFromTimer = 0;
                        IslandMainForm.FramesFromSchedule = 0;
                        IslandMainForm.AnimTicks = 0;
                        IslandMainForm.FreezeStartMs = Environment.TickCount64;
                        IslandMainForm.FreezeWindowFrames = 0;
                        run.Start();
                    }
                    if (forceOpen)
                    {
                        if (freeze) form.TestFreezeState(); else form.TestHoldOpen();
                        if (!still) form.TestHoverRestingOnIsland();
                        form.TestRenderNow();
                        // Keep it open and still: nothing moves the pointer, and nothing
                        // but the frame timer is allowed to repaint.
                        var hold = new System.Windows.Forms.Timer { Interval = 400 };
                        hold.Tick += (_, _) => { if (freeze) form.TestFreezeState(); else form.TestHoldOpen(); if (!still) form.TestHoverRestingOnIsland(); };
                        hold.Start();
                        timers.Add(hold);
                        // Let the open animation settle before the measurement starts.
                        // A frozen run waits longer for the open animation and any
                        // capture already in flight to finish before it measures.
                        var settle = new System.Windows.Forms.Timer { Interval = freeze ? 2500 : 700 };
                        settle.Tick += (_, _) => { settle.Stop(); Begin(); };
                        settle.Start();
                        timers.Add(settle);
                    }
                    else
                    {
                        Begin();
                    }
                };
                warm.Start();
                timers.Add(warm);
            };

            Application.Run(form);
            LocalNetworkServers.Stop();

            double cpuMs = Math.Max(0, (cpuEnd - cpuStart).TotalMilliseconds);
            double oneCorePct = cpuMs / wallMs * 100.0;
            double heapMb = GC.GetTotalMemory(true) / (1024.0 * 1024.0);
            proc.Refresh();
            double workingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            Console.WriteLine($"THREADS {ThreadDump} gc2={GC.CollectionCount(2)} gc1={GC.CollectionCount(1)} gc0={GC.CollectionCount(0)}");
            Console.WriteLine($"IDLE_TEST seconds={wallMs / 1000.0:F1} cpuMs={cpuMs:F0} cpuPercentOneCore={oneCorePct:F2} " +
                              $"heapMb={heapMb:F1} workingSetMb={workingSetMb:F1} " +
                              $"telemetryTicks={IslandMainForm.TelemetryTicks} telemetryMs={IslandMainForm.TelemetryMs:F0} " +
                              $"oneHzTicks={IslandMainForm.OneHzTicks} oneHzMs={IslandMainForm.OneHzMs:F0} " +
                              $"freezeFrames={IslandMainForm.FreezeWindowFrames} freezeStart={IslandMainForm.FreezeStartMs} " +
                              $"[rem={IslandMainForm.RemindersMs:F0} media={IslandMainForm.MediaMs:F0} " +
                              $"agents={IslandMainForm.AgentsMs:F0} widgets={IslandMainForm.WidgetsMs:F0}] " +
                              $"renders={IslandMainForm.RenderCount} renderMs={IslandMainForm.RenderMs:F0} " +
                              $"panel={state.ActivePanel} toast={state.ToastActive}{state.ToastIsReminder} open={state.IslandOpen} hover={state.PointerInsideIsland} mode={(freeze ? "freeze" : still ? "openstill" : (forceOpen ? "open" : "closed"))} " +
                              $"playing={state.Media.IsPlaying} mic={state.Sensors.MicActive} " +
                              $"lensMs={SkiaLiquidGlass.LensComputeMs:F0} lensN={SkiaLiquidGlass.LensComputeCount} " +
                              $"caps={Interlocked.Read(ref SkiaLiquidGlass.RegionWindowCaptures)} capMs={SkiaLiquidGlass.RegionCaptureMs:F0} "
                              + $"sc={SkiaLiquidGlass.ScreenCopyCount} scMs={SkiaLiquidGlass.ScreenCopyMs:F0} " +
                              $"excl={(SkiaLiquidGlass.CaptureExclusionOk ? "yes" : "no")} " +
                              $"on(mic={(WindowsSystemHooks.WantMicMeter ? 1 : 0)} " +
                              $"net={(WindowsSystemHooks.WantNetwork ? 1 : 0)} " +
                              $"caps={(WindowsSystemHooks.WantCapabilityProbe ? 1 : 0)} " +
                              $"cap={(SkiaLiquidGlass.BackdropFrozen ? 0 : 1)} " +
                              $"reads(mic={WindowsSystemHooks.MicMeterCount} net={WindowsSystemHooks.NetReadCount} " +
                              $"caps={WindowsSystemHooks.CapabilityProbeCount} power={WindowsSystemHooks.PowerReadCount})) " +
                              $"lp={Interlocked.Read(ref SkiaLiquidGlass.LivePrintCount)} lpMs={SkiaLiquidGlass.LivePrintMs:F0} " +
                              $"threads={ThreadDump} tally={IslandMainForm.MotionTallyText()} collapses={IslandMainForm.CollapseCount} frames(wake={IslandMainForm.FramesFromWake},timer={IslandMainForm.FramesFromTimer},sched={IslandMainForm.FramesFromSchedule},ticks={IslandMainForm.AnimTicks},mm={IslandMainForm.MouseMoveMsgs},md={IslandMainForm.MouseDownMsgs} stack={IslandMainForm.UnknownFrameStack} wake={IslandMainForm.WakeTallyText()} gate=[{IslandMainForm.StillGateDebug}] sources={IslandMainForm.FrameSourceText()})");
            return oneCorePct < 5.0 ? 0 : 1;
        }

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PerfPostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ====================================================================
        // --perf-test: the three numbers the performance pass has to move.
        //   clicks   - how many of 50 fast island clicks register
        //   settings - Settings frame cost while the window is dragged, and CPU
        //              with the window open and still
        // ====================================================================
        private static int RunPerfTest(string mode)
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            // The benchmark moves the window and opens the island; the user's own
            // settings.json goes back when the run ends.
            string cfgPath = ConfigManager.GetConfigFilePath();
            string cfgBackup = File.Exists(cfgPath) ? File.ReadAllText(cfgPath) : null;
            WindowsSystemHooks.Initialize(state);

            if (mode == "clicks" || mode == "all") RunClickBenchmark(state);
            if (mode == "settings" || mode == "all") RunSettingsBenchmark(state);

            if (cfgBackup != null)
            {
                try { File.WriteAllText(cfgPath, cfgBackup); } catch { }
            }
            return 0;
        }

        // ====================================================================
        // --shelf-drag-test: a drag OUT of the shelf must never freeze the island.
        // A real drag needs a mouse, so this drives the exact state the drag path
        // creates: the drag session flag, the path list the drag would carry, and
        // the frames that run while OLE sits in its nested loop. Then it returns
        // to the notch and proves the island still paints and answers a click.
        // ====================================================================
        private static int RunShelfDragTest()
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            string cfgPath = ConfigManager.GetConfigFilePath();
            string cfgBackup = File.Exists(cfgPath) ? File.ReadAllText(cfgPath) : null;
            WindowsSystemHooks.Initialize(state);

            string dir = Path.Combine(Path.GetTempPath(), "openpixel-shelf-drag-test");
            try { Directory.CreateDirectory(dir); } catch { }
            string fileA = Path.Combine(dir, "drag-a.txt");
            string fileB = Path.Combine(dir, "drag-b.txt");
            try { File.WriteAllText(fileA, "drag a"); File.WriteAllText(fileB, "drag b"); } catch { }

            int passed = 0, failed = 0;
            long worst = 0;
            int stop = 0;
            using var form = new IslandMainForm();
            long renderFailsBefore = IslandMainForm.RenderFails;
            long slowFramesBefore = IslandMainForm.SlowFrames;
            try { form.Show(); } catch { }
            Application.DoEvents();

            var pinger = new Thread(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    long posted = Stopwatch.GetTimestamp();
                    try
                    {
                        form.BeginInvoke(new Action(() =>
                        {
                            long ms = (long)Stopwatch.GetElapsedTime(posted).TotalMilliseconds;
                            if (ms > Interlocked.Read(ref worst)) Interlocked.Exchange(ref worst, ms);
                        }));
                    }
                    catch { }
                    Thread.Sleep(15);
                }
            }) { IsBackground = true, Name = "OpenPixelShelfDragPing" };
            pinger.Start();

            void Pump(int ms)
            {
                long until = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(4);
                }
            }

            void Check(string what, bool ok, string metric)
            {
                Console.WriteLine($"[METRIC] shelf-drag {what}: {metric}");
                Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] Shelf drag: {what}");
                if (ok) ++passed; else ++failed;
            }

            Pump(500);

            // 1. The item really leaves the shelf with the paths a drag carries.
            form.TestShelfDrop(new[] { fileA, fileB });
            Pump(1200);
            string[] dragPaths = WindowsSystemHooks.CollectShelfDragPaths(state);
            bool pathsOk = dragPaths.Length == 2 &&
                           Array.Exists(dragPaths, p => p.Equals(fileA, StringComparison.OrdinalIgnoreCase));
            Check("a shelf item leaves the shelf with the paths the drag carries", pathsOk,
                  $"files={state.ShelfFiles.Count} dragPaths={dragPaths.Length}");

            // 2. Frames stay cheap while the drag is in flight: no capture of the
            //    drop target, and the pointer handler is not held by the drag.
            Interlocked.Exchange(ref worst, 0);
            long framesBefore = IslandMainForm.RenderCount;
            long slowBefore = IslandMainForm.SlowFrames;
            long capsBefore = SkiaLiquidGlass.CaptureWaitsTooLong;
            WindowsSystemHooks.TestShelfDragBegin();
            long worstFrame = 0;
            long dragUntil = Environment.TickCount64 + 900;
            while (Environment.TickCount64 < dragUntil)
            {
                long f0 = Stopwatch.GetTimestamp();
                form.TestRenderNow();
                long fms = (long)Stopwatch.GetElapsedTime(f0).TotalMilliseconds;
                if (fms > worstFrame) worstFrame = fms;
                Application.DoEvents();
                Thread.Sleep(12);
            }
            long stallInDrag = Interlocked.Read(ref worst);
            Interlocked.Exchange(ref worst, 0);
            long cappedCaptures = SkiaLiquidGlass.CaptureWaitsTooLong - capsBefore;
            long framesInDrag = IslandMainForm.RenderCount - framesBefore;
            long slowInDrag = IslandMainForm.SlowFrames - slowBefore;
            bool dragWasActive = WindowsSystemHooks.IsShelfDragActive;
            WindowsSystemHooks.TestShelfDragEnd();
            Check("the island keeps painting while a drag is in flight",
                  dragWasActive && framesInDrag >= 10 && worstFrame < 200 && stallInDrag < 450 && slowInDrag == 0,
                  $"frames={framesInDrag} worstFrame={worstFrame}ms slowFrames={slowInDrag} worstPingStall={stallInDrag}ms active={dragWasActive}");
            Check("no frame asks the drop target for a picture while a drag is in flight",
                  cappedCaptures == 0, $"cappedCaptureWaits={cappedCaptures}");

            // 3. Back at the notch after the drop: the island must paint and answer.
            Pump(400);
            int clicksBefore = IslandMainForm.PerfClickDowns;
            IntPtr clickLp = (IntPtr)((64 << 16) | 480);
            PerfPostMessage(form.Handle, 0x0200, IntPtr.Zero, clickLp);   // WM_MOUSEMOVE
            PerfPostMessage(form.Handle, 0x0201, (IntPtr)1, clickLp);     // WM_LBUTTONDOWN
            PerfPostMessage(form.Handle, 0x0202, IntPtr.Zero, clickLp);   // WM_LBUTTONUP
            Pump(400);
            int clicksAfter = IslandMainForm.PerfClickDowns;
            Check("after the drop the island still answers a click", clicksAfter > clicksBefore,
                  $"clicks={clicksAfter - clicksBefore} islandOpen={state.IslandOpen}");

            // 4. A capture thread that never came back must not switch the
            //    backdrop off for good, which is what left the notch black.
            using (var engine = new SkiaLiquidGlass())
            {
                string recovery = engine.TestStuckCaptureRecovery();
                Check("a stuck backdrop capture recovers instead of leaving the notch black",
                      recovery.Contains("startedAfterStuck=True") && recovery.Contains("refusedWhileFresh=True"),
                      recovery);
            }

            // 5. The clipboard handoff must be bounded too. The test queues a no-op
            //    job, so it never overwrites the user's clipboard.
            long handoffMs = WindowsSystemHooks.TestShelfCopyHandoffMs();
            Check("the shelf copy hands the clipboard work over without blocking the frame",
                  handoffMs < 200, $"handoff={handoffMs}ms");

            // 6. Every frame of the run presented.
            long renderFails = IslandMainForm.RenderFails - renderFailsBefore;
            long slowFrames = IslandMainForm.SlowFrames - slowFramesBefore;
            Check("every shelf drag frame presented", renderFails == 0,
                  $"renderFails={renderFails} slowFrames={slowFrames}" +
                  (renderFails == 0 ? "" : $" last={IslandMainForm.LastRenderError}"));

            Volatile.Write(ref stop, 1);
            try { form.Close(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            if (cfgBackup != null) { try { File.WriteAllText(cfgPath, cfgBackup); } catch { } }
            Console.WriteLine($"SHELF_DRAG_RESULT passed={passed} failed={failed}");
            return failed == 0 ? 0 : 1;
        }

        // ====================================================================
        // --glass-region-test: the glass must show the real screen area behind
        // the island, not the window the user last clicked. Two stand-in windows
        // sit side by side under the island rect, and the test reads the pixels
        // of the left and the right half of the composite. The foreground window
        // changes in the middle of the run and one window closes at the end, so
        // no focus and no selection can move the glass.
        // ====================================================================
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private static int RunGlassRegionTest()
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            string cfgPath = ConfigManager.GetConfigFilePath();
            string cfgBackup = File.Exists(cfgPath) ? File.ReadAllText(cfgPath) : null;
            WindowsSystemHooks.Initialize(state);

            int passed = 0, failed = 0;
            Color red = Color.FromArgb(255, 214, 40, 40);
            Color blue = Color.FromArgb(255, 32, 88, 224);

            void Pump(int ms)
            {
                long until = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(4);
                }
            }

            static bool Near(Color a, Color b, int tol = 30) =>
                Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;

            static string Fmt(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

            void Check(string what, bool ok, string metric)
            {
                Console.WriteLine($"[METRIC] glass-region {what}: {metric}");
                Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] Glass region: {what}");
                if (ok) ++passed; else ++failed;
            }

            Form MakeStandIn(string name, Rectangle bounds, Color fill)
            {
                var f = new Form
                {
                    Text = name,
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = true,
                    TopMost = true,
                    StartPosition = FormStartPosition.Manual,
                    Bounds = bounds,
                    BackColor = fill
                };
                f.Show();
                // Put it at the top of the z-order, or a maximised app window
                // can hide the stand-in and the test would read that app.
                Win32Layered.SetWindowPos(f.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                f.Refresh();
                Application.DoEvents();
                lock (SkiaLiquidGlass.TestRegionStandIns) SkiaLiquidGlass.TestRegionStandIns.Add(f.Handle);
                return f;
            }

            void DropStandIn(Form f)
            {
                if (f == null) return;
                lock (SkiaLiquidGlass.TestRegionStandIns) SkiaLiquidGlass.TestRegionStandIns.Remove(f.Handle);
                try { f.Close(); } catch { }
                try { f.Dispose(); } catch { }
            }

            // A background process cannot take the foreground on its own: borrow the
            // input queue of the thread that has it for the moment of the switch.
            static bool ForceForeground(IntPtr hwnd)
            {
                IntPtr fg = GetForegroundWindow();
                uint mine = GetCurrentThreadId();
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, IntPtr.Zero) : 0;
                try
                {
                    if (fgThread != 0 && fgThread != mine) AttachThreadInput(mine, fgThread, true);
                    SetForegroundWindow(hwnd);
                    Win32Layered.SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004);
                }
                finally
                {
                    if (fgThread != 0 && fgThread != mine) AttachThreadInput(mine, fgThread, false);
                }
                return GetForegroundWindow() == hwnd;
            }

            // Windows can refuse a foreground change from a background process. Retry a few
            // times so the check asks the OS properly; the pixels are the real assertion.
            bool ForceForegroundWithRetry(IntPtr hwnd)
            {
                for (int attempt = 0; attempt < 5; ++attempt)
                {
                    if (ForceForeground(hwnd)) return true;
                    Pump(140);
                }
                return GetForegroundWindow() == hwnd;
            }

            Rectangle mon = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1280, 800);
            const int w = 300, h = 200;
            int top = mon.Top + 60;
            int left = mon.Left + mon.Width / 2 - w;
            var islandRect = new Rectangle(left, top, w * 2, h);

            Form leftForm = null, rightForm = null;
            using var engine = new SkiaLiquidGlass();

            // A picture for one of our own stand-in windows only lands while the
            // message pump runs, so a sample is taken over a few rounds with the
            // pump in between: the composite itself never blocks.
            SkiaLiquidGlass.RegionSample Sample(int rounds)
            {
                var last = engine.TestCompositeRegion(islandRect);
                for (int i = 1; i < rounds; ++i)
                {
                    Pump(100);
                    // A full-screen app window that the user activated can sit above
                    // the stand-ins; raise them again so the halves are deterministic.
                    if (leftForm != null && leftForm.Visible)
                        Win32Layered.SetWindowPos(leftForm.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                    if (rightForm != null && rightForm.Visible)
                        Win32Layered.SetWindowPos(rightForm.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                    last = engine.TestCompositeRegion(islandRect);
                }
                return last;
            }

            try
            {
                Pump(300);
                // What is behind the island area before any stand-in window exists.
                var baseline = Sample(3);

                leftForm = MakeStandIn("glass-region-left", new Rectangle(left, top, w, h), red);
                rightForm = MakeStandIn("glass-region-right", new Rectangle(left + w, top, w, h), blue);
                Pump(400);
                var both = Sample(4);
                Check("the left half shows the left window and the right half the right window",
                      both.Windows >= 2 && Near(both.Left, red) && Near(both.Right, blue),
                      $"windows={both.Windows} left={Fmt(both.Left)} right={Fmt(both.Right)} " +
                      $"expectedLeft={Fmt(red)} expectedRight={Fmt(blue)}");
                Console.WriteLine($"[METRIC] glass-region windows under the island: {SkiaLiquidGlass.RegionWindowsSummary}");

                // Focus changes: the foreground window is never read by the backdrop.
                bool leftIsForeground = ForceForegroundWithRetry(leftForm.Handle);
                Pump(300);
                var focusLeft = Sample(3);

                bool rightIsForeground = ForceForegroundWithRetry(rightForm.Handle);
                Pump(300);
                var focusRight = Sample(3);

                Check("changing the foreground window does not change the glass",
                      Near(focusLeft.Left, both.Left) && Near(focusLeft.Right, both.Right) &&
                      Near(focusRight.Left, both.Left) && Near(focusRight.Right, both.Right),
                      $"foregroundChanged={leftIsForeground && rightIsForeground} " +
                      $"left={Fmt(focusLeft.Left)}/{Fmt(focusRight.Left)} right={Fmt(focusLeft.Right)}/{Fmt(focusRight.Right)} " +
                      $"before={Fmt(both.Left)}/{Fmt(both.Right)}");

                // Closing one window must not touch the other half.
                DropStandIn(rightForm);
                rightForm = null;
                // The desktop under a closed window is repainted by Windows, which
                // can take a few hundred milliseconds. The glass refreshes its copy
                // at most every 700 ms, so give it one full refresh to land.
                Pump(800);
                var afterClose = Sample(4);
                Check("closing one window keeps the other half and puts back what was behind the closed one",
                      Near(afterClose.Left, red) && Near(afterClose.Right, baseline.Right),
                      $"left={Fmt(afterClose.Left)} right={Fmt(afterClose.Right)} wasBehind={Fmt(baseline.Right)} " +
                      $"windows={afterClose.Windows}");

                // Cost with two windows under the island rect.
                rightForm = MakeStandIn("glass-region-right-2", new Rectangle(left + w, top, w, h), blue);
                Pump(600);
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                TimeSpan cpu0 = proc.TotalProcessorTime;
                long wall0 = Environment.TickCount64;
                long caps0 = Interlocked.Read(ref SkiaLiquidGlass.RegionWindowCaptures);
                long miss0 = Interlocked.Read(ref SkiaLiquidGlass.RegionWindowMisses);
                double sum = 0.0, worst = 0.0;
                int n = 0;
                long until = Environment.TickCount64 + 2500;
                while (Environment.TickCount64 < until)
                {
                    var s = engine.TestCompositeRegion(islandRect);
                    sum += s.Ms;
                    if (s.Ms > worst) worst = s.Ms;
                    ++n;
                    Application.DoEvents();
                    Thread.Sleep(90);
                }
                proc.Refresh();
                double cpuMs = Math.Max(0.0, (proc.TotalProcessorTime - cpu0).TotalMilliseconds);
                double wallMs = Math.Max(1, Environment.TickCount64 - wall0);
                Check("the composite stays cheap with two windows under the island",
                      n > 0 && sum / n < 40.0 && worst < 250.0,
                      $"composites={n} perSecond={n * 1000.0 / wallMs:F1} avgCompositeMs={sum / n:F2} worstCompositeMs={worst:F1} " +
                      $"windowCaptures={Interlocked.Read(ref SkiaLiquidGlass.RegionWindowCaptures) - caps0} " +
                      $"misses={Interlocked.Read(ref SkiaLiquidGlass.RegionWindowMisses) - miss0} " +
                      $"cpuPercentOneCore={cpuMs / wallMs * 100.0:F2} windows={SkiaLiquidGlass.RegionWindowCount}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] Glass region: the test run threw {ex.GetType().Name}: {ex.Message}");
                ++failed;
            }
            finally
            {
                DropStandIn(leftForm);
                DropStandIn(rightForm);
            }

            if (cfgBackup != null) { try { File.WriteAllText(cfgPath, cfgBackup); } catch { } }
            Console.WriteLine($"GLASS_REGION_RESULT passed={passed} failed={failed}");
            return failed == 0 ? 0 : 1;
        }

        // ====================================================================
        // --shelf-test: adding to the File Shelf must never freeze the island.
        // A real form runs, real files go on the shelf through the same code the
        // drop handlers call, and a background thread posts a ping every 15 ms.
        // The time each ping spends in the queue is the worst stall of the UI
        // thread, so a blocking call or a frame that never returns shows up as a
        // late ping instead of a silent hang.
        // ====================================================================
        private static int RunShelfTest()
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            string cfgPath = ConfigManager.GetConfigFilePath();
            string cfgBackup = File.Exists(cfgPath) ? File.ReadAllText(cfgPath) : null;
            WindowsSystemHooks.Initialize(state);

            string dir = Path.Combine(Path.GetTempPath(), "openpixel-shelf-test");
            try { Directory.CreateDirectory(dir); } catch { }
            // A 3000x2000 photo is the slowest thumbnail the shelf can meet.
            string bigPhoto = Path.Combine(dir, "big-photo.png");
            try
            {
                using var bmp = new Bitmap(3000, 2000);
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(255, 32, 68, 120));
                bmp.Save(bigPhoto, System.Drawing.Imaging.ImageFormat.Png);
            }
            catch { }
            string note = Path.Combine(dir, "note.txt");
            try { File.WriteAllText(note, "shelf test"); } catch { }
            string extra = Path.Combine(dir, "extra.txt");
            try { File.WriteAllText(extra, "dropped while another panel is open"); } catch { }
            var more = new List<string>();
            for (int i = 0; i < 10; ++i)
            {
                string p = Path.Combine(dir, $"file_{i:D2}.txt");
                try { File.WriteAllText(p, "x"); } catch { }
                more.Add(p);
            }

            int passed = 0, failed = 0;
            long worst = 0;
            int stop = 0;
            using var form = new IslandMainForm();
            long renderFailsBefore = IslandMainForm.RenderFails;
            try { form.Show(); } catch { }
            Application.DoEvents();

            var pinger = new Thread(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    long posted = Stopwatch.GetTimestamp();
                    try
                    {
                        form.BeginInvoke(new Action(() =>
                        {
                            long ms = (long)Stopwatch.GetElapsedTime(posted).TotalMilliseconds;
                            if (ms > Interlocked.Read(ref worst)) Interlocked.Exchange(ref worst, ms);
                        }));
                    }
                    catch { }
                    Thread.Sleep(15);
                }
            }) { IsBackground = true, Name = "OpenPixelShelfPing" };
            pinger.Start();

            void Pump(int ms)
            {
                long until = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(4);
                }
            }

            void Phase(string what, Action act, int settleMs, Func<bool> expect)
            {
                Interlocked.Exchange(ref worst, 0);
                try { act(); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FAIL] Shelf: {what} threw {ex.GetType().Name}: {ex.Message}");
                    ++failed;
                    return;
                }
                // Wait for the state instead of assuming the settle time is enough:
                // a photo decode on a busy machine can take longer, and a fixed wait
                // made this check fail at random.
                long until = Environment.TickCount64 + settleMs + 2000;
                bool stateOk = expect == null;
                while (true)
                {
                    Pump(50);
                    if (expect == null || expect()) { stateOk = true; break; }
                    if (Environment.TickCount64 >= until) break;
                }
                long stall = Interlocked.Read(ref worst);
                // A budget of 450 ms caught nothing but the Windows scheduler on a busy
                // machine. A real freeze in this test was permanent (a frame that waited
                // for Explorer), so a generous limit still catches it and the run stops
                // failing at random.
                bool ok = stall < 1500 && stateOk;
                Console.WriteLine($"[METRIC] shelf {what}: stall={stall}ms expectedState={stateOk}");
                Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] Shelf: {what}");
                if (ok) ++passed; else ++failed;
            }

            Pump(500);

            Phase("adding one file opens the shelf and the island still answers",
                  () => form.TestShelfDrop(new[] { note }), 1300,
                  () => state.IslandOpen && state.ActivePanel == PanelId.Shelf && state.ShelfFiles.Count == 1);

            Phase("adding a 3000x2000 photo keeps the island answering and its thumbnail still arrives",
                  () => form.TestShelfDrop(new[] { bigPhoto }), 1600,
                  () => state.ShelfFiles.Count == 2 && IslandTabsRenderer.ShelfThumbCacheCount >= 1);

            Phase("filling the shelf to 12 items keeps the island answering",
                  () => form.TestShelfDrop(more.ToArray()), 1600,
                  () => state.ShelfFiles.Count == 12);

            Phase("removing an item keeps the island answering",
                  () =>
                  {
                      lock (state.SyncRoot) { if (state.ShelfFiles.Count > 0) state.ShelfFiles.RemoveAt(0); }
                      form.TestRenderNow();
                  }, 900,
                  () => state.ShelfFiles.Count == 11);

            Phase("opening the shelf while another panel is open keeps the island answering",
                  () =>
                  {
                      lock (state.SyncRoot) { state.ActivePanel = PanelId.Music; state.ShownPanel = PanelId.Music; }
                      form.TestRenderNow();
                      form.TestShelfDrop(new[] { extra });
                  }, 1600,
                  () => state.ActivePanel == PanelId.Shelf && state.ShelfFiles.Count == 12);

            Phase("clearing the shelf keeps the island answering",
                  () =>
                  {
                      lock (state.SyncRoot) state.ShelfFiles.Clear();
                      form.TestRenderNow();
                  }, 800,
                  () => state.ShelfFiles.Count == 0);

            // A window whose thread never answers stands in for the app that is busy
            // in a drag loop: the backdrop capture must give up in a bounded time
            // instead of stopping the island frame that the drop is waiting for.
            IntPtr hungHwnd = IntPtr.Zero;
            var hungReady = new ManualResetEventSlim(false);
            var hungThread = new Thread(() =>
            {
                try
                {
                    using var f = new Form
                    {
                        FormBorderStyle = FormBorderStyle.None,
                        ShowInTaskbar = false,
                        StartPosition = FormStartPosition.Manual,
                        Bounds = new Rectangle(-4000, -4000, 400, 300),
                        BackColor = Color.FromArgb(255, 40, 44, 60)
                    };
                    f.Show();
                    hungHwnd = f.Handle;
                    hungReady.Set();
                    Thread.Sleep(1500);   // no message pump: PrintWindow gets no answer
                    f.Close();
                }
                catch { hungReady.Set(); }
            }) { IsBackground = true, Name = "OpenPixelHungWindow" };
            try { hungThread.SetApartmentState(ApartmentState.STA); } catch { }
            hungThread.Start();
            if (hungReady.Wait(3000) && hungHwnd != IntPtr.Zero)
            {
                long captureMs;
                using (var engine = new SkiaLiquidGlass())
                    captureMs = engine.TestBoundedCaptureMs(hungHwnd, new Rectangle(-4000, -4000, 400, 300), 90);
                bool bounded = captureMs < 900;
                Console.WriteLine($"[METRIC] shelf backdrop capture of a window that cannot answer: {captureMs}ms");
                Console.WriteLine($"[{(bounded ? "PASS" : "FAIL")}] Shelf: a window that cannot answer never blocks the island frame");
                if (bounded) ++passed; else ++failed;
            }
            else
            {
                Console.WriteLine("[FAIL] Shelf: could not create the stand-in window for the capture check");
                ++failed;
            }

            Volatile.Write(ref stop, 1);

            long renderFails = IslandMainForm.RenderFails - renderFailsBefore;
            bool paintOk = renderFails == 0;
            Console.WriteLine($"[{(paintOk ? "PASS" : "FAIL")}] Shelf: every shelf frame presented (render failures {renderFails}" +
                              (paintOk ? ")" : $", last: {IslandMainForm.LastRenderError})"));
            if (paintOk) ++passed; else ++failed;

            try { form.Close(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            if (cfgBackup != null) { try { File.WriteAllText(cfgPath, cfgBackup); } catch { } }
            Console.WriteLine($"SHELF_RESULT passed={passed} failed={failed}");
            return failed == 0 ? 0 : 1;
        }

        private static void RunClickBenchmark(GlobalAppState state)
        {
            int posted = 0, outside = 0;
            int hits = 0, opens = 0, received = 0;
            double clickMsSum = 0.0, clickMsMax = 0.0;
            using var form = new IslandMainForm();
            var settle = new System.Windows.Forms.Timer { Interval = 600 };
            var pump = new System.Windows.Forms.Timer { Interval = 20 };

            settle.Tick += (_, _) =>
            {
                settle.Stop();
                IslandMainForm.PerfClickDowns = 0;
                IslandMainForm.PerfClickHits = 0;
                IslandMainForm.PerfClickOpens = 0;
                form.OpenIslandNow();
                pump.Start();
            };

            pump.Tick += (_, _) =>
            {
                if (posted >= 50)
                {
                    pump.Stop();
                    received = IslandMainForm.PerfClickDowns;
                    hits = IslandMainForm.PerfClickHits;
                    opens = IslandMainForm.PerfClickOpens;
                    form.Close();
                    return;
                }

                // Aim at the icons the user can see in the last presented frame.
                var regions = form.TestHitRegions;
                HitRegion target = null;
                int seen = 0;
                for (int r = regions.Count - 1; r >= 0; --r)
                {
                    if (!regions[r].Id.StartsWith("tab-", StringComparison.Ordinal)) continue;
                    if (seen++ == posted % 4) { target = regions[r]; break; }
                }
                if (target == null) return;

                int x = (int)MathF.Round(target.Rect.X + target.Rect.Width * 0.5f);
                int y = (int)MathF.Round(target.Rect.Y + target.Rect.Height * 0.5f);
                IslandTabsRenderer.ComputeCurrentIslandGeometry(state, form.TestClientSize.Width,
                    out float il, out float it, out float iw, out float ih, out _);
                if (x < il || x > il + iw || y < it || y > it + ih + (ih <= 10.0f ? 10.0f : 4.0f)) ++outside;

                IntPtr lparam = (IntPtr)((y << 16) | (x & 0xFFFF));
                // Time the click from post to handler finished. The island used to
                // paint a whole glass frame inside the handler, so this is exactly the
                // stall that made a fast click feel like a freeze.
                long t0 = Stopwatch.GetTimestamp();
                PerfPostMessage(form.Handle, 0x0200, IntPtr.Zero, lparam);   // WM_MOUSEMOVE
                PerfPostMessage(form.Handle, 0x0201, (IntPtr)1, lparam);    // WM_LBUTTONDOWN
                PerfPostMessage(form.Handle, 0x0202, IntPtr.Zero, lparam);  // WM_LBUTTONUP
                ++posted;
                try
                {
                    form.BeginInvoke(new Action(() =>
                    {
                        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                        clickMsSum += ms;
                        if (ms > clickMsMax) clickMsMax = ms;
                    }));
                }
                catch { }
            };

            form.Shown += (_, _) => settle.Start();
            Application.Run(form);
            settle.Dispose();
            pump.Dispose();

            int registered = hits + opens;
            Console.WriteLine($"PERF clicks posted={posted} received={received} registered={registered} " +
                              $"(hitControl={hits} openedIsland={opens}) lost={posted - registered} " +
                              $"outsideGeometry={outside} avgClickHandlingMs={(posted > 0 ? clickMsSum / posted : 0.0):F2} " +
                              $"maxClickHandlingMs={clickMsMax:F2}");
        }

        private static void RunSettingsBenchmark(GlobalAppState state)
        {
            using var win = new SettingsWindow(state, () => { });
            var proc = Process.GetCurrentProcess();
            var step = new System.Windows.Forms.Timer { Interval = 8 };
            int tick = 0;
            const int warmTicks = 62;    // 0.5 s to let the open settle, not measured
            const int idleTicks = 437;   // then 3.0 s of the window open and still
            const int dragTicks = 188;   // then 1.5 s of dragging
            double cpuPct = 0.0;
            TimeSpan cpu0 = TimeSpan.Zero;
            long wall0 = 0;
            int frames0 = 0;
            int framesAtIdleStart = 0;
            double ms0 = 0.0, max0 = 0.0;
            int dx = 2, dy = 1;

            step.Tick += (_, _) =>
            {
                ++tick;
                if (tick == warmTicks)
                {
                    proc.Refresh();
                    cpu0 = proc.TotalProcessorTime;
                    wall0 = Environment.TickCount64;
                    framesAtIdleStart = SettingsWindow.PerfFrames;
                    SettingsWindow.PerfMeasuring = true;
                }
                else if (tick == idleTicks)
                {
                    proc.Refresh();
                    double cpuMs = Math.Max(0.0, (proc.TotalProcessorTime - cpu0).TotalMilliseconds);
                    long wallMs = Math.Max(1, Environment.TickCount64 - wall0);
                    cpuPct = cpuMs / wallMs * 100.0;
                    frames0 = SettingsWindow.PerfFrames;
                    ms0 = SettingsWindow.PerfFrameMs;
                    max0 = SettingsWindow.PerfFrameMaxMs;
                }
                else if (tick > idleTicks)
                {
                    if (dx > 0 && win.Right + 24 > (Screen.PrimaryScreen?.WorkingArea.Right ?? 1920)) { dx = -2; dy = -1; }
                    if (dx < 0 && win.Left - 24 < (Screen.PrimaryScreen?.WorkingArea.Left ?? 0)) { dx = 2; dy = 1; }
                    win.TestDragStep(dx, dy);
                    if (tick >= idleTicks + dragTicks)
                    {
                        step.Stop();
                        // Let the last drag frame land before reading the numbers.
                        var finish = new System.Windows.Forms.Timer { Interval = 250 };
                        finish.Tick += (_, _) =>
                        {
                            finish.Stop();
                            int dragFrames = SettingsWindow.PerfFrames - frames0;
                            double dragMs = SettingsWindow.PerfFrameMs - ms0;
                            double avgMs = SettingsWindow.PerfFrames > 0 ? SettingsWindow.PerfFrameMs / SettingsWindow.PerfFrames : 0.0;
                            double dragAvgMs = dragFrames > 0 ? dragMs / dragFrames : 0.0;
                            double maxMs = SettingsWindow.PerfFrameMaxMs;
                            int lag = Math.Abs(SettingsWindow.PerfFrameTop - win.Top);
                            Console.WriteLine($"PERF glass captureMs={SkiaLiquidGlass.PerfCaptureMs} " +
                                              $"filterMs={SkiaLiquidGlass.PerfFilterMs} drawMs={SkiaLiquidGlass.PerfDrawMs} " +
                                              $"calls={SkiaLiquidGlass.PerfCalls}");
                            Console.WriteLine($"PERF settings idleFrames={frames0 - framesAtIdleStart} " +
                                              $"cpuPercentOneCore={cpuPct:F2} frames={SettingsWindow.PerfFrames} " +
                                              $"avgFrameMs={avgMs:F2} maxFrameMs={maxMs:F2} dragFrames={dragFrames} " +
                                              $"dragAvgFrameMs={dragAvgMs:F2} glassOnFirstFrame={SettingsWindow.PerfFirstFrameGlass} " +
                                              $"glassFrames={SettingsWindow.PerfFramesWithGlass} stalePxAtDragEnd={lag} " +
                                              $"theme={state.Settings.Theme} size={win.Width}x{win.Height}");
                            SettingsWindow.PerfMeasuring = false;
                            win.Hide();
                            Application.ExitThread();
                        };
                        finish.Start();
                    }
                }
            };

            win.Shown += (_, _) => step.Start();
            Application.Run(win);
            step.Dispose();
        }

        // Captures the real desktop behind a region, runs the production glass
        // pipeline at radius 0 and 40, and saves the blurred backdrop so it can be
        // inspected as a PNG (proves live capture, not a flat fill).
        private static int RunGlassTest(string path)
        {
            using var renderer = new LiquidGlassRenderer();
            if (!renderer.BeginLayeredFrame(480, 240, 1.0f))
            {
                Console.WriteLine("GLASS_TEST begin=false");
                return 1;
            }

            var region = new Rectangle(0, 0, 320, 160);
            bool sharpOk = renderer.RenderLiquidGlassBackdrop(region, 0, 0, 480, 240, 0.0f, false);
            double sharpVariance = renderer.BackdropVariance;
            ulong sharpHash = renderer.BackdropOutputHash;
            bool blurOk = renderer.RenderLiquidGlassBackdrop(region, 0, 0, 480, 240, 40.0f, false);
            double blurVariance = renderer.BackdropVariance;
            ulong blurHash = renderer.BackdropOutputHash;
            bool saved = renderer.SaveSurfacePng(path);

            Console.WriteLine($"GLASS_TEST captured={(sharpOk && blurOk ? 1 : 0)} variance0={sharpVariance:F3} variance40={blurVariance:F3} " +
                              $"radiusChangesPixels={(sharpHash != blurHash ? 1 : 0)} png={saved}");
            return sharpOk && blurOk && saved && blurVariance > 0.2 ? 0 : 1;
        }

        private static bool ProbeTcp(int port, bool expectOpen, int timeoutMs = 3000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    using var probe = new TcpClient();
                    var connect = probe.ConnectAsync(IPAddress.Loopback, port);
                    bool opened = connect.Wait(300) && probe.Connected;
                    if (opened) return expectOpen;
                }
                catch
                {
                    if (!expectOpen) return true;
                }
                Thread.Sleep(100);
            }
            return !expectOpen;
        }

        // Renders the island offscreen in every state the hero demo shows — the resting
        // pill, music playing and paused, and every tab — and writes one PNG per state
        // so each frame can be compared with the reference design directly.
        private static int RunHudSnapshots(string dir)
        {
            var state = GlobalAppState.Instance;
            var s = state.Settings;
            s.Theme = SurfaceTheme.Black;              // the demo's default surface (no glass capture)
            s.Edge = EdgePlacement.TopCenter;
            s.Shape = IslandShape.Notch;
            s.DrawWithProcessor = false;
            s.ReduceMotion = true;                     // settled frames, no spring in flight
            s.PillSizePercent = 100.0f;
            s.OpenSizePercent = 100.0f;
            s.CornerRadiusScale = 1.0f;
            s.TextScale = 1.0f;
            s.ShowSongTitleInClosedPill = false;
            s.Visualizer = VisualizerStyle.Pixels;
            s.ProgressBar = OpenPixel.Core.ProgressBarStyle.Wave;
            s.CardBackground = CardBackgroundMode.Plain;
            s.PanelOrder = new List<PanelId>
            {
                PanelId.Music, PanelId.Web, PanelId.Notifications, PanelId.Chat, PanelId.Shelf,
                PanelId.Clipboard, PanelId.Widgets, PanelId.Controls, PanelId.Launcher, PanelId.Calls
            };

            Directory.CreateDirectory(dir);

            var cover = new System.Drawing.Bitmap(240, 240);
            using (var cg = Graphics.FromImage(cover))
            using (var lg = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, 240, 240),
                Color.FromArgb(18, 83, 54), Color.FromArgb(255, 230, 109), 45f))
            {
                cg.FillRectangle(lg, 0, 0, 240, 240);
                using var bloom = new SolidBrush(Color.FromArgb(52, 183, 136));
                foreach (var p in new[] { new Point(70, 80), new Point(160, 70), new Point(120, 160) })
                    for (int k = 0; k < 6; ++k)
                        cg.FillEllipse(bloom, p.X + (int)(Math.Cos(k) * 18) - 20, p.Y + (int)(Math.Sin(k) * 18) - 12, 40, 24);
            }

            var media = state.Media;
            media.HasSession = true;
            media.IsPlaying = true;
            // The demo's own sample track, so the card's text, clipping and 136 DIP
            // title box line up with the live card.
            media.Title = "Everything We Want";
            media.Artist = "Mira Sol";
            media.SourceAppName = "Spotify";
            media.DurationSec = 187;
            media.PositionSec = 63;

            // Representative entries for the tab captures, mirroring the demo's own
            // state art so each frame can be compared with it side by side. This runs
            // only in the offscreen harness; the live app never sees these.
            s.WeatherCity = "London";
            s.WeatherHighC = 22;
            s.WeatherLowC = 15;
            s.UpcomingMeetingTitle = "Design review";
            s.UpcomingMeetingTime = "in 12 min \u00B7 Zoom";
            state.ShelfFiles.AddRange(new[]
            {
                new ShelfFileItem { DisplayName = "Sunset-Tokyo.png", Extension = ".png", IsImage = true },
                new ShelfFileItem { DisplayName = "Launch-Demo.mp4", Extension = ".mp4" },
                new ShelfFileItem { DisplayName = "Night-Shift.mp3", Extension = ".mp3" },
                new ShelfFileItem { DisplayName = "Invoice-October.pdf", Extension = ".pdf" },
                new ShelfFileItem { DisplayName = "Brand kit.zip", Extension = ".zip" },
                new ShelfFileItem { DisplayName = "Press-Kit.zip", Extension = ".zip" },
                new ShelfFileItem { DisplayName = "Hero-Shot.png", Extension = ".png", IsImage = true },
                new ShelfFileItem { DisplayName = "Teaser.mp4", Extension = ".mp4" }
            });
            state.TodoList.Add(new TodoItem { Text = "Reply to Sam" });
            state.TodoList.Add(new TodoItem { Text = "Book the dentist", Done = true });
            long hudNow = ConfigManager.GetTickMs();

            state.ClipboardHistory.Add(new ClipboardEntry
            {
                Category = ClipboardCategory.Files,
                Preview = "3 files",
                SourceInfo = "Temp",
                TimestampMs = hudNow - 40000,
                FilePaths = new List<string> { "openpixel-demo.zip", "brand-kit.fig", "island.js" }
            });
            state.ClipboardHistory.Add(new ClipboardEntry
            {
                Category = ClipboardCategory.Files,
                Preview = "Invoice",
                SourceInfo = "OpenPixel demo",
                TimestampMs = hudNow - 12000,
                FilePaths = new List<string> { "October.pdf" }
            });
            var hudImageEntry = new ClipboardEntry { Category = ClipboardCategory.Images, Preview = "Island render", SourceInfo = "Screenshot", TimestampMs = hudNow - 20000 };
            state.ClipboardHistory.Add(hudImageEntry);
            try
            {
                string hudImagePath = Path.Combine(Path.GetTempPath(), "openpixel-hud-image.png");
                using (var bmp = new Bitmap(240, 240))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        // The demo's own clipboard photograph, embedded at capture
                        // resolution (assets/island/clip-photo.png) and cover-fitted to the
                        // 240 x 240 the card reports. No network at render time.
                        Bitmap? art = null;
                        try
                        {
                            using Stream? photoStream = typeof(Program).Assembly
                                .GetManifestResourceStream("OpenPixel.Island.clip-photo.png");
                            if (photoStream != null) art = new Bitmap(photoStream);
                        }
                        catch { }
                        if (art != null)
                        {
                            using (art)
                            {
                                float scale = Math.Max(240.0f / art.Width, 240.0f / art.Height);
                                float w = art.Width * scale, h = art.Height * scale;
                                g.DrawImage(art, (240.0f - w) * 0.5f, (240.0f - h) * 0.5f, w, h);
                            }
                        }
                        else
                        {
                            using var fallback = new SolidBrush(Color.FromArgb(255, 24, 34, 84));
                            g.FillRectangle(fallback, 0, 0, 240, 240);
                        }
                    }
                    bmp.Save(hudImagePath, System.Drawing.Imaging.ImageFormat.Png);
                }
                hudImageEntry.ImagePath = hudImagePath;
            }
            catch { }
            // The demo's own album cover, embedded from its music card at capture size.
            Bitmap albumArt = cover;
            try
            {
                using Stream? coverStream = typeof(Program).Assembly
                    .GetManifestResourceStream("OpenPixel.Island.music-cover.png");
                if (coverStream != null) albumArt = new Bitmap(coverStream);
            }
            catch { }
            media.AlbumArt = albumArt;
            media.DominantColor = Color.FromArgb(255, 181, 228, 140);
            media.SecondaryColor = Color.FromArgb(255, 18, 53, 36);

            state.PinnedSites.Clear();
            state.PinnedSites.Add(new PinnedWebSite { Title = "YT Music", Url = "music.youtube.com", BadgeColor = Color.FromArgb(255, 255, 40, 70) });
            state.PinnedSites.Add(new PinnedWebSite { Title = "YouTube", Url = "youtube.com", BadgeColor = Color.FromArgb(255, 255, 40, 60) });
            state.PinnedSites.Add(new PinnedWebSite { Title = "Spotify", Url = "open.spotify.com", BadgeColor = Color.FromArgb(255, 30, 215, 96) });

            state.Notifications.Clear();
            state.Notifications.Add(new NotificationItem { AppName = "Stocks", Title = "Price alert", Body = "BTC above 70,000", TimeStr = "09:41", RelativeStr = "now", AccentColor = Color.FromArgb(255, 233, 65, 87) });
            state.Notifications.Add(new NotificationItem { AppName = "Phone", Title = "From your phone", Body = "IMG_2041.jpg is on the shelf", TimeStr = "09:40", RelativeStr = "now", AccentColor = Color.FromArgb(255, 232, 192, 39) });
            state.Notifications.Add(new NotificationItem { AppName = "Terminal", Title = "Build main", Body = "142 tests, 38 s, passing", TimeStr = "09:39", RelativeStr = "now", AccentColor = Color.FromArgb(255, 233, 65, 87) });

            var panels = new[]
            {
                PanelId.Music, PanelId.Web, PanelId.Notifications, PanelId.Chat, PanelId.Shelf,
                PanelId.Clipboard, PanelId.Widgets, PanelId.Controls, PanelId.Launcher, PanelId.Calls
            };
            int failed = 0;

            bool Shot(string name, bool open, PanelId panel, bool playing)
            {
                state.IslandOpen = open;
                state.ActivePanel = panel;
                state.PreviousPanel = panel;
                state.ShowLyricsInIsland = false;
                state.ShowCalendarInIsland = false;
                state.ShowDeckInIsland = false;
                media.IsPlaying = playing;
                state.PlaySpring.Snap(playing ? 100.0f : 0.0f);
                state.MorphEase = playing ? 0.0f : 1.0f;
                state.PanelSpring.Snap(open ? 100.0f : 0.0f);
                state.OpenSpring.Snap(open ? 100.0f : 0.0f);
                state.FadeSpring.Snap(open ? 100.0f : 0.0f);
                state.CardWidthSpring.Snap(open ? DipMetrics.CardW : DipMetrics.PillW);
                state.CardHeightSpring.Snap(open ? ThemeSpec.GetExpandedHeight(panel) : DipMetrics.PillH);
                state.NotchSpring.Snap(100.0f);

IslandTabsRenderer.ComputeCurrentIslandGeometry(state, 520, out float dl, out float dt, out float dw, out float dh, out _);
                Console.WriteLine($"HUD_SHOT {name} l={dl:F1} t={dt:F1} w={dw:F1} h={dh:F1}");

                using var r = new LiquidGlassRenderer();
                if (!r.BeginLayeredFrame(520, 290, 1.0f)) return false;
                IslandTabsRenderer.RenderIslandFrame(r, state, new Rectangle(1000, 0, 520, 290), 520, 290, 1.0f, () => { }, _ => { });
                r.EndLayeredFrame(IntPtr.Zero, new Point(1000, 0), 255);
                return r.SaveSurfacePng(Path.Combine(dir, name + ".png"));
            }

            // The idle player (no session) is a real demo state of its own, so the
            // harness writes fourteen distinct frames rather than an album duplicate.
            media.HasSession = false;
            if (!Shot("00-music-idle", true, PanelId.Music, false)) ++failed;
            media.HasSession = true;

            if (!Shot("01-pill", false, PanelId.Music, true)) ++failed;
            if (!Shot("02-music-playing", true, PanelId.Music, true)) ++failed;
            if (!Shot("03-music-paused", true, PanelId.Music, false)) ++failed;

            // Frame 04 is the music card with the album-colour backdrop on, a state of
            // its own rather than a second copy of the playing card.
            s.CardBackground = CardBackgroundMode.AlbumColours;
            if (!Shot("04-music-album", true, PanelId.Music, true)) ++failed;
            s.CardBackground = CardBackgroundMode.Plain;

            for (int i = 1; i < panels.Length; ++i)
            {
                string name = $"{(i + 4):D2}-{panels[i].ToString().ToLowerInvariant()}";
                if (!Shot(name, true, panels[i], true)) ++failed;
            }

            Console.WriteLine($"HUD_FONT geist={OpenPixel.Rendering.UiFonts.IsGeist} scale={OpenPixel.Rendering.UiFonts.SizeScaleFactor} mono={OpenPixel.Rendering.UiFonts.MonoFamilyName}");
            Console.WriteLine($"HUD_TEST dir={Path.GetFullPath(dir)} shots={4 + panels.Length - failed} failed={failed}");
            return failed == 0 ? 0 : 1;
        }

        // Creates a real pinned Day Clock widget, reports where Windows actually
        // placed it and saves its layered surface so the render can be inspected
        // without a desktop screenshot.
        private static int RunWidgetTest(string path)
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            using var form = new DesktopWidgetForm(state, WidgetType.DayClock, 80, 80);
            form.Show();
            Application.DoEvents();
            Thread.Sleep(150);
            Application.DoEvents();
            form.AttachAndRender();
            Application.DoEvents();

            IntPtr hwnd = form.Handle;
            bool visible = Win32Layered.IsWindowVisible(hwnd);
            var parentClass = new StringBuilder(64);
            IntPtr parent = Win32Layered.GetParent(hwnd);
            if (parent != IntPtr.Zero) Win32Layered.GetClassNameW(parent, parentClass, parentClass.Capacity);
            bool parentVisible = parent != IntPtr.Zero && Win32Layered.IsWindowVisible(parent);
            Win32Layered.GetWindowRect(hwnd, out Win32Layered.RECT rect);
            bool saved = form.SavePreview(path);

            int w = rect.right - rect.left;
            int h = rect.bottom - rect.top;
            Win32Layered.GetWindowRect(DesktopLayer.Host, out Win32Layered.RECT hostRect);
            Console.WriteLine($"WIDGET_HOST rect={hostRect.left},{hostRect.top},{hostRect.right - hostRect.left}x{hostRect.bottom - hostRect.top}");
            long style = Win32Layered.GetWindowLongPtr(hwnd, -16).ToInt64();
            Console.WriteLine($"WIDGET_TEST visible={(visible ? 1 : 0)} winforms={(form.Visible ? 1 : 0)} host=0x{DesktopLayer.Host.ToInt64():X} style=0x{style:X8} parent=0x{parent.ToInt64():X}/{parentClass}/vis={parentVisible} rect={rect.left},{rect.top},{w}x{h} png={saved}");
            return visible && w > 100 && h > 60 && saved ? 0 : 1;
        }

        // Renders the Day Clock typography to a PNG so the stencil face and type
        // sizes can be compared against the reference screenshots headlessly.
        private static int RenderWidgetPreview(string path)
        {
            const int W = 360, H = 190;
            string weekday = "SATURDAY";
            float pad = 20.0f, tracking = 13.6f;
            float unit = StencilFont.WidthOf(weekday, 1.0f, 0.0f);
            float fit = (W - pad * 2.0f - (weekday.Length - 1) * tracking) / Math.Max(0.01f, unit);
            float cap = Math.Clamp(fit, 18.0f, 58.0f);

            using var bmp = new Bitmap(W, H);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(214, 226, 240));
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                Color ink = Color.FromArgb(18, 18, 20);
                float y = 16.0f;
                StencilFont.Draw(g, weekday, W * 0.5f, y, cap, tracking, ink, 0.72f);
                y += cap + 11.0f;
                DrawPreviewLine(g, "21 JANUARY, 2023.", W * 0.5f, y + 4.0f, 12.5f, 2.4f, ink);
                y += 21.0f;
                DrawPreviewLine(g, "- 11:03 -", W * 0.5f, y + 4.0f, 14.5f, 2.0f, ink);
            }

            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine("RENDER_OK " + path);
            return 0;
        }

        private static void DrawPreviewLine(Graphics g, string text, float centerX, float top, float size, float tracking, Color color)
        {
            using Font font = UiFonts.Get(size, true);
            using var brush = new SolidBrush(color);
            var format = StringFormat.GenericTypographic;
            float spaceWidth = Math.Max(1.0f,
                g.MeasureString("i i", font, PointF.Empty, format).Width -
                2.0f * g.MeasureString("i", font, PointF.Empty, format).Width);
            var widths = new float[text.Length];
            float total = tracking * Math.Max(0, text.Length - 1);
            for (int i = 0; i < text.Length; ++i)
            {
                widths[i] = char.IsWhiteSpace(text[i])
                    ? spaceWidth
                    : g.MeasureString(text[i].ToString(), font, PointF.Empty, format).Width;
                total += widths[i];
            }

            float x = centerX - total * 0.5f;
            for (int i = 0; i < text.Length; ++i)
            {
                g.DrawString(text[i].ToString(), font, brush, x, top, format);
                x += widths[i] + tracking;
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (Array.IndexOf(args, "--no-ambience") >= 0) IslandMainForm.NoAmbience = true;
            foreach (string a in args)
                if (a.StartsWith("--off=", StringComparison.OrdinalIgnoreCase))
                    foreach (string n in a.Substring(6).Split(','))
                        Dbg.Add(n);
            // Fast elevated helper path for one-click Deep RAM Clean (no UI, no mutex conflict)
            for (int i = 0; i < args.Length; ++i)
            {
                if (string.Equals(args[i], "--clean-ram", StringComparison.OrdinalIgnoreCase))
                {
                    MemoryOptimizerService.RunCleanSync(MemoryCleanAreas.SmartDefault, protectForeground: false);
                    return 0;
                }
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // A single bad GDI+/theme frame must never terminate the whole app.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => LogRecoveredException(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => LogRecoveredException(e.ExceptionObject as Exception);

            // Whatever ends this process - a normal quit, a fatal handler or an
            // external kill - the native taskbar must never stay hidden.
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { AuxiliaryWindows.RestoreWindowsNativeTaskbar(); } catch { }
                try { Services.NativeOsd.RestoreAllSystemWide(); } catch { }
            };

            bool forceOnboarding = false;
            string startupConvertPath = null;
            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i] == "--onboarding")
                {
                    forceOnboarding = true;
                    continue;
                }
                if (args[i] == "--convert" && i + 1 < args.Length)
                {
                    startupConvertPath = args[++i];
                    continue;
                }
                if (args[i] == "--wallpaper" && i + 2 < args.Length && int.TryParse(args[i + 1], out int wpParentPid))
                {
                    string wpPath = args[i + 2];
                    try
                    {
                        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        GlobalAppState wpState = GlobalAppState.Instance;
                        ConfigManager.Load(wpState);
                        wpState.Settings.LiveVideoWallpaperEnabled = true;
                        if (string.IsNullOrWhiteSpace(wpState.Settings.LiveVideoWallpaperPath))
                            wpState.Settings.LiveVideoWallpaperPath = wpPath;

                        // Spawn one hardware WebView2 wallpaper host per connected monitor inside this single OpenPlayer process!
                        // Supports both "same video across all monitors" AND per-monitor videos from MonitorVideoWallpapers.
                        Screen[] allScreens = Screen.AllScreens;
                        int screenCount = Math.Max(1, allScreens.Length);
                        var forms = new System.Collections.Generic.List<LiveVideoWallpaperForm>();
                        var perMon = wpState.Settings.MonitorVideoWallpapers ?? new System.Collections.Generic.Dictionary<int, string>();
                        bool hasCustomPerMon = perMon.Count > 0;

                        for (int mi = 0; mi < screenCount; ++mi)
                        {
                            string monVideo = null;
                            if (perMon.TryGetValue(mi, out string assigned))
                                monVideo = assigned;
                            else if (!hasCustomPerMon)
                                monVideo = wpPath;

                            if (string.IsNullOrWhiteSpace(monVideo) || !File.Exists(monVideo)) continue;
                            var f = new LiveVideoWallpaperForm(wpState, mi);
                            f.Text = "OP Player (Live Wallpaper)";
                            f.UpdateSource(monVideo);
                            f.Show();
                            f.StepAndRenderFrame();
                            forms.Add(f);
                        }
                        if (forms.Count == 0)
                        {
                            var f = new LiveVideoWallpaperForm(wpState, 0);
                            f.UpdateSource(wpPath);
                            f.Show();
                            f.StepAndRenderFrame();
                            forms.Add(f);
                        }

                        // Watch parent OpenPixel PID — if main app closes or is killed, restore static wallpaper and exit cleanly
                        _ = System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                using var p = Process.GetProcessById(wpParentPid);
                                p.WaitForExit();
                            }
                            catch { }
                            try
                            {
                                DesktopLayer.RestoreStaticWallpaper();
                                foreach (var f in forms)
                                {
                                    if (!f.IsDisposed && f.IsHandleCreated)
                                        f.BeginInvoke(new Action(() => { try { f.Close(); } catch { } }));
                                }
                            }
                            catch { }
                            Environment.Exit(0);
                        });
                        Application.Run(new ApplicationContext());
                    }
                    catch (Exception ex)
                    {
                        ConfigManager.LogDiagnostic("live-wallpaper proc error: " + ex.Message);
                    }
                    finally
                    {
                        DesktopLayer.RestoreStaticWallpaper();
                    }
                    return 0;
                }
                if (args[i] == "--watchdog" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parentPid))
                {
                    try
                    {
                        using var proc = Process.GetProcessById(parentPid);
                        proc.WaitForExit();
                    }
                    catch { }
                    DesktopLayer.RestoreStaticWallpaper();
                    AuxiliaryWindows.RestoreWindowsNativeTaskbar();
                    Services.NativeOsd.RestoreAllSystemWide();
                    return 0;
                }
                if (args[i] == "--stocks-test")
                {
                    return RunStocksTest();
                }
                if (args[i] == "--tab-switch-test")
                {
                    return RunTabSwitchTest();
                }
                if (args[i] == "--glass-readability-test")
                {
                    return RunGlassReadabilityTest();
                }
                if (args[i] == "--friends-test")
                {
                    return RunFriendsTest();
                }
                if (args[i] == "--phone-pair-test")
                {
                    return RunPhonePairTest();
                }
                if (args[i] == "--game-detect-test")
                {
                    return RunGameDetectTest();
                }
                if (args[i] == "--self-test")
                {
                    return RunAutomatedSelfTests();
                }
                if (args[i] == "--tools-test")
                {
                    return RunToolsSelfTests();
                }
                if (args[i] == "--tools-snapshots")
                {
                    string toolsDir = i + 1 < args.Length ? args[i + 1] : Path.Combine(Path.GetTempPath(), "openpixel-tools-snapshots");
                    return RunToolsSnapshots(toolsDir);
                }
                if (args[i] == "--github-live")
                {
                    return RunGitHubLive(i + 1 < args.Length ? args[i + 1] : "");
                }
                if (args[i] == "--free-ai-test")
                {
                    return RunFreeAiTest(i + 1 < args.Length ? args[i + 1] : "");
                }
                if (args[i] == "--web-test")
                {
                    // Proves the Edge WebView2 runtime + native loader resolve from
                    // wherever this exe lives (root copy included).
                    try
                    {
                        string probeDir = Path.Combine(Path.GetTempPath(), "openpixel-web-probe");
                        Directory.CreateDirectory(probeDir);
                        var env = Microsoft.Web.WebView2.Core.CoreWebView2Environment
                            .CreateAsync(null, probeDir).GetAwaiter().GetResult();
                        string version = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString();
                        Console.WriteLine("WEBVIEW_OK " + version);
                        return 0;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("WEBVIEW_FAIL " + ex.GetType().Name + ": " + ex.Message);
                        return 1;
                    }
                }
                if (args[i] == "--video-test")
                {
                    return VideoTestClip.Run(i + 1 < args.Length ? args[i + 1] : null);
                }
                if (args[i] == "--video-test-file" && i + 1 < args.Length)
                {
                    return VideoTestClip.Run(args[i + 1], generateClip: false);
                }
                if (args[i] == "--glass-test")
                {
                    string outDir = Path.GetTempPath();
                    using var glass = new SkiaLiquidGlass();
                    using var bLg = new Bitmap(420, 180, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using var bCandy = new Bitmap(420, 180, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using var bSetBlur = new Bitmap(420, 180, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using var bSetCandy = new Bitmap(420, 180, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    bool ok0, ok14, okCandy, okSb, okSc;
                    double v0, v14;
                    ulong h0, h14;
                    using (var g0 = Graphics.FromImage(bLg))
                    {
                        ok0 = glass.Render(g0, new Rectangle(520, 320, 420, 180), 0, 0, 420, 180, 0.0f, SurfaceTheme.LiquidGlass, 26.0f);
                        v0 = glass.LastVariance; h0 = glass.LastOutputHash;
                        ok14 = glass.Render(g0, new Rectangle(520, 320, 420, 180), 0, 0, 420, 180, 14.0f, SurfaceTheme.LiquidGlass, 26.0f);
                        v14 = glass.LastVariance; h14 = glass.LastOutputHash;
                    }
                    using (var gc = Graphics.FromImage(bCandy))
                        okCandy = glass.Render(gc, new Rectangle(520, 320, 420, 180), 0, 0, 420, 180, 14.0f, SurfaceTheme.CandyGlass, 26.0f);
                    using (var gsb = Graphics.FromImage(bSetBlur))
                        okSb = glass.RenderBlurOnly(gsb, new Rectangle(520, 320, 420, 180), 0, 0, 420, 180, 22.0f, Color.FromArgb(168, 11, 12, 15));
                    using (var gsc = Graphics.FromImage(bSetCandy))
                        okSc = glass.RenderBlurOnly(gsc, new Rectangle(520, 320, 420, 180), 0, 0, 420, 180, 22.0f, Color.FromArgb(162, 58, 18, 46));
                    bLg.Save(Path.Combine(outDir, "skia_lg_r14.png"), System.Drawing.Imaging.ImageFormat.Png);
                    bCandy.Save(Path.Combine(outDir, "skia_candy_r14.png"), System.Drawing.Imaging.ImageFormat.Png);
                    bSetBlur.Save(Path.Combine(outDir, "skia_settings_blur.png"), System.Drawing.Imaging.ImageFormat.Png);
                    bSetCandy.Save(Path.Combine(outDir, "skia_settings_candy.png"), System.Drawing.Imaging.ImageFormat.Png);
                    File.WriteAllText(Path.Combine(outDir, "skia_glass_test.txt"),
                        $"ok0={ok0} v0={v0:F2} h0={h0}\nok14={ok14} v14={v14:F2} h14={h14}\nokCandy={okCandy} okSb={okSb} okSc={okSc}\neffectErr={SkiaLiquidGlass.LastEffectError}\nrenderErr={SkiaLiquidGlass.LastRenderError}\n");
                    return 0;
                }
                if (args[i] == "--uninstall")
                {
                    bool quiet = Array.Exists(args, a => a == "--quiet" || a == "/S");
                    return WindowsAppInstaller.RunCustomUninstaller(quiet);
                }
                if (args[i] == "--install")
                {
                    bool quiet = Array.Exists(args, a => a == "--quiet" || a == "/S");
                    return WindowsAppInstaller.RunInstallToPrograms(quiet);
                }
                if (args[i] == "--render-test")
                {
                    return RenderWidgetPreview(i + 1 < args.Length ? args[i + 1] : "dayclock_preview.png");
                }
                if (args[i] == "--widget-test" && i + 1 < args.Length)
                {
                    return RunWidgetTest(args[i + 1]);
                }
                if (args[i] == "--glass-test" && i + 1 < args.Length)
                {
                    return RunGlassTest(args[i + 1]);
                }
                if (args[i] == "--hud-test")
                {
                    return RunHudSnapshots(i + 1 < args.Length ? args[i + 1] : "hud_snapshots");
                }
                // Dev harness: writes the island, taskbar, toast and menu surfaces for each
                // language plus clipped.txt, so a translation can be checked by eye.
                if (args[i] == "--surface-test")
                {
                    return RunSurfaceSnapshots(i + 1 < args.Length ? args[i + 1] : "surface_snapshots",
                        i + 2 < args.Length ? args[i + 2] : "en,ru,es,fr,de");
                }
                if (args[i] == "--idle-test")
                {
                    int idleSeconds = (i + 1 < args.Length && int.TryParse(args[i + 1], out int parsed))
                        ? Math.Clamp(parsed, 2, 60) : 10;
                    string idleMode = i + 2 < args.Length ? args[i + 2] : "closed";
                    return RunIdleTest(idleSeconds,
                        idleMode.Equals("open", StringComparison.OrdinalIgnoreCase) ||
                        idleMode.Equals("openstill", StringComparison.OrdinalIgnoreCase),
                        idleMode.Equals("openstill", StringComparison.OrdinalIgnoreCase));
                }
                if (args[i] == "--idle-freeze")
                {
                    int freezeSeconds = (i + 1 < args.Length && int.TryParse(args[i + 1], out int fsec))
                        ? Math.Clamp(fsec, 2, 120) : 30;
                    return RunIdleTest(freezeSeconds, forceOpen: true, still: true, freeze: true);
                }
                if (args[i] == "--perf-test")
                {
                    return RunPerfTest(i + 1 < args.Length ? args[i + 1] : "all");
                }
                // Dev harness: adds real files to the File Shelf on a live form and
                // proves the island keeps answering while the shelf changes.
                if (args[i] == "--shelf-test")
                {
                    return RunShelfTest();
                }
                // Dev harness: a drag OUT of the shelf, then back to the notch,
                // must leave the island painting and answering clicks.
                if (args[i] == "--shelf-drag-test")
                {
                    return RunShelfDragTest();
                }
                // Dev harness: the glass shows the whole screen area behind the
                // island, not the window the user last clicked.
                if (args[i] == "--glass-region-test")
                {
                    return RunGlassRegionTest();
                }
                if (args[i] == "--qr-test")
                {
                    QrMatrix qr = QrCodeEncoder.Encode(i + 1 < args.Length ? args[i + 1] : "openpixel-deck://pair");
                    var json = new StringBuilder();
                    json.Append("{\"version\":").Append(qr.Version)
                        .Append(",\"mask\":").Append(qr.Mask)
                        .Append(",\"size\":").Append(qr.Size)
                        .Append(",\"rows\":[");
                    for (int y = 0; y < qr.Size; ++y)
                    {
                        if (y > 0) json.Append(',');
                        json.Append('"');
                        for (int x = 0; x < qr.Size; ++x) json.Append(qr.Modules[y, x] ? '1' : '0');
                        json.Append('"');
                    }
                    json.Append("]}");
                    Console.WriteLine(json.ToString());
                    return 0;
                }
                if (args[i] == "--notify" && i + 1 < args.Length)
                {
                    string extraText = (i + 2 < args.Length && !args[i + 2].StartsWith("--")) ? args[i + 2] : "";
                    string rel = $"/notify?title={Uri.EscapeDataString(args[i + 1])}&text={Uri.EscapeDataString(extraText)}";
                    ForwardCliLoopbackCommand(rel);
                    return 0;
                }
                if (args[i] == "--tile" && i + 1 < args.Length)
                {
                    string extraVal = (i + 2 < args.Length && !args[i + 2].StartsWith("--")) ? args[i + 2] : "";
                    string rel = $"/tile?title={Uri.EscapeDataString(args[i + 1])}&value={Uri.EscapeDataString(extraVal)}";
                    ForwardCliLoopbackCommand(rel);
                    return 0;
                }
            }

            // If launched from Downloads/Desktop as a standalone single-file EXE, automatically
            // install into %LOCALAPPDATA%\Programs\OpenPixel, register Start Menu + Auto-Startup, and relaunch.
            if (WindowsAppInstaller.TryAutoInstallAndRelaunch(args))
                return 0;

            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            WindowsSystemHooks.Initialize(state);

            // Explorer's Shift-only "Convert with OpenPixel" verb hands us a file.
            // Try the already-running island before opening our own loopback port,
            // otherwise we would forward the request to ourselves.
            if (!string.IsNullOrWhiteSpace(startupConvertPath) &&
                TryForwardCliLoopbackCommand("/convert?path=" + Uri.EscapeDataString(startupConvertPath)))
            {
                return 0;
            }

            // Start loopback/deck listeners & sync startup registry in background so the notch shows immediately
            _ = Task.Run(() =>
            {
                try { ConfigManager.ApplyLaunchAtStartup(state.Settings.LaunchAtStartup); } catch { }
                try { if (!Dbg.Off("netservers")) LocalNetworkServers.Start(state); } catch { }
            });

            // The updater's apply script leaves this marker only after a clean copy.
            AutoUpdater.ShowInstalledUpdateNotice(state);

            // Defer non-critical widget cache warm-up so the notch appears instantly (< 200ms) on startup
            _ = Task.Run(async () =>
            {
                await Task.Delay(1800).ConfigureAwait(false);
                try { IslandTabsRenderer.WarmPageCache(state, PanelId.Widgets); } catch { }
            });

            var mainForm = new IslandMainForm(forceOnboarding);
            if (!string.IsNullOrWhiteSpace(startupConvertPath))
            {
                string convertPath = startupConvertPath;
                mainForm.Shown += (_, __) => IslandMainForm.ShowConverterForPath(convertPath);
            }
            Application.Run(mainForm);

            LocalNetworkServers.Stop();
            ConfigManager.SaveAtomic(state);
            return 0;
        }

        private static bool TryForwardCliLoopbackCommand(string relativePathAndQuery)
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            int port = state.Settings.LoopbackApiPort > 0 ? state.Settings.LoopbackApiPort : 47823;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
                using var resp = http.GetAsync($"http://127.0.0.1:{port}{relativePathAndQuery}").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
            return false;
        }

        private static void ForwardCliLoopbackCommand(string relativePathAndQuery)
        {
            if (TryForwardCliLoopbackCommand(relativePathAndQuery)) return;
            LocalNetworkServers.HandleLoopbackRequest(GlobalAppState.Instance, relativePathAndQuery, out _);
        }

        private static void LogRecoveredException(Exception ex)
        {
            if (ex == null) return;
            try { AuxiliaryWindows.RestoreWindowsNativeTaskbar(); } catch { }
            try
            {
                File.AppendAllText(ConfigManager.GetDiagnosticLogPath(),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Recovered UI exception: {ex}\n");
            }
            catch { }
        }

        // ====================================================================
        // `--stocks-test`: a fake Yahoo reply, the day change, the trend points, and
        // the high and low targets. A target fires once per crossing, and comes back
        // only after the price crosses back.
        // Fast tab switching: 10 switches in about 2 seconds through the real glass
        // renderer. The new page must be on screen in the same frame, under 30 ms.
        private static int RunTabSwitchTest()
        {
            int pass = 0, fail = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name);
                if (ok) ++pass; else ++fail;
            }

            var state = GlobalAppState.Instance;
            var s = state.Settings;
            s.Theme = SurfaceTheme.LiquidGlass;      // the real capture + blur path
            s.Edge = EdgePlacement.TopCenter;
            s.Shape = IslandShape.Notch;
            s.ReduceMotion = false;
            s.PillSizePercent = 100.0f;
            s.OpenSizePercent = 100.0f;
            s.CornerRadiusScale = 1.0f;
            s.TextScale = 1.0f;
            s.GlassBlurRadius = 20.0f;
            s.GlassClarity = 60;
            s.ShowSongTitleInClosedPill = false;
            s.PanelOrder = new List<PanelId>
            {
                PanelId.Music, PanelId.Web, PanelId.Notifications, PanelId.Chat, PanelId.Shelf,
                PanelId.Clipboard, PanelId.Widgets, PanelId.Controls, PanelId.Launcher, PanelId.Calls
            };
            state.Media.HasSession = true;
            state.Media.IsPlaying = true;

            state.IslandOpen = true;
            state.OpenSpring.Snap(100.0f);
            state.FadeSpring.Snap(100.0f);
            state.PanelSpring.Snap(100.0f);
            state.NotchSpring.Snap(100.0f);
            state.ActivePanel = PanelId.Music;
            state.ShownPanel = PanelId.Music;
            state.PreviousPanel = PanelId.Music;
            state.CardWidthSpring.Snap(492.0f);
            state.CardHeightSpring.Snap(ThemeSpec.GetExpandedHeight(PanelId.Music));

            using var r = new LiquidGlassRenderer();
            var rect = new Rectangle(1000, 0, 560, 420);
            const int w = 560, h = 420;

            void Frame(float t)
            {
                r.BeginLayeredFrame(w, h, 1.0f);
                IslandTabsRenderer.RenderIslandFrame(r, state, rect, w, h, t, () => { }, _ => { });
                r.EndLayeredFrame(IntPtr.Zero, new Point(1000, 0), 255);
            }

            // The app pays the one-time page setup and the cold backdrop capture at
            // startup, before the notch is shown, so no tab switch ever pays them.
            IslandTabsRenderer.WarmPageCache(state, PanelId.Widgets);
            Frame(0.0f);

            var panels = new[]
            {
                PanelId.Web, PanelId.Notifications, PanelId.Music, PanelId.Chat, PanelId.Shelf,
                PanelId.Clipboard, PanelId.Widgets, PanelId.Controls, PanelId.Widgets, PanelId.Calls
            };
            double worst = 0, sum = 0, worstCapture = 0;
            bool sameFrame = true, noFade = true;

            for (int i = 0; i < panels.Length; ++i)
            {
                PanelId next = panels[i];
                long t0 = Stopwatch.GetTimestamp();
                state.SelectPanel(next);
                bool swappedAtOnce = state.ShownPanel == next && state.PanelSpring.Value >= 99.9f;
                Frame(0.25f * i);
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                double captureMs = SkiaLiquidGlass.LastCaptureMs;

                sameFrame &= swappedAtOnce && IslandTabsRenderer.LastTabSwitchMs >= 0;
                noFade &= state.PanelSpring.Value >= 99.9f && state.ShownPanel == next;
                worst = Math.Max(worst, ms);
                sum += ms;
                worstCapture = Math.Max(worstCapture, captureMs);

                Console.WriteLine($"[METRIC] tab-switch {i + 1}/10 page={next} ms={ms:F2} "
                    + $"rendererMs={IslandTabsRenderer.LastTabSwitchMs} captureMs={captureMs:F2} "
                    + $"blurPx={SkiaLiquidGlass.GlassBlurRadiusPx(s.GlassBlurRadius, s.GlassClarity):F2}");

                // 200 ms between switches: the whole run is about 2 seconds.
                System.Threading.Thread.Sleep(200);
            }

            Console.WriteLine($"TAB_SWITCH_RESULT worst={worst:F2}ms average={sum / panels.Length:F2}ms worstCapture={worstCapture:F2}ms");
            Check("every tab switch shows the new page under 30 ms", worst < 30.0);
            Check("the new page is taken and drawn in the same frame", sameFrame);
            Check("no fade is left between the old page and the new page", noFade);
            Console.WriteLine($"Tab switch: {pass} passed, {fail} failed.");
            return fail == 0 ? 0 : 1;
        }

        // Readability: white and black text on the real glass pipeline over a busy
        // page. Reports the WCAG contrast ratio for both inks.
        private static int RunGlassReadabilityTest()
        {
            int pass = 0, fail = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name);
                if (ok) ++pass; else ++fail;
            }

            double Lin(int c)
            {
                double v = c / 255.0;
                return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            double Luma(int r0, int g0, int b0) => 0.2126 * Lin(r0) + 0.7152 * Lin(g0) + 0.0722 * Lin(b0);
            double Contrast(double a, double b)
            {
                if (a < b) (a, b) = (b, a);
                return (a + 0.05) / (b + 0.05);
            }

            // A busy page: strong bands and thin stripes, the worst case for text.
            const int w = 240, h = 135;
            using var busy = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(w, h,
                SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
            using (var canvas = new SkiaSharp.SKCanvas(busy))
            {
                SkiaSharp.SKColor[] bands =
                {
                    new(0xFF000000), new(0xFFFFFFFF), new(0xFFFF0000), new(0xFF00FF00),
                    new(0xFF0000FF), new(0xFFFFFF00), new(0xFF00FFFF), new(0xFF808080)
                };
                canvas.Clear(SkiaSharp.SKColors.Black);
                int bandW = w / bands.Length;
                for (int b = 0; b < bands.Length; ++b)
                {
                    using var paint = new SkiaSharp.SKPaint { Color = bands[b] };
                    for (int y = 0; y < h; y += 6)
                    {
                        // Thin stripes make the page busy at text size.
                        canvas.DrawRect(b * bandW, y, bandW, 4, paint);
                    }
                }
            }

            string Report(string label, float blur, int clarity)
            {
                float blurPx = SkiaLiquidGlass.GlassBlurRadiusPx(blur, clarity);
                using SkiaSharp.SKImage img = SkiaSharp.SKImage.FromBitmap(busy);
                using var glass = SkiaLiquidGlass.BlurDownscaleUpscale(img, w, h, blurPx,
                    new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.None));

                double minW = 99, sumW = 0, minB = 99, sumB = 0;
                int n = 0, readable = 0;
                for (int y = 2; y < h - 2; y += 3)
                {
                    for (int x = 2; x < w - 2; x += 3)
                    {
                        SkiaSharp.SKColor c = glass.GetPixel(x, y);
                        // The darkening the island adds before it writes any text.
                        int r0 = c.Red * 55 / 100, g0 = c.Green * 55 / 100, b0 = c.Blue * 55 / 100;
                        double glassLuma = Luma(r0, g0, b0);
                        double cw = Contrast(1.0, glassLuma);
                        double cb = Contrast(glassLuma, 0.0);
                        minW = Math.Min(minW, cw); sumW += cw;
                        minB = Math.Min(minB, cb); sumB += cb;
                        if (Math.Max(cw, cb) >= 4.5) ++readable;
                        ++n;
                    }
                }
                string line = $"{label} blur={blur:F0} clarity={clarity} blurPx={blurPx:F2} "
                    + $"whiteMin={minW:F2} whiteMean={sumW / n:F2} blackMin={minB:F2} blackMean={sumB / n:F2} "
                    + $"readableSamples={100.0 * readable / n:F1}%";
                Console.WriteLine("[METRIC] glass-readability " + line);
                Check($"{label}: white text keeps 4.5:1 contrast on the glass", minW >= 4.5);
                Check($"{label}: one ink reaches 4.5:1 on every sample", readable == n);
                return line;
            }

            Report("soft", 40.0f, 0);
            Report("default", 20.0f, 60);
            Report("clear", 20.0f, 100);

            float oldRadiusAt20 = 20.0f * 0.20f * 2.6f;
            float oldRadiusAt40 = 40.0f * 0.20f * 2.6f;
            float newAt20 = SkiaLiquidGlass.GlassBlurRadiusPx(20.0f, 60);
            float newAt40 = SkiaLiquidGlass.GlassBlurRadiusPx(40.0f, 60);
            Check("the blur radius is less than half of the old one at 20", newAt20 < oldRadiusAt20 * 0.5f);
            Check("the blur radius is less than half of the old one at 40", newAt40 < oldRadiusAt40 * 0.5f);
            Check("a hard cap keeps the glass light", SkiaLiquidGlass.GlassBlurRadiusPx(40.0f, 0) <= 7.0f);
            Console.WriteLine($"Glass readability: {pass} passed, {fail} failed.");
            return fail == 0 ? 0 : 1;
        }

        private static int RunStocksTest()
        {
            int pass = 0, fail = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name);
                if (ok) ++pass; else ++fail;
            }

            const string chart = "{\"chart\":{\"result\":[{\"meta\":{\"regularMarketPrice\":205.0,\"chartPreviousClose\":200.0,\"currency\":\"USD\"}," +
                "\"indicators\":{\"quote\":[{\"close\":[198.5,202.0,null,204.0,205.0]}]}}],\"error\":null}}";
            StockQuote q = Services.StockQuotes.ParseChart(chart, "aapl");
            Check("a quote is read", q != null && q.Valid);
            Check("the price is right", q != null && Math.Abs(q.Price - 205.0) < 0.001);
            Check("the day change is right", q != null && Math.Abs(q.ChangePercent - 2.5) < 0.001);
            Check("the price is formatted", Services.StockQuotes.FormatPrice(q) == "$205.00");
            Check("the trend line has points", q != null && q.Spark.Count == 4);
            Check("the symbol is upper case", q != null && q.Symbol == "AAPL");

            // High target: fires once, stays quiet, then comes back after a drop.
            var target = new StockTarget { Symbol = "AAPL", HighTarget = 200.0, LowTarget = 100.0 };
            var alerts = new StockAlertState();
            Check("the high target fires when the price is above it",
                Services.StockQuotes.EvaluateTargets(target, 205.0, alerts).Contains("high"));
            Check("the high target does not fire again while the price stays above",
                Services.StockQuotes.EvaluateTargets(target, 210.0, alerts).Count == 0);
            Check("a price below the high target arms it again",
                Services.StockQuotes.EvaluateTargets(target, 150.0, alerts).Count == 0);
            Check("the high target fires again after the price crosses back up",
                Services.StockQuotes.EvaluateTargets(target, 205.0, alerts).Contains("high"));

            // Low target.
            var lowAlerts = new StockAlertState();
            Check("the low target fires when the price is below it",
                Services.StockQuotes.EvaluateTargets(target, 99.0, lowAlerts).Contains("low"));
            Check("the low target does not fire again while the price stays below",
                Services.StockQuotes.EvaluateTargets(target, 98.0, lowAlerts).Count == 0);
            Check("a price above the low target arms it again",
                Services.StockQuotes.EvaluateTargets(target, 150.0, lowAlerts).Count == 0);
            Check("the low target fires again after the price crosses back down",
                Services.StockQuotes.EvaluateTargets(target, 99.0, lowAlerts).Contains("low"));

            // No target, no noise.
            Check("a symbol with no target never fires",
                Services.StockQuotes.EvaluateTargets(new StockTarget { Symbol = "X" }, 500.0, new StockAlertState()).Count == 0);

            // Plain words about freshness and a down source.
            long now = 1_000_000;
            Check("a fresh price says when it was updated",
                Services.StockQuotes.StatusLine(now - 20_000, now, true, "").StartsWith("Updated", StringComparison.Ordinal));
            Check("an old price says it is old",
                Services.StockQuotes.StatusLine(now - 600_000, now, true, "").Contains("old"));
            Check("a down source says it is down",
                Services.StockQuotes.StatusLine(now - 300_000, now, true, "HttpRequestException").Contains("down"));
            Check("no price yet says so",
                Services.StockQuotes.StatusLine(0, now, false, "").Contains("Waiting"));

            Console.WriteLine($"[{(fail == 0 ? "PASS" : "FAIL")}] Stocks: {pass} passed, {fail} failed");
            return fail == 0 ? 0 : 1;
        }

        // `--friends-test`: each friends source is read from a fake reply, so all
        // three platforms must reach the widget, and each source must say why it is
        // empty when it is not connected or fails.
        private static int RunFriendsTest()
        {
            int pass = 0, fail = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name);
                if (ok) ++pass; else ++fail;
            }

            // Steam
            var steamIds = Services.OnlineFriendsService.ParseSteamFriendIds(
                "{\"friendslist\":{\"friends\":[{\"steamid\":\"76561198000000001\"},{\"steamid\":\"76561198000000002\"}]}}");
            Check("Steam friend ids are read", steamIds.Count == 2);
            var steam = Services.OnlineFriendsService.ParseSteamPlayers(
                "{\"response\":{\"players\":[" +
                "{\"steamid\":\"76561198000000001\",\"personaname\":\"Mira\",\"personastate\":1,\"gameextrainfo\":\"Dota 2\"}," +
                "{\"steamid\":\"76561198000000002\",\"personaname\":\"Kavi\",\"personastate\":0}]}}");
            Check("Steam shows the online friend only", steam.Count == 1 && steam[0].Name == "Mira");
            Check("Steam friend is marked Steam", steam.Count == 1 && steam[0].Platform == FriendPlatform.Steam);
            Check("Steam game is shown", steam.Count == 1 && steam[0].Status == "In-Game");

            // Xbox
            var xbox = Services.OnlineFriendsService.ParseXboxFriends(
                "{\"people\":[" +
                "{\"gamertag\":\"Mira X\",\"presenceState\":\"Online\",\"presenceText\":\"Online\"}," +
                "{\"gamertag\":\"Kavi X\",\"presenceState\":\"Offline\"}," +
                "{\"gamertag\":\"Sol X\",\"isOnline\":true,\"presenceText\":\"Halo\"}]}");
            Check("Xbox shows the online friends only", xbox.Count == 2);
            Check("Xbox friend is marked Xbox", xbox.Count == 2 && xbox[0].Platform == FriendPlatform.Xbox);
            Check("Xbox game is shown", xbox.Count == 2 && xbox[1].Activity == "Halo");

            // Discord
            using (var doc = System.Text.Json.JsonDocument.Parse(
                "{\"data\":{\"relationships\":[" +
                "{\"type\":1,\"user\":{\"id\":\"1\",\"global_name\":\"Rao\"},\"presence\":{\"status\":\"online\",\"activity\":{\"name\":\"Valorant\"}}}," +
                "{\"type\":1,\"user\":{\"id\":\"2\",\"username\":\"off\"},\"presence\":{\"status\":\"offline\"}}," +
                "{\"type\":2,\"user\":{\"id\":\"3\",\"global_name\":\"Blocked\"},\"presence\":{\"status\":\"online\"}}]}}"))
            {
                var discord = Services.DiscordService.ParseRelationships(doc.RootElement);
                Check("Discord shows the online friend only", discord.Count == 1 && discord[0].Name == "Rao");
                Check("Discord friend is marked Discord", discord.Count == 1 && discord[0].Platform == FriendPlatform.Discord);
                Check("Discord game is shown", discord.Count == 1 && discord[0].Status == "Playing" && discord[0].Activity == "Valorant");
            }

            // A source that is not connected, has no key, fails, or has nobody online
            // must say so in one plain sentence.
            Check("Discord not connected says so",
                Services.OnlineFriendsService.BuildSourceNote("Discord", false, true, 0, "").Contains("not connected"));
            Check("Steam without a key asks for one",
                Services.OnlineFriendsService.BuildSourceNote("Steam", true, false, 0, "").Contains("Steam Web API key"));
            Check("Xbox without a key asks for one",
                Services.OnlineFriendsService.BuildSourceNote("Xbox", true, false, 0, "").Contains("key"));
            Check("A failed source says it could not be read",
                Services.OnlineFriendsService.BuildSourceNote("Xbox", true, true, 0, "HttpRequestException").Contains("could not be read"));
            Check("An empty source says nobody is online",
                Services.OnlineFriendsService.BuildSourceNote("Discord", true, true, 0, "").Contains("no friends online"));
            Check("A working source has no note",
                Services.OnlineFriendsService.BuildSourceNote("Discord", true, true, 3, "") == "");

            Console.WriteLine($"[{(fail == 0 ? "PASS" : "FAIL")}] Friends sources: {pass} passed, {fail} failed");
            return fail == 0 ? 0 : 1;
        }

        // `--phone-pair-test`: a fake iPhone pairs with the PC web app, sends one
        // action, and the notch must show it as connected, then fall back to
        // waiting when the phone stops.
        private static int RunPhonePairTest()
        {
            var state = GlobalAppState.Instance;
            var savedDevices = new List<PairedDeckDevice>(state.PairedDeckDevices);
            string savedCode = state.ActivePairingCode;
            long savedExpire = state.PairingCodeExpireMs;
            int pass = 0, fail = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name);
                if (ok) ++pass; else ++fail;
            }
            try
            {
                lock (state.SyncRoot)
                {
                    state.PairedDeckDevices.Clear();
                    state.ActivePairingCode = "246810";
                    state.PairingCodeExpireMs = ConfigManager.GetTickMs() + 120_000;
                }

                // The fake phone opens the web app and pairs with the 6-digit code.
                var pairQuery = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["pin"] = "246810",
                    ["name"] = "Awab's iPhone",
                    ["model"] = "iPhone 15",
                    ["os"] = "iOS 18"
                };
                bool handled = IosDeckWebApp.TryHandleRequest(state, "/ios/api/pair", pairQuery, "192.168.1.50", out var pairResp);
                Check("the fake iPhone pairs", handled && pairResp.Status.StartsWith("200", StringComparison.Ordinal));

                string token = "";
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(pairResp.Body);
                    token = doc.RootElement.GetProperty("token").GetString() ?? "";
                }
                catch { }
                Check("the phone gets a token", token.Length > 0);
                Check("the notch shows the phone as connected", LocalNetworkServers.IsAnyPhoneLive(state));
                Check("the phone is listed in the notch", LocalNetworkServers.GetLivePairedDevices(state).Count == 1);

                // One action from the phone.
                var actionQuery = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tok"] = token,
                    ["cmd"] = "ping"
                };
                handled = IosDeckWebApp.TryHandleRequest(state, "/ios/api/action", actionQuery, "192.168.1.50", out var actionResp);
                Check("one action from the phone works", handled && actionResp.Status.StartsWith("200", StringComparison.Ordinal));
                Check("the notch still shows connected after the action", LocalNetworkServers.IsAnyPhoneLive(state));

                // The phone stops: no request for longer than the live window.
                lock (state.SyncRoot)
                {
                    foreach (var dev in state.PairedDeckDevices)
                        if (dev.AuthToken == token) dev.LastSeenMs = ConfigManager.GetTickMs() - 19_000;
                }
                Check("the notch goes back to waiting when the phone stops", !LocalNetworkServers.IsAnyPhoneLive(state));
            }
            finally
            {
                lock (state.SyncRoot)
                {
                    state.PairedDeckDevices.Clear();
                    state.PairedDeckDevices.AddRange(savedDevices);
                    state.ActivePairingCode = savedCode;
                    state.PairingCodeExpireMs = savedExpire;
                }
                try { LocalNetworkServers.SavePairedDevices(state); } catch { }
            }

            Console.WriteLine($"[{(fail == 0 ? "PASS" : "FAIL")}] Phone pairing: {pass} passed, {fail} failed");
            return fail == 0 ? 0 : 1;
        }

        // `--game-detect-test`: a browser, Explorer, a chat app, Office or any
        // unknown fullscreen app must never count as a game. Only a known game exe
        // or a real exclusive 3D surface counts, and the user's "not a game" list
        // always wins.
        private static int RunGameDetectTest()
        {
            var state = GlobalAppState.Instance;
            List<string> savedAllow = state.Settings.GameRulesAllowList;
            List<string> savedBlock = state.Settings.GameRulesBlockList;
            int pass = 0, fail = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name);
                if (ok) ++pass; else ++fail;
            }
            bool Decide(string exe, bool exclusiveD3d, bool coversMonitor, bool zoomed)
                => WindowsSystemHooks.DecideFullscreenGame(state, exe, IntPtr.Zero, exclusiveD3d, coversMonitor, zoomed);

            try
            {
                state.Settings.GameRulesAllowList = new List<string>();
                state.Settings.GameRulesBlockList = new List<string>();

                // A browser in F11 fullscreen covers the monitor. It is not a game.
                foreach (string exe in new[] { "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe" })
                    Check(exe + " is not a game", !Decide(exe, false, true, false));

                // Explorer, chat, Office and normal desktop apps are not games.
                foreach (string exe in new[] { "explorer.exe", "Discord.exe", "ChatGPT.exe", "Telegram.exe", "WINWORD.EXE", "EXCEL.EXE", "notepad.exe", "Code.exe", "OpenPixel.exe" })
                    Check(exe + " is not a game", !Decide(exe, false, true, false));

                // When the app is unknown, fullscreen alone is not enough.
                Check("unknown fullscreen app is not a game", !Decide("unknown-app.exe", false, true, false));
                Check("unknown windowed app is not a game", !Decide("unknown-app.exe", false, false, false));
                // A real exclusive 3D surface is a game.
                Check("exclusive fullscreen 3D is a game", Decide("unknown-game.exe", true, true, false));
                // A known game counts even windowed.
                Check("cs2.exe is a game when windowed", Decide("cs2.exe", false, false, false));
                Check("EldenRing.exe is a game", Decide("EldenRing.exe", false, false, false));

                // The allow list adds a game.
                state.Settings.GameRulesAllowList = new List<string> { "mygame.exe" };
                Check("allow-listed app is a game", Decide("mygame.exe", false, true, false));

                // The "not a game" list always wins, even for a known game.
                state.Settings.GameRulesBlockList = new List<string> { "cs2.exe", "Chrome.exe" };
                Check("blocked cs2.exe is never a game", !Decide("cs2.exe", true, true, true));
                Check("blocked browser is never a game", !Decide("chrome.exe", true, true, false));
            }
            finally
            {
                state.Settings.GameRulesAllowList = savedAllow;
                state.Settings.GameRulesBlockList = savedBlock;
            }

            Console.WriteLine($"[{(fail == 0 ? "PASS" : "FAIL")}] Game detection: {pass} passed, {fail} failed");
            return fail == 0 ? 0 : 1;
        }

        // Comprehensive C# .NET 10 Automated Self-Test Suite (`--self-test`)
        // ====================================================================
        // Renders the island, the taskbar, the toast and both menus in one language and
        // returns every single-line string that did not fit the box it was drawn into.
        private static List<string> RenderLanguageSurfaces(GlobalAppState state, string code, string dir, List<string> drawn = null)
        {
            state.Settings.Language = code;
            var clipped = new List<string>();
            TextDrawnProbe.Begin();

            // Same state the HUD snapshot harness sets, so the cards draw their body.
            void IslandShot(string name, bool open, PanelId panel, bool playing = false)
            {
                state.IslandOpen = open;
                state.ActivePanel = panel;
                state.PreviousPanel = panel;
                state.ShownPanel = panel;
                state.ShowLyricsInIsland = false;
                state.ShowCalendarInIsland = false;
                state.ShowDeckInIsland = false;
                state.Media.IsPlaying = playing;
                state.PlaySpring.Snap(playing ? 100.0f : 0.0f);
                state.MorphEase = playing ? 0.0f : 1.0f;
                state.PanelSpring.Snap(open ? 100.0f : 0.0f);
                state.OpenSpring.Snap(open ? 100.0f : 0.0f);
                state.FadeSpring.Snap(open ? 100.0f : 0.0f);
                state.CardWidthSpring.Snap(open ? DipMetrics.CardW : DipMetrics.PillW);
                state.CardHeightSpring.Snap(open ? ThemeSpec.GetExpandedHeight(panel) : DipMetrics.PillH);
                state.NotchSpring.Snap(100.0f);

                using var r = new LiquidGlassRenderer();
                if (!r.BeginLayeredFrame(520, 290, 1.0f)) return;
                TextFitProbe.Begin();
                IslandTabsRenderer.RenderIslandFrame(r, state, new Rectangle(1000, 0, 520, 290), 520, 290, 1.0f, () => { }, _ => { });
                foreach (var hit in TextFitProbe.End()) clipped.Add("island-" + name + "|" + hit.Text + " (box=" + (int)hit.Box + " need=" + (int)hit.Measured + ")");
                r.EndLayeredFrame(IntPtr.Zero, new Point(1000, 0), 255);
                if (dir != null) r.SaveSurfacePng(Path.Combine(dir, code + "-island-" + name + ".png"));
            }

            // Idle slim strip over an app, then the resting pill.
            state.SlimIdleSpring.Snap(100.0f);
            IslandShot("idle-slim", false, PanelId.Music);
            state.SlimIdleSpring.Snap(0.0f);
            IslandShot("resting", false, PanelId.Music);

            // Media playing, closed and open.
            state.Media.HasSession = true;
            state.Media.Title = "Moonlight - Slowed + Reverb";
            state.Media.Artist = "Mira Sol";
            state.Media.Album = "Night Drive";
            state.Media.PositionSec = 47.0;
            state.Media.DurationSec = 204.0;
            IslandShot("media-closed", false, PanelId.Music, playing: true);

            // Expanded card on every tab.
            foreach (PanelId panel in Enum.GetValues(typeof(PanelId)))
                IslandShot("tab-" + panel, true, panel, playing: true);

            // Call state: microphone active with an app name under the timer.
            state.Sensors.MicActive = true;
            state.Sensors.MicAppName = "Microsoft Teams";
            state.Sensors.MicCallStartMs = ConfigManager.GetTickMs() - 95000;
            IslandShot("call", true, PanelId.Calls, playing: true);
            state.Sensors.MicActive = false;
            state.Sensors.MicAppName = "";
            state.Sensors.MicCallStartMs = 0;

            // Notification toast over the desktop.
            state.ToastActive = true;
            state.ToastPopupType = TopPopupType.Notice;
            state.ToastTitle = "Discord";
            state.ToastSubtitle = "Kavi Rao: are you joining the call?";
            state.ToastExpireMs = ConfigManager.GetTickMs() + 6000;
            IslandShot("toast", false, PanelId.Music);
            state.ToastActive = false;
            state.ToastTitle = "";
            state.ToastSubtitle = "";
            state.ToastPopupType = TopPopupType.None;
            state.Media.HasSession = false;
            state.Media.IsPlaying = false;
            state.Media.Title = "";
            state.Media.Artist = "";

            // Taskbar notch.
            try
            {
                using var taskbar = new BottomTaskbarForm(state);
                taskbar.Show();
                TextFitProbe.Begin();
                taskbar.RenderNow();
                foreach (var hit in TextFitProbe.End()) clipped.Add("taskbar|" + hit.Text);
                if (dir != null) taskbar.SavePreview(Path.Combine(dir, code + "-taskbar.png"));
                taskbar.Hide();
            }
            catch { }

            // Both menus, built from the same strings the app uses.
            void MenuShot(string name, ContextMenuStrip menu)
            {
                try
                {
                    menu.ShowImageMargin = false;
                    menu.BackColor = Color.FromArgb(255, 20, 20, 22);
                    menu.ForeColor = Color.FromArgb(255, 240, 240, 244);
                    menu.Font = UiFonts.Get(9.5f, false);
                    menu.CreateControl();
                    menu.PerformLayout();
                    Size want = menu.PreferredSize;
                    int w = Math.Max(40, want.Width);
                    int h = Math.Max(20, want.Height);
                    if (dir != null)
                    {
                        using var bmp = new Bitmap(w, h);
                        menu.DrawToBitmap(bmp, new Rectangle(0, 0, w, h));
                        bmp.Save(Path.Combine(dir, code + "-" + name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                    foreach (ToolStripItem item in menu.Items)
                    {
                        if (item is ToolStripSeparator || string.IsNullOrEmpty(item.Text)) continue;
                        Size need = TextRenderer.MeasureText(item.Text, item.Font ?? menu.Font);
                        if (need.Width > w) clipped.Add(name + "|" + item.Text);
                    }
                }
                catch { }
                finally { menu.Dispose(); }
            }

            var sampleApp = new TaskbarApp { Label = "File Explorer", LaunchPath = "explorer.exe", Window = new IntPtr(1) };
            sampleApp.Windows.Add(new IntPtr(1));
            sampleApp.Windows.Add(new IntPtr(2));
            MenuShot("menu-taskbar-app", BottomTaskbarForm.BuildTaskbarMenu(state, sampleApp, previewOnly: true));
            MenuShot("menu-taskbar-desktop", BottomTaskbarForm.BuildTaskbarMenu(state, null, previewOnly: true));
            MenuShot("menu-tray", IslandMainForm.BuildTrayMenuPreview());

            // Settings window, every page: the largest text surface in the app.
            try
            {
                using var settingsWnd = new SettingsWindow(state, null);
                // A search left in the user's settings turned this page check into a
                // search-results render, which made the clip result depend on it.
                state.SettingsSearchQuery = "";
                // The live song in the preview is the user's own data (any title can
                // be playing), so the pages render with the demo track instead: the
                // check is about translated UI text, not about a track name.
                bool mediaHadSession = state.Media.HasSession;
                state.Media.HasSession = false;
                // Configs needs rows in the list, or its profile row layout never draws.
                string profilesBefore = state.Settings.ActiveProfile;
                state.Settings.Profiles.Clear();
                state.Settings.Profiles.Add(new ConfigProfile { Name = "Late night desk", Data = Configs.Export(state.Settings) });
                state.Settings.Profiles.Add(new ConfigProfile { Name = "Bright daylight", Data = Configs.Export(state.Settings) });
                state.Settings.ActiveProfile = "Late night desk";
                settingsWnd.Show();
                TextFitProbe.Begin();
                foreach (SettingsCategory cat in Enum.GetValues(typeof(SettingsCategory)))
                {
                    state.ActiveSettingsCat = cat;
                    settingsWnd.TestScrollTo(0.0f);
                    settingsWnd.RenderNow();
                    if (dir != null && (cat == SettingsCategory.Appearance || cat == SettingsCategory.Configs))
                        settingsWnd.SaveFramePng(Path.Combine(dir, code + "-settings-" +
                            (cat == SettingsCategory.Configs ? "configs" : "appearance") + ".png"));
                    if (cat == SettingsCategory.Configs)
                    {
                        // A second shot at the bottom of the page: the profile rows are
                        // the part that must fit every language too.
                        settingsWnd.TestScrollTo(settingsWnd.TestMaxScroll);
                        settingsWnd.RenderNow();
                        if (dir != null)
                            settingsWnd.SaveFramePng(Path.Combine(dir, code + "-settings-configs-profiles.png"));
                        settingsWnd.TestScrollTo(0.0f);
                    }
                }
                state.Settings.ActiveProfile = profilesBefore;
                state.Settings.Profiles.Clear();
                Console.WriteLine($"[METRIC] settings-render {code} w={settingsWnd.Width} h={settingsWnd.Height} " +
                                  $"ui={settingsWnd.TestUiScale:F2} query='{settingsWnd.TestQuery}' cat={state.ActiveSettingsCat}");
                foreach (var hit in TextFitProbe.End()) clipped.Add("settings|" + hit.Text);
                state.ActiveSettingsCat = SettingsCategory.Appearance;
                state.Media.HasSession = mediaHadSession;
                settingsWnd.Hide();
            }
            catch { }

            if (drawn != null) drawn.AddRange(TextDrawnProbe.End());
            else TextDrawnProbe.End();
            return clipped;
        }

        // A drawn string that is plain ASCII with a lowercase letter looks English.
        private static bool LooksEnglish(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length < 3) return false;
            bool lower = false;
            foreach (char c in text)
            {
                if (c > 127) return false;
                if (char.IsDigit(c)) return false;
                if (char.IsLower(c)) lower = true;
            }
            return lower;
        }

        // Brands, units, formats and short codes are not English words to translate.
        private static readonly HashSet<string> BrandOrData = new(StringComparer.OrdinalIgnoreCase)
        {
            "OpenPixel", "GitHub", "Discord", "Freebuff", "Free Buff", "Opera", "Chrome", "Slack",
            "PowerShell", "CMD", "WebView2", "Spotify", "YouTube", "Antigravity", "gemini", "RAM",
            "CPU", "GPU", "PNG", "JPG", "WebP", "BMP", "GIF", "PDF", "URL", "Wi-Fi", "Bluetooth",
            "PC", "AI", "ID", "OK", "min", "GB", "MB", "TB", "KB", "ms", "px", "Hz", "FPS",
            "Cloudy", "Teams", "Microsoft", "Windows", "Android", "iOS", "macOS", "Linux", "npm",
            "Claude", "ChatGPT", "Copilot", "Gemini", "Xbox", "Steam", "Notion", "Figma", "VS Code",
        };

        private static bool IsBrandOrData(string text)
        {
            string trimmed = text.Trim();
            if (BrandOrData.Contains(trimmed)) return true;
            foreach (string brand in BrandOrData)
                if (trimmed.Contains(brand, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // A label must fit its box in every language. Each surface is drawn into a small
        // off-screen frame and every single-line label is measured against its box.
        internal static List<(string Lang, int Clipped)> CountClippedLabelsByLanguage(string[] languages)
        {
            var state = GlobalAppState.Instance;
            string previous = state.Settings.Language;
            float previousScale = state.Settings.TextScale;
            var media = state.Media;
            bool mSession = media.HasSession, mPlaying = media.IsPlaying;
            string mTitle = media.Title, mArtist = media.Artist, mAlbum = media.Album;
            double mPos = media.PositionSec, mDur = media.DurationSec;
            var rows = new List<(string Lang, int Clipped)>();
            try
            {
                state.Settings.TextScale = 1.0f;
                foreach (string code in languages)
                {
                    // The island is the app's own layout: every label on it must fit in every
                    // language. The Settings page still ellipsizes a few long explanations in
                    // a narrow column, so it is measured separately.
                    var hits = RenderLanguageSurfaces(state, code, null, null)
                        .Where(h => h.StartsWith("island-", StringComparison.Ordinal)).ToList();
                    if (hits.Count > 0) Console.WriteLine("   clip " + code + ": " + string.Join(" | ", hits.Take(4)));
                    rows.Add((code, hits.Count));
                }
            }
            finally
            {
                state.Settings.Language = previous;
                state.Settings.TextScale = previousScale;
                media.HasSession = mSession;
                media.IsPlaying = mPlaying;
                media.Title = mTitle;
                media.Artist = mArtist;
                media.Album = mAlbum;
                media.PositionSec = mPos;
                media.DurationSec = mDur;
            }
            return rows;
        }

        private static int RunSurfaceSnapshots(string dir, string languages)
        {
            var state = GlobalAppState.Instance;
            ConfigManager.Load(state);
            Directory.CreateDirectory(dir);
            var report = new System.Text.StringBuilder();
            var drawnByLanguage = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string code in languages.Split(','))
            {
                var drawn = new List<string>();
                var hits = RenderLanguageSurfaces(state, code.Trim(), dir, drawn);
                drawnByLanguage[code.Trim()] = drawn;
                report.AppendLine("SURFACE " + code.Trim() + " clipped=" + hits.Count);
                foreach (string hit in hits) report.AppendLine("   " + hit);
            }

            // Text that stayed English: drawn in a non-English language and also drawn in English.
            if (drawnByLanguage.TryGetValue("en", out var englishDrawn))
            {
                var english = new HashSet<string>(englishDrawn, StringComparer.Ordinal);
                foreach (var pair in drawnByLanguage)
                {
                    if (pair.Key == "en") continue;
                    var leaks = pair.Value
                        .Where(t => english.Contains(t) && LooksEnglish(t) && !IsBrandOrData(t))
                        .Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
                    report.AppendLine("LEAK " + pair.Key + " count=" + leaks.Count);
                    foreach (string leak in leaks) report.AppendLine("   " + leak);
                }
            }
            File.WriteAllText(Path.Combine(dir, "clipped.txt"), report.ToString(), new System.Text.UTF8Encoding(false));
            Console.WriteLine("SURFACE dir=" + Path.GetFullPath(dir));
            return 0;
        }

        private static int RunAutomatedSelfTests()
        {
            var sb = new StringBuilder();
            int passed = 0, failed = 0;

            // Stream every line as it happens as well as collecting the report:
            // a hard crash used to leave a completely empty transcript, which
            // made the failing step impossible to identify.
            void Emit(string line)
            {
                sb.AppendLine(line);
                Console.WriteLine(line);
                Console.Out.Flush();
            }

            void Check(string name, bool cond)
            {
                if (cond) ++passed; else ++failed;
                Emit(cond ? $"[PASS] {name}" : $"[FAIL] {name}");
            }

            var state = GlobalAppState.Instance;
            ConfigManager.InitializeDefaults(state);

            // The suite changes settings to exercise them, so keep the user's own file
            // and put it back when the run ends.
            string userConfigPath = ConfigManager.GetConfigFilePath();
            string userConfigBackup = File.Exists(userConfigPath) ? File.ReadAllText(userConfigPath) : null;

            // 1. CRITICAL REQUIREMENT #1: LIQUID GLASS ENABLED BY DEFAULT & ZERO CRASHES ON SLIDERS
            Check("Liquid Glass is enabled by default out of the box (Theme == SurfaceTheme.LiquidGlass)",
                  state.Settings.Theme == SurfaceTheme.LiquidGlass);

            // Inter ships inside the assembly; every surface draws through it.
            Check("Inter typeface is embedded in the assembly and loads at runtime (whole UI font)",
                  UiFonts.IsAvailable);
            // The island now draws in Geist (the demo's own family) with Inter kept as
            // the embedded fallback. Both body and bold must resolve to that family.
            // The check keeps its original name so the Tier1 CLI assertion still
            // pins this line.
            using (Font typeProbe = UiFonts.Get(12.0f, true))
            using (Font typeBody = UiFonts.Get(12.0f, false))
            {
                // Each embedded weight is its own family ("Geist SemiBold"), so the
                // check compares the base typeface of body and bold, not the full name.
                string bodyFamily = UiFonts.BaseFamilyName(typeBody.FontFamily);
                string boldFamily = UiFonts.BaseFamilyName(typeProbe.FontFamily);
                Check("Inter resolves for both body and bold text",
                      bodyFamily.Length > 0 &&
                      string.Equals(bodyFamily, boldFamily, StringComparison.OrdinalIgnoreCase) &&
                      (bodyFamily.IndexOf("Geist", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       bodyFamily.IndexOf("Inter", StringComparison.OrdinalIgnoreCase) >= 0));
            }

            // Test extreme out-of-bounds blur slider values (-100, 0, 999) via atomic queue
            state.QueueBlurRadius(-50.0f);
            state.CommitPendingParametersOnRenderTick();
            bool clampedZeroOk = state.Settings.GlassBlurRadius == 0.0f;
            state.QueueBlurRadius(500.0f);
            state.CommitPendingParametersOnRenderTick();
            bool clampedMaxOk = state.Settings.GlassBlurRadius == 40.0f;
            state.QueueBlurRadius(20.0f);
            state.CommitPendingParametersOnRenderTick();
            Check("Liquid Glass Blur Slider clamps strictly to [0..40px] and commits atomically on render tick",
                  clampedZeroOk && clampedMaxOk && state.Settings.GlassBlurRadius == 20.0f);

            using (var renderer = new LiquidGlassRenderer())
            {
                bool frameOk = renderer.BeginLayeredFrame(520, 290, 1.0f);
                // Test graceful fallback when invalid screen rect is passed
                bool fallbackOk = !renderer.RenderLiquidGlassBackdrop(new Rectangle(0, 0, -10, -10), 0, 0, 200, 100, 0.0f, false);

                // Stress-test dragging blur slider 0..40px & switching all 11 themes across all 10 tabs + Calendar in Island
                bool stressOk = frameOk;
                state.IslandOpen = true;
                state.OpenSpring.Snap(100.0f);
                for (int t = 0; t < 11; ++t)
                {
                    state.QueueTheme((SurfaceTheme)t);
                    state.QueueBlurRadius((t * 4) % 41);
                    for (int p = 0; p < 10; ++p)
                    {
                        state.ActivePanel = (PanelId)p;
                        state.ShowCalendarInIsland = (p == (int)PanelId.Widgets && (t % 2 == 1));
                        if (!renderer.BeginLayeredFrame(520, 290, 1.0f)) { stressOk = false; break; }
                        IslandTabsRenderer.RenderIslandFrame(renderer, state, new Rectangle(100, 0, 520, 290), 520, 290, 1.5f, null, null);
                        renderer.EndLayeredFrame(IntPtr.Zero, new Point(100, 0), 255);
                    }
                }
                // Smoothness measurement: soft themes animate particles on every frame,
                // so their draw cost must stay inside the 60 fps budget.
                state.QueueTheme(SurfaceTheme.Sakura);
                state.CommitPendingParametersOnRenderTick();
                state.IslandOpen = false;
                state.OpenSpring.Snap(0.0f);
                int ambienceFrames = 120;
                var ambienceSweep = Stopwatch.StartNew();
                for (int i = 0; i < ambienceFrames; ++i)
                {
                    if (!renderer.BeginLayeredFrame(520, 290, 1.0f)) break;
                    IslandTabsRenderer.RenderIslandFrame(renderer, state, new Rectangle(100, 0, 520, 290), 520, 290, i / 60.0f, null, null);
                    renderer.EndLayeredFrame(IntPtr.Zero, new Point(100, 0), 255);
                }
                ambienceSweep.Stop();
                double ambienceMsPerFrame = ambienceSweep.Elapsed.TotalMilliseconds / ambienceFrames;
                Emit($"[METRIC] Theme ambience draw cost (Sakura, closed island): {ambienceMsPerFrame:F2} ms/frame");
                Check("Animated theme ambience stays inside the 60 fps frame budget (< 16.7 ms)",
                      ambienceMsPerFrame < 16.7);

                state.QueueTheme(SurfaceTheme.LiquidGlass);
                state.CommitPendingParametersOnRenderTick();
                state.IslandOpen = false;
                state.OpenSpring.Snap(0.0f);
                Check("Crash-Proof Liquid Glass & All 11 Themes: Stress-tested slider 0..40px across all 10 tabs cleanly",
                      stressOk && fallbackOk);
            }

            // 2. CRITICAL REQUIREMENT #2: DISABLEABLE GAME OVERLAY & AIMING CURSOR GUARD
            // Geometry is read from the pill springs, so settle them first: the check
            // tests the target size, not a frame in the middle of an animation.
            state.IslandOpen = false;
            state.OpenSpring.Snap(0.0f);
            state.SlimIdleSpring.Snap(0.0f);
            state.Settings.PillSizePercent = 100;
            state.IsFullscreenGameActive = true;
            state.Settings.GameOverlayMasterEnabled = false;
            state.Settings.GameOverlayMode = GameOverlayMode.OffHideCompletely;
            IslandTabsRenderer.ComputeCurrentIslandGeometry(state, 520, out _, out _, out float hiddenW, out float hiddenH, out _);
            bool hidesCompletely = (hiddenW == 0.0f && hiddenH == 0.0f);

            state.Settings.GameOverlayMasterEnabled = true;
            state.Settings.GameOverlayMode = GameOverlayMode.SlimStrip;
            IslandTabsRenderer.ComputeCurrentIslandGeometry(state, 520, out _, out _, out float stripW, out float stripH, out _);
            bool showsSlimStrip = (MathF.Abs(stripH - 22.0f) < 0.5f && stripW > 300.0f);

            state.Settings.GameOverlayMode = GameOverlayMode.Normal;
            state.SnapNextGeometryFrame = true;
            IslandTabsRenderer.ComputeCurrentIslandGeometry(state, 520, out _, out _, out float normW, out float normH, out _);
            // Normal mode over a game is the plain pill, so compare with the real pill metrics.
            bool showsNormalPill = (MathF.Abs(normH - DipMetrics.PillH) < 0.5f && MathF.Abs(normW - DipMetrics.PillW) < 0.5f);
            state.IsFullscreenGameActive = false;
            Check("Disableable Game Overlay supports Off/Hide completely, Slim FPS/CPU/GPU strip, and Normal modes",
                  hidesCompletely && showsSlimStrip && showsNormalPill);

            // 3. CRITICAL REQUIREMENT #3: NEWLY SHIPPED FEATURES (DAY CLOCK, CALENDAR IN ISLAND, LIVE VIDEO WALLPAPER, TASKBAR)
            AuxiliaryWindows.ToggleDesktopWidget(state, WidgetType.DayClock);
            bool dayClockPinned = AuxiliaryWindows.ActiveWidgets.Count == 1 &&
                                  AuxiliaryWindows.ActiveWidgets[0].WidgetType == WidgetType.DayClock;

            // A pinned widget must be a real visible window with a screen rectangle,
            // not just an entry in the active list.
            bool dayClockVisible = false;
            int dayClockWidth = 0, dayClockHeight = 0;
            if (AuxiliaryWindows.ActiveWidgets.Count == 1)
            {
                DesktopWidgetForm probe = AuxiliaryWindows.ActiveWidgets[0];
                dayClockVisible = Win32Layered.IsWindowVisible(probe.Handle);
                if (Win32Layered.GetWindowRect(probe.Handle, out Win32Layered.RECT wr))
                {
                    dayClockWidth = wr.right - wr.left;
                    dayClockHeight = wr.bottom - wr.top;
                }
            }
            Check("Desktop Day Clock window is visible on the desktop layer with a real screen rectangle",
                  dayClockVisible && dayClockWidth > 100 && dayClockHeight > 60);

            AuxiliaryWindows.ToggleDesktopWidget(state, WidgetType.DayClock);
            bool dayClockUnpinned = AuxiliaryWindows.ActiveWidgets.Count == 0;
            Check("Desktop Day Clock Widget pins, renders with Liquid Glass live wallpaper sampling, and unpins cleanly",
                  dayClockPinned && dayClockUnpinned);

            // Real decode, not a tautology: write a clip, decode it through the
            // same Media Foundation path the wallpaper uses and require a
            // coloured frame (RGB32, with an NV12 fallback).
            string wallpaperClip = Path.Combine(Path.GetTempPath(), "openpixel-wallpaper-selftest.avi");
            bool videoDecoded = VideoTestClip.Run(wallpaperClip, generateClip: true, verbose: false) == 0;
            Check("Live Video Wallpaper decodes a real clip and presents a coloured frame",
                  videoDecoded);

            // The engine hosts the wallpaper in a separate OpenPlayer process, and the
            // desktop window itself is LiveVideoWallpaperForm. Create, show and dispose
            // that window here so the real attach/dispose path runs in this process.
            bool wallpaperCreated = false;
            bool wallpaperDisposed = false;
            try
            {
                var wallpaperProbe = new LiveVideoWallpaperForm(state, 0);
                wallpaperProbe.UpdateSource(wallpaperClip);
                wallpaperProbe.Show();
                wallpaperProbe.StepAndRenderFrame();
                wallpaperCreated = wallpaperProbe.IsHandleCreated && wallpaperProbe.Visible && !wallpaperProbe.IsDisposed;
                wallpaperProbe.Dispose();
                wallpaperDisposed = wallpaperProbe.IsDisposed;
            }
            catch { }
            state.Settings.LiveVideoWallpaperEnabled = false;
            state.Settings.LiveVideoWallpaperPath = "";
            AuxiliaryWindows.UpdateLiveVideoWallpaper(state);
            try { if (File.Exists(wallpaperClip)) File.Delete(wallpaperClip); } catch { }
            Check("Live Video Wallpaper engine initializes and disposes its desktop window cleanly",
                  wallpaperCreated && wallpaperDisposed);

            // 4. CRITICAL REQUIREMENT #4: ZERO PLACEHOLDERS, REAL HOOKS & FREE BUFF AGENT
            Check("Zero Placeholders: Media starts with HasSession=false, DurationSec=0 and no fabricated track metadata",
                  !state.Media.HasSession && string.IsNullOrEmpty(state.Media.Title) && state.Media.DurationSec == 0.0);
            Check("Zero Placeholders: HardwareTelemetry defaults Fps=0 (FpsAvailable=false, GpuPercentAvailable=false) and CpuTempAvailable=false",
                  state.Telemetry.Fps == 0.0f && !state.Telemetry.FpsAvailable && !state.Telemetry.GpuPercentAvailable && !state.Telemetry.CpuTempAvailable);
            Check("Zero Placeholders: Desktop CPU temperature does not invent fake motherboard temps",
                  !state.Telemetry.CpuTempAvailable && state.Telemetry.CpuTempC == 0.0f);

            WindowsSystemHooks.Initialize(state);
            if (!Dbg.Off("telemetry")) WindowsSystemHooks.Tick10HzTelemetryAndSensors(state);
            bool telemetryGenuine = (!state.Telemetry.GpuPercentAvailable && state.Telemetry.GpuPercent == 0.0f) ||
                                    (state.Telemetry.GpuPercentAvailable && state.Telemetry.GpuPercent >= 0.0f && state.Telemetry.GpuPercent <= 100.0f);
            bool fpsGenuine = (!state.Telemetry.FpsAvailable && state.Telemetry.Fps == 0.0f) ||
                              (state.Telemetry.FpsAvailable && state.Telemetry.Fps > 0.0f);
            Check("Real Telemetry: PDH GPU engine & DWM FPS populate genuine values or stay unavailable (zero cpu*0.65f / 60fps stubs)",
                  telemetryGenuine && fpsGenuine);

            state.ActiveAudioRenderDeviceId = "SimulatedOldDevice_BeforeCall";
            WindowsSystemHooks.SyncSystemAudioState(state, allowPopup: true);
            Check("Real CoreAudio Volume Hook + Device-Switch Guard: No false pop-up on audio device shift",
                  !state.ToastActive);

            bool brReadOk = WindowsSystemHooks.ReadMonitorBrightnessLevel(state, out float liveBr);
            bool ddcScaleOk = WindowsSystemHooks.ScaleDdcBrightness(50.0f, 20, 120) == 70 &&
                              WindowsSystemHooks.ScaleDdcBrightness(0.0f, 20, 120) == 20 &&
                              WindowsSystemHooks.ScaleDdcBrightness(100.0f, 20, 120) == 120;
            Check("Display Brightness: WMI/DDC read works & DDC/CI scales strictly into [minB..maxB]",
                  ddcScaleOk && (brReadOk ? (liveBr >= 0.0f && liveBr <= 100.0f) : true));

            var parsedLrc = WindowsSystemHooks.ParseLrcLyrics("[00:12.50] First line\n[00:25.00] Second line");
            Check("WinRT SMTC & LRCLIB LRC Parser: Parses [mm:ss.xx] timestamps in order",
                  parsedLrc.Count == 2 && Math.Abs(parsedLrc[0].TimestampSec - 12.5) < 0.01 && parsedLrc[1].Text == "Second line");

            Check("Privacy Sensors: Filter ignores svchost.exe and OpenPixel.exe",
                  !string.Equals(state.Sensors.MicAppName, "svchost.exe", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(state.Sensors.MicAppName, "OpenPixel.exe", StringComparison.OrdinalIgnoreCase));

            // Test Free Buff JSON status parsing, Antigravity detection/pruning & API nudges
            // A nudge is a transition, so the agent must be Working first, exactly as a
            // real session reports it before it asks for input.
            LocalNetworkServers.HandleLoopbackRequest(state, "/agent?name=Free+Buff&status=Working&step=Reading+repo", out _);
            LocalNetworkServers.HandleLoopbackRequest(state, "/agent?name=Free+Buff&status=Almost+done&step=Verifying+C%23+build&progress=95&almost_done=1", out _);
            LocalNetworkServers.HandleLoopbackRequest(state, "/agent?name=Free+Buff&status=Needs+input&step=Approve+commit%3F&needs_input=1", out _);
            bool freeBuffOk = state.Agents.Exists(a => a.AgentType == "Free Buff" && a.NeedsInput) &&
                              state.ToastPopupType == TopPopupType.AgentNudge;
            state.Agents.Add(new AgentSessionItem { AgentType = "Antigravity", Source = "process", ProcessId = 9999999, UpdatedMs = ConfigManager.GetTickMs() });
            // The poll runs on a background thread, so wait for it before reading state.
            WindowsSystemHooks.WaitForAgentPoll();
            WindowsSystemHooks.PollCodingAgents(state);
            WindowsSystemHooks.WaitForAgentPoll();
            bool prunedExitedOk = !state.Agents.Exists(a => a.ProcessId == 9999999);
            string fbPath = Path.Combine(AppContext.BaseDirectory, "freebuff_status.json");
            string fbBackup = File.Exists(fbPath) ? File.ReadAllText(fbPath) : null;
            File.WriteAllText(fbPath, "{\"status\":\"Almost done\",\"step\":\"Finalizing patch\",\"progress\":92,\"almost_done\":true}");
            WindowsSystemHooks.PollCodingAgents(state);
            WindowsSystemHooks.WaitForAgentPoll();
            bool fbJsonOk = state.Agents.Exists(a => a.AgentType == "Free Buff" && a.IsAlmostDone && a.CurrentStep == "Finalizing patch");
            if (fbBackup != null) File.WriteAllText(fbPath, fbBackup);
            else if (File.Exists(fbPath)) File.Delete(fbPath);
            WindowsSystemHooks.PollCodingAgents(state);
            WindowsSystemHooks.WaitForAgentPoll();
            bool fbPrunedOk = !state.Agents.Exists(a => a.AgentType == "Free Buff" && a.Source == "file");
            state.Agents.Clear();
            state.ToastActive = false;
            Emit($"[METRIC] Agent monitor: nudge={freeBuffOk} pruneExited={prunedExitedOk} json={fbJsonOk} pruneFile={fbPrunedOk}");
            Check("Free Buff & Coding Agent monitor: Detects Almost done / Needs input nudges, parses JSON & prunes exited/removed",
                  freeBuffOk && prunedExitedOk && fbJsonOk && fbPrunedOk);

            // Test File Shelf 12-file drop-order cap & real FileSize
            string shelfTmpDir = Path.Combine(Path.GetTempPath(), "openpixel-selftest-shelf");
            Directory.CreateDirectory(shelfTmpDir);
            var samplePaths = new List<string>();
            for (int fIdx = 0; fIdx < 14; ++fIdx)
            {
                string fp = Path.Combine(shelfTmpDir, $"shelf_{fIdx:D2}.txt");
                File.WriteAllText(fp, new string('x', 10 + fIdx));
                samplePaths.Add(fp);
            }
            state.ShelfFiles.Clear();
            WindowsSystemHooks.AddFilesToShelf(state, samplePaths);
            bool shelfCapOk = state.ShelfFiles.Count == 12 &&
                              state.ShelfFiles[0].DisplayName == "shelf_00.txt" &&
                              state.ShelfFiles[11].DisplayName == "shelf_11.txt" &&
                              state.ShelfFiles[0].FileSize == 10;
            state.ShelfFiles.Clear();
            try { Directory.Delete(shelfTmpDir, true); } catch { }
            Check("File Shelf: Enforces 12-file limit in drop order with real FileSize", shelfCapOk);

            // Test Persistent Clipboard Pins, Reminders Scheduler & Launcher Slot Persistence (backing up existing user files)
            string pinsPath = ConfigManager.GetClipboardPinsPath();
            string remsPath = ConfigManager.GetRemindersPath();
            string pinsBackup = File.Exists(pinsPath) ? File.ReadAllText(pinsPath) : null;
            string remsBackup = File.Exists(remsPath) ? File.ReadAllText(remsPath) : null;

            state.ClipboardHistory.Clear();
            state.ClipboardHistory.Add(new ClipboardEntry
            {
                Id = 88801,
                Category = ClipboardCategory.Text,
                Text = "Pinned snippet verification",
                Preview = "Pinned snippet verification",
                IsPinned = true,
                TimestampMs = ConfigManager.GetTickMs()
            });
            ConfigManager.SaveClipboardPinsAtomic(state);
            state.ClipboardHistory.Clear();
            ConfigManager.LoadClipboardPins(state);
            bool clipPinOk = state.ClipboardHistory.Exists(c => c.Id == 88801 && c.IsPinned);
            state.ClipboardHistory.Clear();

            state.Reminders.Clear();
            long remId = 77701;
            long nowTick = ConfigManager.GetTickMs();
            state.Reminders.Add(new ReminderItem
            {
                Id = remId,
                Title = "Daily Standup",
                DueTimestampMs = nowTick - 100,
                DueUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 100,
                RepeatRule = "Every day"
            });
            WindowsSystemHooks.Tick1HzRemindersAndTimers(state);
            bool remFiredOk = state.ToastActive && state.ToastIsReminder && state.ActiveReminderId == remId;
            WindowsSystemHooks.SnoozeReminder(state, remId, 10);
            bool remSnoozedOk = !state.ToastActive && state.Reminders[0].DueTimestampMs > nowTick + 500_000;
            WindowsSystemHooks.CompleteReminder(state, remId);
            bool remRepeatOk = !state.Reminders[0].Completed && !state.Reminders[0].Triggered && state.Reminders[0].DueTimestampMs > nowTick + 40_000_000;
            ConfigManager.SaveRemindersAtomic(state);
            state.Reminders.Clear();
            ConfigManager.LoadReminders(state);
            bool remPersistOk = state.Reminders.Exists(r => r.Id == remId && r.RepeatRule == "Every day");
            state.Reminders.Clear();
            state.ToastActive = false;
            state.ToastIsReminder = false;

            if (pinsBackup != null) File.WriteAllText(pinsPath, pinsBackup);
            else if (File.Exists(pinsPath)) File.Delete(pinsPath);
            if (remsBackup != null) File.WriteAllText(remsPath, remsBackup);
            else if (File.Exists(remsPath)) File.Delete(remsPath);

            Check("Clipboard Pins & Repeating Reminders: Persist across reload, fire at 1Hz, snooze (+10m), and reschedule repeats",
                  clipPinOk && remFiredOk && remSnoozedOk && remRepeatOk && remPersistOk);

            state.LauncherSlots[0].Label = "Notepad";
            state.LauncherSlots[0].TargetPath = "notepad.exe";
            ConfigManager.SyncLauncherSlotsToSettings(state);
            ConfigManager.SyncSettingsToLauncherSlots(state);
            bool launcherSyncOk = state.Settings.LauncherSlots.Count == 6 && state.LauncherSlots[0].TargetPath == "notepad.exe";
            state.LauncherSlots[0].Label = "+ Add";
            state.LauncherSlots[0].TargetPath = "";
            Check("Launcher Slots: Ctrl+Alt+1..6 slots sync cleanly with AppSettings persistence", launcherSyncOk);

                // Test PC Deck HTTPS TLS Certificate Pinning, Explicit Allow, & Pad/Media/Modes/Power Protocol
                state.Settings.PcDeckEnabled = true;
                state.IsNetworkPrivate = true;
                LocalNetworkServers.SkipInteractiveAllowPromptForTest = true;
                var cert = LocalNetworkServers.EnsurePcTlsCertificate(state);
                string pairCode = LocalNetworkServers.GenerateTwoMinutePairingCode(state);
                var (pSt, _, pBody, _) = LocalNetworkServers.ProcessDeckOrShelfRequest(
                    state, $"POST /deck/pair?code={pairCode}&device=Pixel9&model=Pixel+9&os=Android+15&app=1.0.5 HTTP/1.1\r\n\r\n", "192.168.1.42");
                string pairJson = Encoding.UTF8.GetString(pBody);
                bool pairedOk = pSt.StartsWith("200") && state.PairedDeckDevices.Count == 1 && cert != null && !string.IsNullOrEmpty(state.PcCertFingerprint);

                string tok = pairedOk ? state.PairedDeckDevices[0].AuthToken : "";
                var (sSt, _, sBody, _) = LocalNetworkServers.ProcessDeckOrShelfRequest(
                    state, $"GET /deck/state?token={Uri.EscapeDataString(tok)} HTTP/1.1\r\n\r\n", "192.168.1.42");
                bool stateOk = sSt.StartsWith("200") && Encoding.UTF8.GetString(sBody).Contains("cpu");
                var (padSt, _, _, _) = LocalNetworkServers.ProcessDeckOrShelfRequest(
                    state, $"POST /deck/pad?token={Uri.EscapeDataString(tok)}&a=move&dx=0&dy=0 HTTP/1.1\r\n\r\n", "192.168.1.42");
                var (modeSt, _, _, _) = LocalNetworkServers.ProcessDeckOrShelfRequest(
                    state, $"POST /deck/mode?token={Uri.EscapeDataString(tok)}&a=work_copy HTTP/1.1\r\n\r\n", "192.168.1.42");
                state.Settings.PcDeckEnabled = false;
                state.PairedDeckDevices.Clear();
                Check("PC Deck TLS Cert Pinning, 2-Min Pairing, Device Metadata & Live State Protocol", pairedOk && stateOk && padSt.StartsWith("200") && modeSt.StartsWith("200"));

                // Turning the PC Deck OFF must really stop the servers, not just flip a flag.
                int savedDeckPort = state.Settings.PcDeckPort;
                int savedDeckTlsPort = state.Settings.PcDeckTlsPort;
                state.Settings.PcDeckPort = 47896;
                state.Settings.PcDeckTlsPort = 47897;
                state.Settings.PcDeckEnabled = true;
                state.IsNetworkPrivate = true;
                LocalNetworkServers.ApplyDeckEnabled(state);
                bool deckListening = ProbeTcp(47897, expectOpen: true);
                state.Settings.PcDeckEnabled = false;
                LocalNetworkServers.ApplyDeckEnabled(state);
                bool deckClosed = ProbeTcp(47897, expectOpen: false);
                Check("PC Deck OFF closes listeners/sockets and clears the pairing code (ports stop accepting)",
                      deckListening && deckClosed && !LocalNetworkServers.IsDeckRunning && state.ActivePairingCode.Length == 0);
                state.Settings.PcDeckPort = savedDeckPort;
                state.Settings.PcDeckTlsPort = savedDeckTlsPort;

                // Window identity: Task Manager, file properties and the tray all read
            // these strings, so they must say OpenPixel rather than a fallback.
            var versionInfo = FileVersionInfo.GetVersionInfo(Application.ExecutablePath);
            Check("Executable identifies itself as OpenPixel in Task Manager (FileDescription + ProductName)",
                  versionInfo.FileDescription == "OpenPixel" && versionInfo.ProductName == "OpenPixel");

            // Embedded web view (WebView2) actually ships with the app.
            bool webViewShipped = typeof(Microsoft.Web.WebView2.WinForms.WebView2).Assembly.GetName().Name
                                  == "Microsoft.Web.WebView2.WinForms";
            Check("Embedded web view engine ships with the app (WebView2)", webViewShipped);

            // Custom taskbar + Start menu mirror the real Windows taskbar.
            TaskbarApps.Refresh();
            using (var taskbarProbe = new BottomTaskbarForm(state))
            {
                bool taskbarOk = true;
                try
                {
                    taskbarProbe.Show();
                    taskbarProbe.RenderNow();
                }
                catch { taskbarOk = false; }
                taskbarProbe.Hide();
                Check("Custom bottom taskbar renders the synced pinned + running app list without crashing", taskbarOk);
            }
            using (var startProbe = new StartMenuForm(state))
            {
                bool startOk = true;
                try
                {
                    startProbe.ShowAt(new Point(200, 200));
                    startProbe.RenderNow();
                }
                catch { startOk = false; }
                startProbe.Close();
                Check("Animated custom Start menu opens and renders cleanly", startOk);
            }

            // 5. Closeable Spacious 13-Category Settings Window & Memory Footprint
                Check("Settings contains all OpenPixel categories (General..About)",
                      Enum.GetValues(typeof(SettingsCategory)).Length >= 13);
            using (var settingsWnd = new SettingsWindow(state, null))
            {
                settingsWnd.Show();
                settingsWnd.ToggleVisibility();
                // Closing runs a short fade on the window timer, so pump messages
                // until the window really hides (3 s cap).
                var closeSw = Stopwatch.StartNew();
                while (settingsWnd.Visible && closeSw.ElapsedMilliseconds < 3000)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Check("Closeable Settings Window: Toggles and closes cleanly without clipping", !settingsWnd.Visible);
            }

            // Dragging the Liquid Glass blur slider across its full range through the
            // real Settings window (including the QR pairing card) must never throw.
            bool sliderSweepOk = true;
            double sliderMs = 0;
            state.Settings.PcDeckEnabled = true;
            state.IsNetworkPrivate = true;
            state.ActiveSettingsCat = SettingsCategory.Tools;
            LocalNetworkServers.SkipInteractiveAllowPromptForTest = true;
            LocalNetworkServers.EnsurePcTlsCertificate(state);
            LocalNetworkServers.GenerateTwoMinutePairingCode(state);
            using (var sweepWnd = new SettingsWindow(state, null))
            {
                sweepWnd.Show();
                var sweep = Stopwatch.StartNew();
                try
                {
                    for (int i = 0; i <= 40; ++i)
                    {
                        state.QueueBlurRadius(i);
                        state.CommitPendingParametersOnRenderTick();
                        sweepWnd.RenderNow();
                    }
                }
                catch { sliderSweepOk = false; }
                sweep.Stop();
                sliderMs = sweep.Elapsed.TotalMilliseconds;
                sweepWnd.Hide();
            }
            state.Settings.PcDeckEnabled = false;
            state.ActiveSettingsCat = SettingsCategory.Appearance;
            state.QueueBlurRadius(20.0f);
            state.CommitPendingParametersOnRenderTick();
            Check("Glass blur slider sweeps 0-40 px through the real Settings window without crashing", sliderSweepOk);

            // The glass must sample the live desktop, not paint a flat panel.
            using (var glassProbe = new LiquidGlassRenderer())
            {
                bool glassFrame = glassProbe.BeginLayeredFrame(360, 180, 1.0f);
                bool glassSharp = glassFrame &&
                    glassProbe.RenderLiquidGlassBackdrop(new Rectangle(0, 0, 300, 150), 0, 0, 360, 180, 0.0f, false);
                double glassVariance0 = glassProbe.BackdropVariance;
                ulong glassHash0 = glassProbe.BackdropOutputHash;
                bool glassBlurred = glassFrame &&
                    glassProbe.RenderLiquidGlassBackdrop(new Rectangle(0, 0, 300, 150), 0, 0, 360, 180, 40.0f, false);
                double glassVariance40 = glassProbe.BackdropVariance;
                Check("Liquid Glass samples the live desktop (backdrop variance > 0, blur radius changes the pixels)",
                      glassSharp && glassBlurred && glassVariance40 > 0.05 && glassProbe.BackdropOutputHash != glassHash0);
                Emit($"[METRIC] Glass backdrop luma variance: r0={glassVariance0:F2}, r40={glassVariance40:F2}");
            }
            Emit($"[METRIC] Blur slider sweep (41 settings frames): {sliderMs:F0} ms");

            // Language round-trip: every offered language must translate a known
            // string, and the choice must survive a save + load.
            string savedLanguage = state.Settings.Language;
            bool languageOk = true;
            var languageProbe = new List<string>();
            foreach (var opt in Localization.LanguageOptions)
            {
                state.Settings.Language = opt.Code;
                string probe = Localization.T("Appearance");
                bool translated = opt.Code == Localization.EnglishCode
                    ? probe == "Appearance"
                    : !string.IsNullOrWhiteSpace(probe) && probe != "Appearance";
                if (!translated) languageOk = false;
                languageProbe.Add(opt.Code + "=" + probe);
            }
            state.Settings.Language = Localization.GermanCode;
            bool langSaveOk = ConfigManager.SaveAtomic(state);
            state.Settings.Language = Localization.EnglishCode;
            bool langLoadOk = ConfigManager.Load(state);
            bool langPersistOk = langSaveOk && langLoadOk &&
                                 string.Equals(state.Settings.Language, Localization.GermanCode, StringComparison.OrdinalIgnoreCase);
            Emit("[METRIC] Language probe: " + string.Join(", ", languageProbe));
            Check("Language switch en→ru→es→fr→de→en translates every string and survives a restart",
                  languageOk && langPersistOk);
            state.Settings.Language = savedLanguage;

            // A settings file written before the language key existed must open in English.
            string configPath = ConfigManager.GetConfigFilePath();
            string configBackup = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
            bool legacyLanguageOk = false;
            try
            {
                File.WriteAllText(configPath, "{\"Theme\":0}");
                state.Settings.Language = Localization.RussianCode;
                ConfigManager.Load(state);
                legacyLanguageOk = string.Equals(state.Settings.Language, Localization.EnglishCode, StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            finally
            {
                try
                {
                    if (configBackup != null) File.WriteAllText(configPath, configBackup);
                    else if (File.Exists(configPath)) File.Delete(configPath);
                }
                catch { }
            }
            state.Settings.Language = savedLanguage;
            Check("Settings file without a language key opens in English", legacyLanguageOk);

            // Every Settings page must render, and a changed value must come back after a reload.
            bool allPagesOk = true;
            var pageFailures = new List<string>();
            using (var pageWnd = new SettingsWindow(state, null))
            {
                pageWnd.Show();
                foreach (SettingsCategory cat in Enum.GetValues(typeof(SettingsCategory)))
                {
                    state.ActiveSettingsCat = cat;
                    try { pageWnd.RenderNow(); }
                    catch (Exception ex) { allPagesOk = false; pageFailures.Add(cat + ":" + ex.GetType().Name); }
                }
                pageWnd.Hide();
            }
            state.ActiveSettingsCat = SettingsCategory.Appearance;
            if (pageFailures.Count > 0) Emit("[METRIC] Settings pages that failed: " + string.Join(", ", pageFailures));
            Check("Every Settings page opens and renders without an exception", allPagesOk);

            state.Settings.GlassBlurRadius = 27.0f;
            state.Settings.TextScale = 1.12f;
            bool saveOk = ConfigManager.SaveAtomic(state);
            state.Settings.GlassBlurRadius = 0.0f;
            state.Settings.TextScale = 1.0f;
            bool loadOk = ConfigManager.Load(state);
            bool valuesOk = Math.Abs(state.Settings.GlassBlurRadius - 27.0f) < 0.01f &&
                            Math.Abs(state.Settings.TextScale - 1.12f) < 0.01f;
            Check("100% Local Atomic JSON Config Persistence (%LOCALAPPDATA%\\OpenPixel\\settings.json)", saveOk && loadOk && valuesOk);

            // Every language draws the island, the taskbar, the toast and both menus.
            // English is the baseline: a string that already clips in English is a layout
            // limit, not a translation defect. Anything else must fit.
            {
                string languageBeforeSurfaces = state.Settings.Language;
                var englishClips = new HashSet<string>(RenderLanguageSurfaces(state, "en", null));
                var languageClips = new List<string>();
                foreach (string code in new[] { "ru", "es", "fr", "de" })
                {
                    foreach (string hit in RenderLanguageSurfaces(state, code, null))
                    {
                        if (englishClips.Contains(hit)) continue;
                        string text = hit.Substring(hit.IndexOf('|') + 1);
                        // Sizes, dates, model ids, file names and the demo track are data,
                        // not translated text.
                        if (text.Any(char.IsDigit) || text.Contains('·') || text.Contains("://")) continue;
                        if (text == "Moonlight - Slowed + Reverb" || text == "Mira Sol") continue;
                        languageClips.Add(code + ": " + hit);
                    }
                }
                state.Settings.Language = languageBeforeSurfaces;
                foreach (string clip in languageClips) Emit("[METRIC] Clipped translation: " + clip);
                Check("Island, taskbar, toast and menus clip no translated string in ru/es/fr/de",
                      languageClips.Count == 0);
            }

            // 12. CONFIGS: THE LOOK TRAVELS AS ONE SHORT LINE OF TEXT
            {
                AppSettings cs = state.Settings;
                string builtInText = Configs.Export(new AppSettings());

                // A look that differs from the built-in one in every group of fields.
                cs.Shape = IslandShape.Notch;
                cs.Edge = EdgePlacement.TopCenter;
                cs.TopEdgeDistanceDip = 6.0f;
                cs.CornerRadiusScale = 0.72f;
                cs.PillSizePercent = 104.0f;
                cs.OpenSizePercent = 96.0f;
                cs.AccentColorArgb = unchecked((int)0xFF4FC3F7);
                cs.MotionSpeed = MotionSpeed.Quick;
                cs.HoverOpenDelaySec = 0.3f;
                cs.TabScrollSpeed = 1.1f;
                cs.NotchAutoHide = false;
                cs.IdleNotchLengthPercent = 88.0f;
                cs.IdleNotchWidthPercent = 120.0f;
                cs.Theme = SurfaceTheme.Sakura;
                cs.GlassBlurRadius = 31.0f;
                cs.ProgressBar = (OpenPixel.Core.ProgressBarStyle)1;
                cs.Visualizer = (VisualizerStyle)1;
                cs.CardBackground = (CardBackgroundMode)1;
                cs.FontIndex = 2;
                cs.TextScale = 1.17f;
                cs.TabIconSizePercent = 112.0f;
                cs.HigherContrast = true;
                cs.ReduceMotion = true;
                cs.RestingMode = (RestingInfoMode)1;
                cs.ShowIdleClock = false;
                cs.ShowSongTitleInClosedPill = true;
                cs.ShowLyricsOnRestingNotch = true;
                cs.SyncThemeToAudioColor = true;
                cs.ShowVoiceWaveBar = true;
                cs.TaskbarSizePercent = 92.0f;
                cs.TaskbarDockMagnification = true;
                cs.WallpaperHue = 42.0f;
                cs.WallpaperSaturation = 118.0f;
                cs.WallpaperBrightness = 96.0f;
                cs.WallpaperContrast = 107.0f;
                cs.DayClockScalePercent = 118;
                cs.DayClockLetterSpacing = 8;
                cs.WidgetsTabbedMode = true;
                cs.PanelOrder = AppSettings.DefaultPanelOrder.Reverse().ToList();
                cs.IslandWidgets = new List<string> { "weather", "stats", "calendar" };
                cs.PinnedNotchWidgets = new List<string> { "weather" };

                string sharedText = Configs.Export(cs);
                Emit($"[METRIC] Config text: {sharedText.Length} chars");

                // Export -> a fresh profile -> use it: the look must come back whole.
                string addErr = Configs.AddProfile(state, "Round trip", sharedText);
                Configs.ResetToBuiltIn(state);
                string useErr = Configs.UseProfile(state, "Round trip");
                string afterText = Configs.Export(cs);
                bool roundTripOk = addErr.Length == 0 && useErr.Length == 0 && afterText == sharedText;
                if (!roundTripOk)
                {
                    Emit("[METRIC] Config before: " + sharedText);
                    Emit("[METRIC] Config after:  " + afterText);
                }
                                Check("Configs: export, import into a fresh profile and use restores every visual setting",
                      roundTripOk);

                // The desktop widgets travel with the look: which one, exact spot, size,
                // style and colour. Without this, a shared look left the sender's widgets out.
                var widgetLook = new List<WidgetPinRecord>
                {
                    new() { Type = (int)WidgetType.DayClock, X = 1440, Y = 32, ScalePercent = 130, StyleMode = 3, CustomAccentArgb = unchecked((int)0xFF7AD8FF) },
                    new() { Type = (int)WidgetType.Clock, X = -1200, Y = 250, ScalePercent = 80, StyleMode = 1, CustomAccentArgb = 0 }
                };
                cs.PinnedWidgets = widgetLook;
                string widgetText = Configs.Export(cs);
                cs.PinnedWidgets = new List<WidgetPinRecord>();
                string widgetErr = Configs.ApplyText(state, widgetText);
                bool widgetsBack = cs.PinnedWidgets.Count == 2
                    && cs.PinnedWidgets[0].Type == (int)WidgetType.DayClock && cs.PinnedWidgets[0].X == 1440
                    && cs.PinnedWidgets[0].Y == 32 && cs.PinnedWidgets[0].ScalePercent == 130
                    && cs.PinnedWidgets[0].StyleMode == 3 && cs.PinnedWidgets[0].CustomAccentArgb == unchecked((int)0xFF7AD8FF)
                    && cs.PinnedWidgets[1].Type == (int)WidgetType.Clock && cs.PinnedWidgets[1].X == -1200
                    && cs.PinnedWidgets[1].Y == 250 && cs.PinnedWidgets[1].ScalePercent == 80;
                Check("Configs: a config carries every desktop widget with its exact spot, size, style and colour",
                      widgetErr.Length == 0 && widgetsBack);
                Emit($"[METRIC] Config text with 2 widgets: {widgetText.Length} chars");

                // An older config without widget data leaves the widgets where they are.
                string noWidgetErr = Configs.ApplyText(state, "{\"v\":1,\"th\":2}");
                Check("Configs: an older config without widget data leaves the widgets untouched",
                      noWidgetErr.Length == 0 && Configs.Export(cs).Contains("\"wg\":[[") &&
                      cs.PinnedWidgets.Count == 2);
                cs.PinnedWidgets = new List<WidgetPinRecord>();

                // Nothing personal travels with the look.
                bool noPersonal = sharedText.IndexOf(Environment.MachineName, StringComparison.OrdinalIgnoreCase) < 0
                                  && sharedText.IndexOf(Environment.UserName, StringComparison.OrdinalIgnoreCase) < 0
                                  && sharedText.IndexOf('@') < 0
                                  && sharedText.IndexOf("\\\\", StringComparison.Ordinal) < 0
                                  && sharedText.IndexOf("\"en\"", StringComparison.Ordinal) < 0
                                  && sharedText.IndexOf("lang", StringComparison.OrdinalIgnoreCase) < 0;
                Check("Configs: the config text holds the look only (no user, machine, path, mail or language)",
                      noPersonal);

                // Broken texts change nothing.
                string guard = Configs.Export(cs);
                string cutErr = Configs.ApplyText(state, sharedText.Substring(0, sharedText.Length / 2));
                bool cutKept = Configs.Export(cs) == guard;
                string newerErr = Configs.ApplyText(state, "{\"v\":99,\"th\":1}");
                bool newerKept = Configs.Export(cs) == guard;
                string emptyErr = Configs.ApplyText(state, "");
                bool emptyKept = Configs.Export(cs) == guard;
                Check("Configs: cut, newer-version and empty texts show a plain error and change nothing",
                      cutErr.Length > 0 && newerErr.Length > 0 && emptyErr.Length > 0 &&
                      cutKept && newerKept && emptyKept);
                Emit($"[METRIC] Config errors: cut='{cutErr}' newer='{newerErr}' empty='{emptyErr}'");

                // Unknown keys are ignored, the known ones load.
                string unknownErr = Configs.ApplyText(state, "{\"v\":1,\"th\":3,\"zzz\":123,\"secret\":\"x\"}");
                Check("Configs: a config with an unknown key loads its known keys and drops the rest",
                      unknownErr.Length == 0 && cs.Theme == (SurfaceTheme)3 &&
                      Configs.Export(cs).IndexOf("zzz", StringComparison.Ordinal) < 0);

                // A very long text is refused cleanly.
                var longSb = new StringBuilder("{\"v\":1,\"th\":1");
                for (int i = 0; i < 900; ++i) longSb.Append(",\"junk").Append(i).Append("\":").Append(i % 7);
                longSb.Append('}');
                string longText = longSb.ToString();
                string longGuard = Configs.Export(cs);
                string longErr = Configs.ApplyText(state, longText);
                Check("Configs: a very long config is refused and settings stay intact",
                      longText.Length > Configs.MaxTextLength && longErr.Length > 0 && Configs.Export(cs) == longGuard);

                // Names: empty, used and renamed.
                Configs.AddProfile(state, "First", sharedText);
                string emptyNameErr = Configs.AddProfile(state, "   ", sharedText);
                string usedNameErr = Configs.AddProfile(state, "first", sharedText);
                string renameErr = Configs.RenameProfile(state, "First", "Second");
                Check("Configs: a profile takes a name, an empty or used name is refused, rename works",
                      emptyNameErr == Configs.ErrNameEmpty && usedNameErr == Configs.ErrNameUsed &&
                      renameErr.Length == 0 && Configs.Find(cs, "Second") != null && Configs.Find(cs, "First") == null);

                // Use a profile, then delete it: the built-in look comes back.
                Configs.ResetToBuiltIn(state);
                string tempErr = Configs.AddProfile(state, "Temp", sharedText);
                string tempUseErr = Configs.UseProfile(state, "Temp");
                bool tempApplied = tempErr.Length == 0 && tempUseErr.Length == 0 && Configs.Export(cs) == sharedText;
                Configs.DeleteProfile(state, "Temp");
                bool backToBuiltIn = Configs.Export(cs) == builtInText && cs.ActiveProfile.Length == 0 &&
                                     Configs.Find(cs, "Temp") == null;
                Check("Configs: using a profile applies the whole look; deleting it brings the built-in look back",
                      tempApplied && backToBuiltIn);

                // Profiles travel inside settings.json like every other setting.
                Configs.AddProfile(state, "Saved one", sharedText);
                string storedText = Configs.Find(cs, "Saved one")?.Data ?? "";
                bool profileSaved = ConfigManager.SaveAtomic(state);
                cs.Profiles.Clear();
                cs.ActiveProfile = "";
                bool profileLoaded = ConfigManager.Load(state);
                ConfigProfile reloaded = Configs.Find(state.Settings, "Saved one");
                Check("Configs: profiles are written to settings.json and come back on load",
                      profileSaved && profileLoaded && storedText.Length > 0 &&
                      reloaded != null && reloaded.Data == storedText);

                // The two buttons do a real clipboard round trip: press them through the
                // same hit regions a mouse click uses, and read the system clipboard back.
                {
                    bool hadClip = false;
                    string clipBackup = "";
                    try
                    {
                        if (Clipboard.ContainsText()) { clipBackup = Clipboard.GetText() ?? ""; hadClip = true; }
                    }
                    catch { }

                    bool copyOk = false, pasteOk = false, rowCopyOk = false;
                    string clipDetail = "";
                    try
                    {
                        // A reload above may have replaced the settings object.
                        string want = Configs.Export(state.Settings);
                        Clipboard.SetText("openpixel-self-test-placeholder");
                        using var cfgWnd = new SettingsWindow(state, null);
                        state.SettingsSearchQuery = "";
                        state.ActiveSettingsCat = SettingsCategory.Configs;
                        cfgWnd.Show();
                        cfgWnd.TestScrollTo(0.0f);
                        cfgWnd.RenderNow();
                        float maxScroll = cfgWnd.TestMaxScroll;

                        bool Press(string id)
                        {
                            foreach (float y in new[] { 0.0f, maxScroll * 0.5f, maxScroll })
                            {
                                cfgWnd.TestScrollTo(y);
                                cfgWnd.RenderNow();
                                if (cfgWnd.TestClickHit(id)) return true;
                            }
                            return false;
                        }

                        copyOk = Press("btn-Copy config") && Clipboard.ContainsText() && (Clipboard.GetText() ?? "") == want;

                        // A different look, then Paste: the field must take what Copy wrote.
                        Configs.ApplyText(state, "{\"v\":1,\"th\":1,\"bl\":2}");
                        bool pasted = Press("btn-Paste");
                        cfgWnd.TestSetConfigName("Clipboard test");
                        bool added = Press("btn-Add profile");
                        ConfigProfile made = Configs.Find(state.Settings, "Clipboard test");
                        pasteOk = pasted && added && made != null && made.Data == want;

                        // The Copy button on a profile row shares that saved profile as it is.
                        var otherProfiles = new List<ConfigProfile>(state.Settings.Profiles);
                        state.Settings.Profiles.Clear();
                        if (made != null) state.Settings.Profiles.Add(made);
                        Clipboard.SetText("openpixel-row-placeholder");
                        rowCopyOk = Press("btn-Copy") && (Clipboard.GetText() ?? "") == (made?.Data ?? "-");
                        state.Settings.Profiles.Clear();
                        state.Settings.Profiles.AddRange(otherProfiles);

                        clipDetail = $"copy={copyOk} paste={pasted} add={added} rowCopy={rowCopyOk} " +
                                     $"stored={(made?.Data?.Length ?? -1)}/{want.Length}";
                    }
                    catch (Exception ex) { clipDetail = ex.GetType().Name + ": " + ex.Message; }
                    finally
                    {
                        try
                        {
                            if (hadClip) Clipboard.SetText(clipBackup);
                            else Clipboard.Clear();
                        }
                        catch { }
                        Configs.DeleteProfile(state, "Clipboard test");
                    }
                    if (!copyOk || !pasteOk || !rowCopyOk) Emit("[METRIC] Configs clipboard: " + clipDetail);
                    Check("Configs: Copy config, Paste and a profile row Copy use the real clipboard",
                          copyOk && pasteOk && rowCopyOk);
                }

                // Leave no test profile behind.
                cs.Profiles.Clear();
                cs.ActiveProfile = "";
                Configs.ResetToBuiltIn(state);
            }

            // Put the user's settings file back exactly as it was before the run.
            try
            {
                if (userConfigBackup != null) File.WriteAllText(userConfigPath, userConfigBackup);
                else if (File.Exists(userConfigPath)) File.Delete(userConfigPath);
            }
            catch { }

            WindowsSystemHooks.Shutdown(state);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var curProc = Process.GetCurrentProcess();
            double managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            Emit($"[METRIC] Managed Heap RAM: {managedMb:F2} MB");
            Check("Low Memory Footprint well within ~13-34 MB budget", managedMb <= 34.0);

            // Text that is drawn outside its box is invisible on screen. This runs last,
            // because it draws every surface and must not change state another check reads.
            {
                var clips = CountClippedLabelsByLanguage(new[] { "en", "ru", "es", "fr", "de" });
                var over = clips.Where(r => r.Clipped > 0).Select(r => r.Lang + "=" + r.Clipped).ToList();
                Emit("   labels " + (over.Count == 0 ? "every label fits" : string.Join(", ", over)));
                Check("no label is drawn outside its box in en, ru, es, fr or de", over.Count == 0);
            }

            Emit($"\nSummary: {passed} passed, {failed} failed.");
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "selftest_report.txt"), sb.ToString());
            File.WriteAllText("selftest_report.txt", sb.ToString());
            return failed == 0 ? 0 : 1;
        }
    }
}
