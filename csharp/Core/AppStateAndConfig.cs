using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenPixel.Services;

namespace OpenPixel.Core
{
    // ========================================================================
    // User Settings Schema (10 Categories, Liquid Glass Default Out of the Box)
    // ========================================================================
    // One pinned desktop widget: type, last position and scale, restored on launch.
    public sealed class WidgetPinRecord
    {
        public int Type { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int ScalePercent { get; set; } = 100;
        public int StyleMode { get; set; } = 0;
        public int CustomAccentArgb { get; set; } = 0;
    }

    public sealed class AppAudioSession
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public float Volume01 { get; set; } = 1.0f;
        public bool Muted { get; set; }
    }

    public sealed class WallpaperLayoutProfile
    {
        public SurfaceTheme Theme { get; set; } = SurfaceTheme.LiquidGlass;
        public List<WidgetPinRecord> PinnedWidgets { get; set; } = new();
    }

    public sealed class AppSettings
    {
        // Bumped when defaults must be re-applied to an existing settings.json.
        public int ConfigRevision { get; set; } = 4;

        // Glass that fails is drawn as solid Black instead of crashing. A black
        // surface carries no wallpaper detail, so it is not capture-excluded.
        public bool FallbackBlackOnGlassCrash { get; set; } = false;

        // Desktop widget layout survives restarts.
        public List<WidgetPinRecord> PinnedWidgets { get; set; } = new();

        // 1. General
        public bool HasCompletedOnboarding { get; set; } = false;
        public string LastSeenVersion { get; set; } = "";
        public string PendingUpdateNotes { get; set; } = "";

        // Updates are opt-in: nothing installs by itself while this is false.
        public bool AutoUpdateEnabled { get; set; } = false;
        // Last version that started, so Settings can offer a one-click rollback.
        public string LastRunVersion { get; set; } = "";
        public string PreviousVersion { get; set; } = "";
        public bool LaunchAtStartup { get; set; } = true;
        // Display language: "en" (default) or "ru". A legacy "system" value reads as English.
        public string Language { get; set; } = "en";
        public bool SlimStripUnderMaximized { get; set; } = true;
        public bool NotificationsInIsland { get; set; } = true;
        public bool VolumeInIsland { get; set; } = true;
        public bool ClipboardHistoryEnabled { get; set; } = true;
        public bool DrawWithProcessor { get; set; } = false;
        public bool ReverseScrolling { get; set; } = false;
        public bool PauseEffectsOnBattery { get; set; } = true;
        // Optional once-a-day GitHub star reminder. Never gates a feature.
        public bool DailyStarReminder { get; set; } = true;
        public string LastStarNotificationDate { get; set; } = "";

        // 2. Accessibility
        public float TextScale { get; set; } = 1.0f;
        public float TabIconSizePercent { get; set; } = 100.0f; // 70..160% customizable top tab icon size
        public bool ShowUsbPopups { get; set; } = true; // Toggleable USB device connect/disconnect toasts
        public bool ReplaceWindowsToasts { get; set; } = true; // Hide native Windows desktop toast when shown in notch
        public bool HigherContrast { get; set; } = false;
        public bool ReduceMotion { get; set; } = false;
        public float NoticeDurationSec { get; set; } = 4.5f;

        // 3. Island & Appearance (LIQUID GLASS ENABLED BY DEFAULT!)
        public IslandShape Shape { get; set; } = IslandShape.Notch;
        public EdgePlacement Edge { get; set; } = EdgePlacement.TopCenter;
        public int MonitorIndex { get; set; } = 0;
        public bool FollowActiveMonitor { get; set; } = true; // Automatically move notch to whichever monitor the mouse is on
        public float TopEdgeDistanceDip { get; set; } = 0.0f;
        public float CornerRadiusScale { get; set; } = 1.0f;
        public float PillSizePercent { get; set; } = 100.0f;
        public float OpenSizePercent { get; set; } = 100.0f;
        // Zero follows the active theme; otherwise this color overrides its accent.
        public int AccentColorArgb { get; set; } = 0;
        public MotionSpeed MotionSpeed { get; set; } = MotionSpeed.Normal;
        public float HoverOpenDelaySec { get; set; } = 0.15f;
        public float TabScrollSpeed { get; set; } = 0.75f; // [0.25..2.0] controls notch top tab scroll-wheel speed
        public bool ReopenOnLastTab { get; set; } = true;
        public bool NotchAutoHide { get; set; } = true; // Collapse to the slim idle strip over apps; stay normal on desktop; hover to open.
        public float IdleNotchLengthPercent { get; set; } = 100.0f; // 0 = hidden until top-center hover, 100 = default length
        public float IdleNotchWidthPercent { get; set; } = 100.0f; // 0 = hidden until top-center hover, 100 = default thickness (1.75 DIP)
        public bool PerWallpaperWidgetLayouts { get; set; } = true; // Save & restore widget positions + theme per wallpaper
        public Dictionary<string, WallpaperLayoutProfile> WallpaperLayouts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public RestingInfoMode RestingMode { get; set; } = RestingInfoMode.MediaOnly;
        public bool ShowIdleClock { get; set; } = true;
        public bool ShowSongTitleInClosedPill { get; set; } = false;
        public bool ShowLyricsOnRestingNotch { get; set; } = false;
        public bool HideFromScreenshots { get; set; } = false;
        public bool ScreenshotModeBypass { get; set; } = false;
        public bool DemoMusicMockup { get; set; } = false;
        public SurfaceTheme Theme { get; set; } = SurfaceTheme.LiquidGlass; // Default out of the box!
        public float GlassBlurRadius { get; set; } = 20.0f; // Clamped [0..40]
        public int GlassClarity { get; set; } = 60; // 0 = soft glass, 100 = clear glass
        public ProgressBarStyle ProgressBar { get; set; } = ProgressBarStyle.Wave;
        public VisualizerStyle Visualizer { get; set; } = VisualizerStyle.Pixels;
        public CardBackgroundMode CardBackground { get; set; } = CardBackgroundMode.AlbumColours;
        public int FontIndex { get; set; } = 0;

        // 4. Panels (everything up to and including Mic/Calls enabled by default; modules after Mic disabled by default; Files removed from notch)
        public static readonly PanelId[] DefaultPanelOrder =
        {
            PanelId.Music, PanelId.Web, PanelId.Notifications, PanelId.Chat,
            PanelId.Shelf, PanelId.Clipboard, PanelId.Widgets, PanelId.Controls,
            PanelId.Launcher, PanelId.PhoneDeck, PanelId.Calls, PanelId.Memory
        };
        public static readonly PanelId[] AllConfigurablePanels =
        {
            PanelId.Music, PanelId.Web, PanelId.Notifications, PanelId.Chat,
            PanelId.Shelf, PanelId.Clipboard, PanelId.Widgets, PanelId.Controls,
            PanelId.Launcher, PanelId.PhoneDeck, PanelId.Calls, PanelId.Memory,
            PanelId.Terminal, PanelId.GitHub, PanelId.AiChat, PanelId.AiUsage,
            PanelId.Discord, PanelId.Wallpapers
        };
        public bool MemoryAutoCleanEnabled { get; set; } = false;
        public int MemoryAutoCleanThreshold { get; set; } = 82;
        public bool MemoryPanelMigrated { get; set; } = false;
        public List<PanelId> PanelOrder { get; set; } = new(DefaultPanelOrder);
        public bool ClockTimestampsInNotifications { get; set; } = true;
        public int MusicFilterMode { get; set; } = 0;
        public List<string> ExcludedMusicApps { get; set; } = new() { "msedgewebview2.exe" };
        public List<string> ExcludedNotificationApps { get; set; } = new();
        public List<string> IgnoredSensorApps { get; set; } = new() { "svchost.exe", "audiodg.exe", "SearchHost.exe", "RuntimeBroker.exe" };
        public bool WidgetsTabbedMode { get; set; } = false;
        public int ActiveWidgetTabIndex { get; set; } = 0;

        // 5. Widgets & Calendar in the Island
        public bool Use24HourClock { get; set; } = false;
        public string WeatherCity { get; set; } = "Local";
        public string WeatherCondition { get; set; } = "Fair";
        public int WeatherTempC { get; set; } = 20;
        public int WeatherHighC { get; set; } = 22;
        public int WeatherLowC { get; set; } = 14;
        public string WorldClockCity { get; set; } = "Tokyo";
        public int WorldClockOffsetHours { get; set; } = 9;
        public bool LockDesktopWidgets { get; set; } = false;
        public int DayClockScalePercent { get; set; } = 100;
        public int DayClockAccentColorArgb { get; set; } = Color.White.ToArgb();
        public List<string> IslandWidgets { get; set; } = new() { "calendar", "focus", "weather", "stats" };
        public List<string> PinnedNotchWidgets { get; set; } = new(); // Widgets pinned as dedicated icon tabs in the top notch bar
        public bool DayClockShowWeekday { get; set; } = true;
        public bool DayClockShowDate { get; set; } = true;
        public bool DayClockShowTime { get; set; } = true;
        public bool DayClockShowDashes { get; set; } = true;
        public bool DayClockShowNowPlaying { get; set; } = true;
        public bool DayClockShowWeather { get; set; } = true;
        public bool DayClockShowRecycleBin { get; set; } = true;
        public int DayClockLetterSpacing { get; set; } = 16;
        public string DayClockStyle { get; set; } = "mond"; // mond | sonoma | flip | pixel | vertical | cyber
        public bool SystemStatsPieChart { get; set; } = false; // Toggle Pie Chart vs Rings/Sparklines for CPU/GPU/RAM stats

        // 6. Calls & Voice
        public bool ShowGlobalMuteNotice { get; set; } = true;
        public bool ShowMicIndicatorDot { get; set; } = true;
        public bool ShowVoiceWaveBar { get; set; } = false;
        public string UpcomingMeetingTitle { get; set; } = "No upcoming events";
        public string UpcomingMeetingTime { get; set; } = "Calendar synced locally";
        public string UpcomingMeetingUrl { get; set; } = "";

        // Editable Global Shortcuts (format: "Ctrl+Alt+N")
        public string HotkeyOpenIsland { get; set; } = "Ctrl+Alt+N";
        public string HotkeyPlayPause { get; set; } = "Ctrl+Alt+P";
        public string HotkeyMuteMic { get; set; } = "Ctrl+Alt+M";
        public string HotkeyHideIsland { get; set; } = "Ctrl+Alt+H";
        public string HotkeyScreenshot { get; set; } = "Ctrl+Alt+S";
        public string HotkeyColorPicker { get; set; } = "Ctrl+Alt+C";
        public string HotkeyQuickLaunch1 { get; set; } = "Ctrl+Alt+1";
        public string HotkeyQuickLaunch2 { get; set; } = "Ctrl+Alt+2";
        public string HotkeyQuickLaunch3 { get; set; } = "Ctrl+Alt+3";
        public string HotkeyQuickLaunch4 { get; set; } = "Ctrl+Alt+4";
        public string HotkeyQuickLaunch5 { get; set; } = "Ctrl+Alt+5";
        public string HotkeyQuickLaunch6 { get; set; } = "Ctrl+Alt+6";
        public bool SyncThemeToAudioColor { get; set; } = false;

        // 7. Streaming
        public string TwitchChannel { get; set; } = "";
        public string YoutubeLiveId { get; set; } = "";
        public bool StreamChatEnabled { get; set; } = false;
        public bool ShowIslandChatPopups { get; set; } = true;
        public bool ShowObsRecPill { get; set; } = true;

        // 8. Gaming (DISABLEABLE GAME OVERLAY: Master Toggle + Off/SlimStrip/Normal)
        public bool GameOverlayMasterEnabled { get; set; } = true;
        public GameOverlayMode GameOverlayMode { get; set; } = GameOverlayMode.SlimStrip;
        public bool GameStripShowFps { get; set; } = true;
        public bool GameStripShowCpu { get; set; } = true;
        public bool GameStripShowGpu { get; set; } = true;
        public bool GameStripShowRam { get; set; } = true;
        public bool GameStripShowTemps { get; set; } = true;
        public bool GameStripShowNet { get; set; } = true;
        public bool GameStripNetInMbps { get; set; } = true;
        public bool GameStripShowBackground { get; set; } = true;
        public List<string> GameRulesAllowList { get; set; } = new() { "VALORANT-Win64-Shipping.exe", "cs2.exe", "javaw.exe", "hl2.exe" };
        // Apps the user marked "not a game". A blocked app never counts as a game,
        // even when it is fullscreen or on the allow list.
        public List<string> GameRulesBlockList { get; set; } = new();

        // 9. Tools (PC Deck, Bottom Notch Taskbar, Live Video Wallpaper, Shelf, API)
        public bool PcDeckEnabled { get; set; } = false; // OFF BY DEFAULT
        public int PcDeckPort { get; set; } = 47824;
        public int PcDeckTlsPort { get; set; } = 47825;
        public float DeckPointerSpeed { get; set; } = 1.0f;
        public float DeckScrollSpeed { get; set; } = 1.0f;
        public bool BottomTaskbarEnabled { get; set; } = false;
        public float TaskbarSizePercent { get; set; } = 100.0f; // 70..130% independent of Notch Size
        public List<string> CustomTaskbarPins { get; set; } = new(); // User-dragged/reordered taskbar pins
        public bool BootGreetingEnabled { get; set; } = false;       // OFF by default: "Good Morning / Afternoon" notch welcome message on boot & unlock
        public bool SyncWallpaperToLockScreen { get; set; } = false; // Sync chosen wallpaper + selected widgets to the real Windows Lock Screen
        public bool LockScreenWidgetClock { get; set; } = false;     // Disabled: Lock Screen uses widgets only; Home Screen uses clean Mond clock
        public bool LockScreenWidgetWeather { get; set; } = true;
        public bool LockScreenWidgetDate { get; set; } = false;
        public bool LockScreenWidgetStats { get; set; } = false;
        public string LockScreenWidgetPosition { get; set; } = "bottomLeft"; // topLeft | topRight | bottomLeft | bottomRight
        public string LockScreenCustomNote { get; set; } = "";
        public Dictionary<string, float[]> LockScreenWidgetCoords { get; set; } = new(); // per-widget [normX, normY] in 0..1
        public int LockScreenWidgetScalePercent { get; set; } = 100; // 70..150
        public int LockScreenClockScalePercent { get; set; } = 100;  // 50..200 independent lock screen clock size
        public int LockScreenClockColorArgb { get; set; } = Color.White.ToArgb(); // independent lock screen clock color
        public int LockScreenGlassOpacity { get; set; } = 60;        // 10..95
        public int LockScreenTextColorArgb { get; set; } = Color.White.ToArgb();
        public bool TaskbarMultiMonitor { get; set; } = false;
        public bool TaskbarPerScreenApps { get; set; } = true;
        public bool TaskbarAutoHideMaximized { get; set; } = false; // OFF by default: always show
        public bool TaskbarMacDockStyle { get; set; } = false;     // false = OpenPixel taskbar, true = floating macOS Dock
        public bool TaskbarShowTrash { get; set; } = true;         // Show Recycle Bin/Trash on macOS Dock
        public int TaskbarSeparatorIndex { get; set; } = -1;       // -1 = divider right before Trash; >=0 = icons after this index sit right of divider
        public bool TaskbarDockMagnification { get; set; } = true;
        public bool TaskbarLiveHoverPreviews { get; set; } = true;
        public bool TaskbarWinNumberHotkeys { get; set; } = true;
        public bool LiveVideoWallpaperEnabled { get; set; } = false;
        public string LiveVideoWallpaperPath { get; set; } = "";
        public Dictionary<int, string> MonitorVideoWallpapers { get; set; } = new();
        public float WallpaperHue { get; set; } = 0.0f;
        public float WallpaperSaturation { get; set; } = 100.0f;
        public float WallpaperBrightness { get; set; } = 100.0f;
        public float WallpaperContrast { get; set; } = 100.0f;
        public bool PauseVideoWallpaperWhenCovered { get; set; } = true;
        public string PhotosFolder { get; set; } = "";
        public List<string> StockSymbols { get; set; } = new() { "AAPL", "MSFT", "NVDA" };
        // A high and a low target for each symbol. 0 means no target.
        public List<StockTarget> StockTargets { get; set; } = new();
        public bool KeepCapturesOffShelf { get; set; } = false;
        public bool LoopbackApiEnabled { get; set; } = true;
        public int LoopbackApiPort { get; set; } = 47823;
        public List<LauncherSlotConfig> LauncherSlots { get; set; } = new();
        public List<string> CustomCodingAgents { get; set; } = new();

        // 10. Built-in tools (Terminal, GitHub, AI chat/usage, Discord, conversion, wallpapers)
        public string GitHubUsername { get; set; } = "";
        public List<string> PinnedGitHubRepos { get; set; } = new();
        public string TerminalShell { get; set; } = "PowerShell";
        public string TerminalWorkingDirectory { get; set; } = "";
        public string AiProvider { get; set; } = "Free";
        public string AiBaseUrl { get; set; } = "https://text.pollinations.ai";
        public string AiModel { get; set; } = "openai";
        public int AiMaxTokens { get; set; } = 700;
        public string DiscordClientId { get; set; } = "";
        public bool DiscordAutoConnect { get; set; } = true;
        // Which Discord permissions the saved token was made with. An older value
        // means the friends permission is missing, so Connect asks once again.
        public int DiscordScopeVersion { get; set; } = 0;
        public string SteamId64 { get; set; } = "";
        public bool EasySnapEnabled { get; set; } = true;
        public EasySnapShortcut EasySnapShortcut { get; set; } = EasySnapShortcut.Shift;
        public Dictionary<string, EasySnapMonitorConfig> EasySnapMonitors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool QuickStartEnabled { get; set; } = true;
        public string HotkeyQuickStart { get; set; } = "Alt+Space";
        public bool QuickLookEnabled { get; set; } = true;
        public string FileConversionOutputFolder { get; set; } = "";
        public int FileConversionQuality { get; set; } = 90;
        public int FileConversionMaxDimension { get; set; } = 0;
        public bool RadialConverterEnabled { get; set; } = true;
        public string HotkeyRadialConverter { get; set; } = "Alt+Q";
        public string HotkeyWallpaperPicker { get; set; } = "Ctrl+Alt+W";
        public string WallpaperFolder { get; set; } = "";
        public string WallpaperFit { get; set; } = "Fill";
        public int WallpaperRotationMinutes { get; set; } = 0;
        public int WallpaperIndex { get; set; } = 0;
        public long WallpaperLastChangeMs { get; set; } = 0;

        // 11. Configs: named looks that travel as short text. Each profile keeps the
        // same compact text the user copies, so what you send is what you store.
        public List<ConfigProfile> Profiles { get; set; } = new();
        // Empty means the built-in look is on.
        public string ActiveProfile { get; set; } = "";
    }

    // ========================================================================
    // GlobalAppState with Atomic Render-Tick Parameter Queuing
    // Dragging the Liquid Glass blur slider or switching themes NEVER disposes
    // or recreates render surfaces mid-frame; it queues atomic updates that
    // are committed safely at the start of the next render tick!
    // ========================================================================
    public sealed class TerminalTabSession
    {
        public string Shell { get; set; } = "PowerShell"; // "PowerShell" | "CMD"
        public string Cwd { get; set; } = "";
        public List<TerminalLine> Lines { get; } = new();
        public int Scroll { get; set; } = 0;
        public bool Busy { get; set; } = false;
    }

    public sealed class GlobalAppState
    {
        public static GlobalAppState Instance { get; } = new();

        public readonly object SyncRoot = new();
        public AppSettings Settings { get; set; } = new();

        // ------------------------------------------------------------------
        // Theme cross-fade: switching surfaces eases from the theme on screen to
        // the new one over ~320 ms using wall-clock time, so the transition is
        // identical no matter which window happens to tick first.
        // ------------------------------------------------------------------
        private const float ThemeBlendDurationMs = 320.0f;
        private SurfaceTheme _themeBlendFrom = SurfaceTheme.LiquidGlass;
        private SurfaceTheme _themeBlendTo = SurfaceTheme.LiquidGlass;
        private long _themeBlendStartMs = -1;

        public SurfaceTheme ThemeBlendFrom => _themeBlendFrom;
        public SurfaceTheme ThemeBlendTo => _themeBlendTo;

        public float ThemeBlendProgress01
        {
            get
            {
                if (_themeBlendStartMs < 0) return 1.0f;
                float raw = Math.Clamp((ConfigManager.GetTickMs() - _themeBlendStartMs) / ThemeBlendDurationMs, 0.0f, 1.0f);
                return raw >= 1.0f ? 1.0f : SpringPresets.CubicEaseInOut(raw);
            }
        }

        public bool IsThemeBlending => ThemeBlendProgress01 < 0.999f;

        public ThemeSpec CurrentTheme
        {
            get
            {
                float t = ThemeBlendProgress01;
                ThemeSpec current = t >= 0.999f
                    ? ThemeSpec.Get(_themeBlendTo)
                    : ThemeSpec.Lerp(ThemeSpec.Get(_themeBlendFrom), ThemeSpec.Get(_themeBlendTo), t);

                bool audioSync = Settings.SyncThemeToAudioColor && Media.HasSession;
                if (!audioSync && Settings.AccentColorArgb == 0) return current;

                Color accent = audioSync
                    ? Media.DominantColor
                    : Color.FromArgb(Settings.AccentColorArgb);
                // Ensure audio-synced accent is bright & legible on dark surfaces
                if (audioSync && !current.IsLight)
                {
                    int maxC = Math.Max(accent.R, Math.Max(accent.G, accent.B));
                    if (maxC < 150)
                    {
                        float boost = 165.0f / Math.Max(1, maxC);
                        accent = Color.FromArgb(255,
                            Math.Min(255, (int)(accent.R * boost)),
                            Math.Min(255, (int)(accent.G * boost)),
                            Math.Min(255, (int)(accent.B * boost)));
                    }
                }

                Color edge = audioSync
                    ? Color.FromArgb(Math.Max(current.Edge.A, (byte)76), accent.R, accent.G, accent.B)
                    : current.Edge;
                Color muted = audioSync
                    ? Color.FromArgb(current.TextMuted.A,
                        (current.TextMuted.R * 3 + accent.R) / 4,
                        (current.TextMuted.G * 3 + accent.G) / 4,
                        (current.TextMuted.B * 3 + accent.B) / 4)
                    : current.TextMuted;

                return new ThemeSpec
                {
                    Name = current.Name,
                    Fill = current.Fill,
                    Edge = edge,
                    Accent = accent,
                    TextPrimary = current.TextPrimary,
                    TextMuted = muted,
                    TextFaint = current.TextFaint,
                    DefaultBar = current.DefaultBar,
                    IsGlass = current.IsGlass,
                    IsLight = current.IsLight
                };
            }
        }

        public void SnapThemeBlend(SurfaceTheme theme)
        {
            _themeBlendFrom = theme;
            _themeBlendTo = theme;
            _themeBlendStartMs = -1;
        }

        private void BeginThemeBlend(SurfaceTheme theme, bool instant)
        {
            if (theme == _themeBlendTo) return;
            _themeBlendFrom = _themeBlendTo;
            _themeBlendTo = theme;
            _themeBlendStartMs = instant ? -1 : ConfigManager.GetTickMs();
            if (instant) _themeBlendFrom = theme;
        }

        // Atomic Pending Render Parameters (prevents mid-frame slider crashes!)
        public int DraggingWidgetSlot = -1;
        public int HoverDropWidgetSlot = -1;
        public float MicPeakLevel01 = 0.0f;
        public float MicSmoothedLevel01 = 0.0f;
        public bool MediaLoopEnabled = false;
        public bool ReminderComposerOpen = false;
        public string ReminderDraftTitle = "";
        public int ReminderDraftMinutes = 30;

        private bool _hasPendingRenderParams = false;
        private float _pendingBlurRadius = 20.0f;
        private SurfaceTheme _pendingTheme = SurfaceTheme.LiquidGlass;
        private float _pendingCornerScale = 1.0f;

        public void QueueBlurRadius(float rawRadius)
        {
            float clamped = Math.Clamp(MathF.Round(rawRadius), 0.0f, 40.0f);
            lock (SyncRoot)
            {
                _pendingBlurRadius = clamped;
                _pendingTheme = Settings.Theme;
                _pendingCornerScale = Settings.CornerRadiusScale;
                _hasPendingRenderParams = true;
            }
        }

        public void QueueTheme(SurfaceTheme theme)
        {
            lock (SyncRoot)
            {
                _pendingTheme = theme;
                _pendingBlurRadius = Math.Clamp(Settings.GlassBlurRadius, 0.0f, 40.0f);
                _pendingCornerScale = Settings.CornerRadiusScale;
                _hasPendingRenderParams = true;
            }
        }

        public void QueueCornerRadiusScale(float scale)
        {
            float clamped = Math.Clamp(scale, 0.15f, 1.0f);
            lock (SyncRoot)
            {
                _pendingCornerScale = clamped;
                _pendingBlurRadius = Math.Clamp(Settings.GlassBlurRadius, 0.0f, 40.0f);
                _pendingTheme = Settings.Theme;
                _hasPendingRenderParams = true;
            }
        }

        public bool CommitPendingParametersOnRenderTick()
        {
            lock (SyncRoot)
            {
                if (!_hasPendingRenderParams) return false;
                Settings.GlassBlurRadius = Math.Clamp(_pendingBlurRadius, 0.0f, 40.0f);
                if (Settings.Theme != _pendingTheme)
                {
                    BeginThemeBlend(_pendingTheme, Settings.ReduceMotion);
                }
                Settings.Theme = _pendingTheme;
                Settings.CornerRadiusScale = Math.Clamp(_pendingCornerScale, 0.15f, 1.0f);
                _hasPendingRenderParams = false;
                return true;
            }
        }

        // Live UI & Spring Animation State
        public bool IslandOpen = false;
        public bool IslandHidden = false;
        public bool IsRecordingScreen = false;
        public long RecordingStartMs = 0;
        public bool IsFullscreenGameActive = false;
        public bool IsAnyFullscreenApp = false;
        public bool IsForegroundMaximized = false;
        // True only when the desktop itself (Progman/WorkerW) has focus. The full
        // notch is reserved for the home screen; every app, flyout and the Start
        // menu leaves this false so the resting pill stays slim.
        public bool IsDesktopForeground = true;
        public int ClipboardScrollOffset = 0;
        public bool SendToPhoneIncludeClipboard = true;
        public bool IsGameCursorShowing = true; // False when mouse is locked/hidden for aiming in a game!
        public string ActiveFullscreenApp = "";

        public PanelId ActivePanel = PanelId.Music;
        public PanelId PreviousPanel = PanelId.Music;
        public PanelId ShownPanel = PanelId.Music;
        // Set when a tab, app or island change must get a new glass picture at once.
        public bool GlassDirty = false;
        // A tab change snaps the card to its new size on the next frame.
        public bool SnapPanelNextFrame = false;
        // When the tab changed. The renderer turns this into one timing line.
        public long TabSwitchRequestedMs = 0;
        public bool ShowCalendarInIsland = false; // Newly shipped Calendar in the island view!
        public bool ShowControlsMixer = false;
        public int ControlsMixerScroll = 0;
        public bool ShowControlsEasySnap = false;
        public int EasySnapSelectedMonitorIdx = 0;
        public readonly List<AppAudioSession> AppAudioSessions = new();
        public long LastAppAudioScanMs = 0;
        public bool ShowDeckInIsland = false;     // Dedicated PC Deck view in the island!
        public bool ShowLyricsInIsland = false;   // Expand inline synced lyrics inside Music card
        public int CalendarMonthOffset = 0;
        public ClipboardCategory ActiveClipCat = ClipboardCategory.All;
        public SettingsCategory ActiveSettingsCat = SettingsCategory.Appearance;
        public string SettingsSearchQuery = "";

        // Music card interactive animation state (matching the reference island.js)
        public float SwapAtSec = -1000.0f;
        public int SwapDir = 1;
        public float PrevKickSec = -1000.0f;
        public float NextKickSec = -1000.0f;
        public float PlayKickSec = -1000.0f;
        public float MarqueeSec = 0.0f;
        public string LastMediaTrackKey = "";
        public int LastRestingLyricIndex = -1;
        public float RestingLyricChangeSec = -100.0f;
        public float LyricsSmoothIndex = 0.0f;
        public bool PlayButtonPressed = false;
        public float AudioPeakSmoothed = 0.0f;
        public float MicPeakSmoothed = 0.0f;

        public string ActivePinnedWidgetId = "";
        public string HoveredHitId = "";
        public long HoveredHitSinceMs = 0;
        public RectangleF HoveredHitRect = RectangleF.Empty;

        public void SelectPanel(PanelId pid)
        {
            ActivePinnedWidgetId = "";
            if (pid == ActivePanel && pid == ShownPanel) return;
            InlineInputActive = false;
            InlineInputText = "";
            InlineInputKind = NotchInputKind.None;
            PreviousPanel = ActivePanel;
            ActivePanel = pid;
            TabSwitchRequestedMs = ConfigManager.GetTickMs();
            if (Settings.ReduceMotion || !IslandOpen)
            {
                ShownPanel = pid;
                PanelSpring.Snap(100.0f);
            }
            else
            {
                // Smooth spring crossfade + card width/height resize transition between tabs
                PanelSpring.SetTarget(0.0f, false);
            }
        }

        public void SelectPinnedWidget(string widgetId)
        {
            if (string.IsNullOrWhiteSpace(widgetId)) return;
            if (ActivePanel == PanelId.Widgets && ShownPanel == PanelId.Widgets &&
                string.Equals(ActivePinnedWidgetId, widgetId, StringComparison.OrdinalIgnoreCase))
                return;
            InlineInputActive = false;
            InlineInputText = "";
            InlineInputKind = NotchInputKind.None;
            PreviousPanel = ActivePanel;
            bool alreadyOnWidgets = ActivePanel == PanelId.Widgets && ShownPanel == PanelId.Widgets;
            ActivePanel = PanelId.Widgets;
            ActivePinnedWidgetId = widgetId;
            ShowCalendarInIsland = false;
            ShowRemindersInWidgets = false;
            TabSwitchRequestedMs = ConfigManager.GetTickMs();
            if (alreadyOnWidgets || Settings.ReduceMotion || !IslandOpen)
            {
                ShownPanel = PanelId.Widgets;
                PanelSpring.Snap(100.0f);
            }
            else
            {
                PanelSpring.SetTarget(0.0f, false);
            }
            WindowsSystemHooks.RequestUiWake();
        }

        // All widgets can be pinned to the top bar except built-in duplicates & floating wallpaper clocks.
        public static readonly HashSet<string> PinnableNotchWidgetIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "quote", "netspeed", "countdown", "friends", "stocks",
            "focus", "weather", "stats", "todo", "batteries",
            "calendar", "clock", "worldclock", "photos", "flipclock", "nowplaying"
        };

        public static bool IsWidgetPinnableToNotch(string widgetId)
            => !string.IsNullOrWhiteSpace(widgetId) && PinnableNotchWidgetIds.Contains(widgetId.Trim());

        public int NotificationScrollOffset = 0;

        public bool TogglePinnedNotchWidget(string widgetId)
        {
            if (string.IsNullOrWhiteSpace(widgetId)) return false;
            Settings.PinnedNotchWidgets ??= new List<string>();
            Settings.PinnedNotchWidgets.RemoveAll(w => !IsWidgetPinnableToNotch(w));
            int existing = Settings.PinnedNotchWidgets.FindIndex(w => string.Equals(w, widgetId, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                Settings.PinnedNotchWidgets.RemoveAt(existing);
                if (string.Equals(ActivePinnedWidgetId, widgetId, StringComparison.OrdinalIgnoreCase))
                    ActivePinnedWidgetId = "";
                return false;
            }
            if (!IsWidgetPinnableToNotch(widgetId)) return false;
            if (Settings.PinnedNotchWidgets.Count >= 6)
                Settings.PinnedNotchWidgets.RemoveAt(0);
            Settings.PinnedNotchWidgets.Add(widgetId);
            return true;
        }

        // 240 Hz Springs
        public readonly Spring OpenSpring = new(0.0f);
        public readonly Spring FadeSpring = new(0.0f);
        public readonly Spring PanelSpring = new(100.0f);
        public readonly Spring NotchSpring = new(100.0f);
        public readonly Spring SlimIdleSpring = new(0.0f);
        public readonly Spring RecSpring = new(0.0f);
        public readonly Spring FlipSpring = new(100.0f);
        public readonly Spring PlaySpring = new(0.0f);
        // The demo eases the play/pause glyph at rate 14 (eased.morph), not with a spring.
        public float MorphEase = 1.0f;
        // The demo fades the cover-colour backdrop at rate 5 (eased.bgK).
        public float AlbumBgEase = 1.0f;
        public readonly Spring CardWidthSpring = new(DipMetrics.CardW);
        public readonly Spring CardHeightSpring = new(DipMetrics.HMusic);
        public readonly Spring PillWidthSpring = new(DipMetrics.PillW);
        public volatile bool SnapNextGeometryFrame = false;
        public readonly Spring PillHeightSpring = new(DipMetrics.PillH);
        public readonly Spring ToastSpring = new(0.0f);

        // Smooth Hover Alphas (key -> 0..1)
        public readonly Dictionary<string, float> HoverAlphas = new();
        public readonly Dictionary<string, float> HoverTargets = new();

        // Hover & Pointer State
        public bool PointerInsideIsland = false;
        public float PointerDipX = -1000.0f;
        public float PointerDipY = -1000.0f;

        // Transient Top-Center Pop-Up State
        public bool ToastActive = false;
        public TopPopupType ToastPopupType = TopPopupType.None;
        public float ToastProgress01 = 0.0f;
        public string ToastTitle = "";
        public string ToastSubtitle = "";
        public string ToastOtpCode = "";
        public bool ToastOtpCopied = false;
        public Bitmap ToastPreviewImage = null;

        public void SetToastPreviewImage(Bitmap next)
        {
            Bitmap prev = ToastPreviewImage;
            ToastPreviewImage = next;
            if (prev != null && !ReferenceEquals(prev, next))
            {
                try { prev.Dispose(); } catch { }
            }
        }
        public string ToastAppName = "";
        public Color ToastAccent = Color.FromArgb(255, 78, 179, 255);
        public long ToastStartMs = 0;
        public long ToastExpireMs = 0;
        public bool ToastIsReminder = false;
        public long ActiveReminderId = 0;

        // Real System State (Zero Placeholders)
        public readonly MediaSessionState Media = new();
        public readonly HardwareTelemetry Telemetry = new();
        public readonly PrivacySensorState Sensors = new();

        public string ActiveAudioRenderDeviceId = "";
        public bool AudioBaselineInitialized = false;
        public float MasterVolume = 50.0f;
        public bool MasterOutputMuted = false;
        public bool GlobalMicMuted = false;
        public float MicPeakLevel = 0.0f;
        public float MonitorBrightness = 80.0f;
        public bool BrightnessSupported = false;
        public bool WifiEnabled = true;
        public bool BluetoothEnabled = true;
        public bool NightLightEnabled = false;
        public bool FocusModeEnabled = false;
        public int PowerModeIndex = 1;
        public string LastPickedColorHex = "";

        // Collections (Zero Fake Items)
        public readonly List<PinnedWebSite> PinnedSites = new();
        public readonly List<NotificationItem> Notifications = new();
        public readonly List<AgentSessionItem> Agents = new();
        public readonly List<ChatMessageItem> ChatMessages = new();
        public readonly List<ShelfFileItem> ShelfFiles = new();
        public readonly List<ClipboardEntry> ClipboardHistory = new();
        public readonly List<TodoItem> TodoList = new();
        public readonly List<ReminderItem> Reminders = new();
        public readonly List<CustomTileData> CustomTiles = new();
        public readonly LauncherSlot[] LauncherSlots = new LauncherSlot[6];
        public readonly List<PairedDeckDevice> PairedDeckDevices = new();

        // Built-in tools: runtime only, deliberately kept out of config.json.
        public readonly List<TerminalLine> TerminalLines = new();
        public int ActiveTerminalTabIndex = 0;
        public readonly List<TerminalTabSession> TerminalTabs = new();
        public readonly List<AiChatMessage> AiChatMessages = new();
        public readonly List<string> WallpaperFiles = new();
        public readonly GitHubSnapshot GitHub = new();
        public readonly DiscordSnapshot Discord = new();
        public readonly OnlineFriendsSnapshot OnlineFriends = new();
        public readonly AiUsageSnapshot AiUsage = new();
        public readonly ConversionSnapshot Conversion = new();
        public bool TerminalBusy = false;
        public string TerminalCwd = "";
        public int TerminalScroll = 0;
        public bool AiChatBusy = false;
        public bool AiScreenVisionEnabled = false;
        public string AiChatError = "";
        public int AiChatScroll = 0;
        public int AiUsageScroll = 0;
        public RectangleF AiUsageModelListRect = RectangleF.Empty;
        public bool InlineInputActive = false;
        public NotchInputKind InlineInputKind = NotchInputKind.None;
        public string InlineInputText = "";
        public long InlineInputFocusMs = 0;
        public long WallpaperScanMs = 0;
        public string WallpaperError = "";
        public int WallpaperPage = 0;

        // Focus Timer
        public bool FocusTimerRunning = false;
        public string FocusTimerLabel = "focus";
        public int FocusTimerTotalMin = 25;
        public int FocusTimerBreakMin = 5;
        public int FocusTimerRemainingSec = 25 * 60;
        public bool ShowRemindersInWidgets = false;

        // OBS & Drawers
        public bool ObsRecordingActive = false;
        public long ObsRecordingStartMs = 0;
        public bool ChatDrawerVisible = false;
        public bool MicPillDismissedForCall = false;
        public int ActiveFollowMonitorIndex = -1;
        public bool LyricsDrawerVisible = false;
        public bool WebDrawerVisible = false;
        public string CurrentWebDrawerUrl = "";
        public string CurrentWebDrawerTitle = "";
        public bool SendToPhoneQrActive = false;
        public string SendToPhoneUrl = "";

        // PC Deck Security & Certificate Pinning
        public bool IsNetworkPrivate = true;
        public string LocalPrivateIp = "127.0.0.1";
        public string LocalMacAddress = "00:00:00:00:00:00";
        public string PcCertFingerprint = "";
        public string ActivePairingCode = "";
        public long PairingCodeExpireMs = 0;
    }

    public static class ConfigManager
    {
        public static long GetTickMs() => Environment.TickCount64;

        public static string GetAppDataDirectory()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                {
                    string dir = Path.Combine(localAppData, "OpenPixel");
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, ".write_probe");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    return dir;
                }
            }
            catch { }

            string fallback = Path.Combine(AppContext.BaseDirectory, "OpenPixelData");
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        public static string GetConfigFilePath() => Path.Combine(GetAppDataDirectory(), "settings.json");
        public static string GetClipboardPinsPath() => Path.Combine(GetAppDataDirectory(), "clipboard_pins.json");
        public static string GetRemindersPath() => Path.Combine(GetAppDataDirectory(), "reminders.json");

        public static string GetClipboardImagesDirectory()
        {
            string dir = Path.Combine(GetAppDataDirectory(), "clipboard_images");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        public static string GetCapturesDirectory()
        {
            try
            {
                string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!string.IsNullOrEmpty(pics))
                {
                    string cap = Path.Combine(pics, "OpenPixel Captures");
                    Directory.CreateDirectory(cap);
                    return cap;
                }
            }
            catch { }
            string fallback = Path.Combine(GetAppDataDirectory(), "Captures");
            try { Directory.CreateDirectory(fallback); } catch { }
            return fallback;
        }

        // Launch-at-startup is a real per-user Run entry, not just a stored flag.
        public static void ApplyLaunchAtStartup(bool enabled)
        {
            try
            {
                using Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run");
                if (key == null) return;
                if (enabled)
                {
                    string exe = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                        exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                        exe = Path.Combine(AppContext.BaseDirectory, "OpenPixel.exe");
                    if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                        key.SetValue("OpenPixel", "\"" + exe + "\"");
                }
                else
                {
                    key.DeleteValue("OpenPixel", false);
                }
            }
            catch { }
        }

        public static string GetDiagnosticLogPath()
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(appData))
                {
                    string dir = Path.Combine(appData, "OpenPixel");
                    Directory.CreateDirectory(dir);
                    return Path.Combine(dir, "openpixel.log");
                }
            }
            catch { }
            return Path.Combine(GetAppDataDirectory(), "openpixel.log");
        }

        public static void InitializeDefaults(GlobalAppState state)
        {
            lock (state.SyncRoot)
            {
                // Ensure Liquid Glass is the default theme out of the box!
                state.Settings.Theme = SurfaceTheme.LiquidGlass;
                state.Settings.GlassBlurRadius = Math.Clamp(state.Settings.GlassBlurRadius, 0.0f, 40.0f);
                state.Settings.GlassClarity = Math.Clamp(state.Settings.GlassClarity, 0, 100);
                state.Settings.ConfigRevision = Math.Max(state.Settings.ConfigRevision, 4);
                state.NotchSpring.Snap(state.Settings.Shape == IslandShape.Notch ? 100.0f : 0.0f);

                // Zero placeholders anywhere
                state.Media.HasSession = false;
                state.Media.IsPlaying = false;
                state.Media.Title = "";
                state.Media.Artist = "";
                state.Telemetry.Fps = 0.0f;
                state.Telemetry.FpsAvailable = false;
                state.Telemetry.GpuPercent = 0.0f;
                state.Telemetry.GpuPercentAvailable = false;

                if (state.PinnedSites.Count == 0)
                {
                    state.PinnedSites.Add(new PinnedWebSite { Title = "YT Music", Url = "https://music.youtube.com", BadgeColor = Color.FromArgb(255, 255, 46, 76) });
                    state.PinnedSites.Add(new PinnedWebSite { Title = "YouTube",  Url = "https://www.youtube.com",   BadgeColor = Color.FromArgb(255, 255, 0, 51) });
                    state.PinnedSites.Add(new PinnedWebSite { Title = "Spotify",  Url = "https://open.spotify.com",  BadgeColor = Color.FromArgb(255, 30, 215, 96) });
                }

                for (int i = 0; i < 6; ++i)
                {
                    state.LauncherSlots[i] ??= new LauncherSlot { Label = "+ Add", TargetPath = "" };
                }
            }
        }

        public static bool Load(GlobalAppState state)
        {
            InitializeDefaults(state);
            bool loadedSettings = false;
            try
            {
                string path = GetConfigFilePath();
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                        if (loaded != null)
                        {
                            lock (state.SyncRoot)
                            {
                                loaded.GlassBlurRadius = Math.Clamp(loaded.GlassBlurRadius, 0.0f, 40.0f);
                                loaded.GlassClarity = Math.Clamp(loaded.GlassClarity, 0, 100);
                                loaded.CornerRadiusScale = Math.Clamp(loaded.CornerRadiusScale, 0.15f, 1.0f);
                                loaded.HoverOpenDelaySec = Math.Clamp(loaded.HoverOpenDelaySec, 0.0f, 1.5f);
                                loaded.TextScale = Math.Clamp(loaded.TextScale, 0.85f, 1.5f);

                                // One-time migration: earlier configs may have saved a non-glass
                                // theme or an extreme blur value. Re-apply the Liquid Glass default.
                                if (loaded.ConfigRevision < 2)
                                {
                                    loaded.Theme = SurfaceTheme.LiquidGlass;
                                    loaded.GlassBlurRadius = 20.0f;
                                    loaded.ConfigRevision = 2;
                                }

                                // One-time migration: any fullscreen app now collapses the
                                // island into the slim top line instead of hiding it, so a
                                // fullscreen window never leaves the user without a notch.
                                if (loaded.ConfigRevision < 3)
                                {
                                    loaded.GameOverlayMasterEnabled = true;
                                    loaded.GameOverlayMode = GameOverlayMode.SlimStrip;
                                    loaded.ConfigRevision = 3;
                                }

                                state.Settings = loaded;
                                int prevRev = loaded.ConfigRevision;
                                // Note: never force-insert PhoneDeck or other modules on startup so
                                // disabled modules stay disabled across restarts.
                                if (loaded.ConfigRevision < 6)
                                    loaded.ConfigRevision = 6;
                                // A config from the first tools build defaulted to
                                // OpenAI, which needs a key. Move that untouched default to
                                // the keyless Free provider once; an explicit key/provider
                                // choice is left alone.
                                if (prevRev < 4)
                                {
                                    if (string.Equals(loaded.AiProvider, "OpenAI", StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(loaded.AiModel, "gpt-4o-mini", StringComparison.OrdinalIgnoreCase) &&
                                        string.IsNullOrWhiteSpace(CredentialStore.Read(FeatureCredentialTargets.AiApiKey("OpenAI"))))
                                    {
                                        loaded.AiProvider = "Free";
                                        loaded.AiBaseUrl = "https://text.pollinations.ai";
                                        loaded.AiModel = "openai";
                                    }
                                }

                                // File Converter is now a radial overlay + Settings feature, not a notch tab.
                                loaded.PanelOrder?.RemoveAll(p => p == PanelId.Files);

                                // One-time migration to customizable notch modules: keep everything up to Mic
                                // enabled by default, and disable modules after Mic by default (user can toggle any).
                                if (prevRev < 5)
                                {
                                    if (loaded.PanelOrder != null)
                                    {
                                        loaded.PanelOrder.RemoveAll(p =>
                                            p == PanelId.Terminal || p == PanelId.GitHub ||
                                            p == PanelId.AiChat || p == PanelId.AiUsage ||
                                            p == PanelId.Discord || p == PanelId.Files ||
                                            p == PanelId.Wallpapers);
                                    }
                                }
                                if (!loaded.MemoryPanelMigrated)
                                {
                                    loaded.PanelOrder ??= new List<PanelId>(AppSettings.DefaultPanelOrder);
                                    if (!loaded.PanelOrder.Contains(PanelId.Memory))
                                        loaded.PanelOrder.Add(PanelId.Memory);
                                    loaded.MemoryPanelMigrated = true;
                                }
                                if (loaded.PanelOrder != null && loaded.PanelOrder.Count > 0 && !loaded.PanelOrder.Contains(state.ActivePanel))
                                {
                                    state.ActivePanel = loaded.PanelOrder[0];
                                }
                                state.SnapThemeBlend(loaded.Theme);
                                state.NotchSpring.Snap(loaded.Shape == IslandShape.Notch ? 100.0f : 0.0f);
                                SyncSettingsToLauncherSlots(state);
                            }
                            loadedSettings = true;
                        }
                    }
                }
            }
            catch { }
            LoadClipboardPins(state);
            LoadReminders(state);
            return loadedSettings;
        }

        private static string _lastPinnedDigest = "";
        private static bool _clipboardPinsLoadFailed;
        private static string _lastReminderDigest = "";

        public static void SyncSettingsToLauncherSlots(GlobalAppState state)
        {
            if (state?.Settings == null) return;
            for (int i = 0; i < 6; ++i)
            {
                state.LauncherSlots[i] ??= new LauncherSlot { Label = "+ Add", TargetPath = "" };
                if (state.Settings.LauncherSlots != null && i < state.Settings.LauncherSlots.Count && state.Settings.LauncherSlots[i] != null)
                {
                    var cfg = state.Settings.LauncherSlots[i];
                    state.LauncherSlots[i].Label = string.IsNullOrEmpty(cfg.Label) ? "+ Add" : cfg.Label;
                    state.LauncherSlots[i].TargetPath = cfg.TargetPath ?? "";
                    state.LauncherSlots[i].IconPath = cfg.IconPath ?? "";
                    state.LauncherSlots[i].BadgeColor = Color.FromArgb(cfg.BadgeColorArgb == 0
                        ? Color.FromArgb(255, 64, 156, 255).ToArgb()
                        : cfg.BadgeColorArgb);
                }
            }
        }

        public static void SyncLauncherSlotsToSettings(GlobalAppState state)
        {
            if (state?.Settings == null) return;
            state.Settings.LauncherSlots ??= new List<LauncherSlotConfig>();
            state.Settings.LauncherSlots.Clear();
            for (int i = 0; i < 6; ++i)
            {
                var slot = state.LauncherSlots[i] ?? new LauncherSlot();
                state.Settings.LauncherSlots.Add(new LauncherSlotConfig
                {
                    Label = slot.Label ?? "+ Add",
                    TargetPath = slot.TargetPath ?? "",
                    IconPath = slot.IconPath ?? "",
                    BadgeColorArgb = slot.BadgeColor.ToArgb()
                });
            }
        }

        public static bool SaveClipboardPinsAtomic(GlobalAppState state)
        {
            try
            {
                string finalPath = GetClipboardPinsPath();
                string tmpPath = finalPath + ".tmp";
                List<ClipboardEntry> pins;
                lock (state.SyncRoot)
                {
                    pins = state.ClipboardHistory.FindAll(e => e != null && (e.IsPinned || e.Category == ClipboardCategory.Snippets));
                }
                // A failed load leaves the in-memory list empty. Writing that over a
                // real pins file would destroy the user's saved pins, so never let an
                // unreadable file be replaced by an empty one.
                if (pins.Count == 0 && _clipboardPinsLoadFailed)
                {
                    LogDiagnostic("clipboard pins save skipped: the previous load failed");
                    return false;
                }

                string json = JsonSerializer.Serialize(pins, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, finalPath, overwrite: true);
                _lastPinnedDigest = ComputePinnedDigest(pins);
                return true;
            }
            catch { return false; }
        }

        public static bool LoadClipboardPins(GlobalAppState state)
        {
            try
            {
                string path = GetClipboardPinsPath();
                if (!File.Exists(path)) { _clipboardPinsLoadFailed = false; return false; }
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) { _clipboardPinsLoadFailed = false; return false; }
                var loaded = JsonSerializer.Deserialize<List<ClipboardEntry>>(json);
                if (loaded == null)
                {
                    _clipboardPinsLoadFailed = true;
                    LogDiagnostic("clipboard pins load failed: the file did not contain a list");
                    return false;
                }
                lock (state.SyncRoot)
                {
                    foreach (var entry in loaded)
                    {
                        if (entry == null) continue;
                        entry.IsCurrent = false;
                        bool exists = state.ClipboardHistory.Exists(x =>
                            x.Id == entry.Id ||
                            (x.Category == entry.Category &&
                             string.Equals(x.Text ?? "", entry.Text ?? "", StringComparison.Ordinal) &&
                             string.Equals(x.ImagePath ?? "", entry.ImagePath ?? "", StringComparison.Ordinal)));
                        if (!exists)
                        {
                            state.ClipboardHistory.Add(entry);
                        }
                        else
                        {
                            var match = state.ClipboardHistory.Find(x =>
                                x.Id == entry.Id ||
                                (x.Category == entry.Category && string.Equals(x.Text ?? "", entry.Text ?? "", StringComparison.Ordinal)));
                            if (match != null && entry.IsPinned) match.IsPinned = true;
                        }
                    }
                    _lastPinnedDigest = ComputePinnedDigest(state.ClipboardHistory.FindAll(e => e != null && (e.IsPinned || e.Category == ClipboardCategory.Snippets)));
                    _clipboardPinsLoadFailed = false;
                }
                return true;
            }
            catch (Exception ex)
            {
                _clipboardPinsLoadFailed = true;
                LogDiagnostic("clipboard pins load failed: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        internal static void LogDiagnostic(string message)
        {
            try
            {
                File.AppendAllText(GetDiagnosticLogPath(),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
            }
            catch { }
        }

        public static bool SaveRemindersAtomic(GlobalAppState state)
        {
            try
            {
                string finalPath = GetRemindersPath();
                string tmpPath = finalPath + ".tmp";
                List<ReminderItem> snapshot;
                long tickNow = GetTickMs();
                long unixNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                lock (state.SyncRoot)
                {
                    snapshot = new List<ReminderItem>(state.Reminders.Count);
                    foreach (var rem in state.Reminders)
                    {
                        if (rem == null) continue;
                        // Keep DueUnixMs synchronized with DueTimestampMs (including UI snoozes)
                        if (rem.DueTimestampMs > 0)
                        {
                            rem.DueUnixMs = unixNow + (rem.DueTimestampMs - tickNow);
                        }
                        else if (rem.DueUnixMs > 0)
                        {
                            rem.DueTimestampMs = tickNow + (rem.DueUnixMs - unixNow);
                        }
                        snapshot.Add(rem);
                    }
                }
                string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, finalPath, overwrite: true);
                _lastReminderDigest = ComputeReminderDigest(snapshot);
                return true;
            }
            catch { return false; }
        }

        public static bool LoadReminders(GlobalAppState state)
        {
            try
            {
                string path = GetRemindersPath();
                if (!File.Exists(path)) return false;
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return false;
                var loaded = JsonSerializer.Deserialize<List<ReminderItem>>(json);
                if (loaded == null) return false;
                long tickNow = GetTickMs();
                long unixNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                lock (state.SyncRoot)
                {
                    foreach (var rem in loaded)
                    {
                        if (rem == null) continue;
                        if (rem.DueUnixMs > 0)
                        {
                            rem.DueTimestampMs = tickNow + (rem.DueUnixMs - unixNow);
                        }
                        int idx = state.Reminders.FindIndex(r => r.Id == rem.Id);
                        if (idx >= 0) state.Reminders[idx] = rem;
                        else state.Reminders.Add(rem);
                    }
                    _lastReminderDigest = ComputeReminderDigest(state.Reminders);
                }
                return true;
            }
            catch { return false; }
        }

        public static void FlushPersistentCollectionsIfChanged(GlobalAppState state)
        {
            if (state == null) return;
            string pinDigest;
            string remDigest;
            lock (state.SyncRoot)
            {
                var pins = state.ClipboardHistory.FindAll(e => e != null && (e.IsPinned || e.Category == ClipboardCategory.Snippets));
                pinDigest = ComputePinnedDigest(pins);
                remDigest = ComputeReminderDigest(state.Reminders);
            }
            if (pinDigest != _lastPinnedDigest) SaveClipboardPinsAtomic(state);
            if (remDigest != _lastReminderDigest) SaveRemindersAtomic(state);
        }

        private static string ComputePinnedDigest(List<ClipboardEntry> pins)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in pins)
            {
                sb.Append(p.Id).Append('|').Append((int)p.Category).Append('|')
                  .Append(p.IsPinned ? '1' : '0').Append('|').Append(p.Text?.Length ?? 0).Append(';');
            }
            return sb.ToString();
        }

        private static string ComputeReminderDigest(List<ReminderItem> rems)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var r in rems)
            {
                if (r == null) continue;
                sb.Append(r.Id).Append('|').Append(r.DueTimestampMs).Append('|')
                  .Append(r.RepeatRule).Append('|').Append(r.Triggered ? '1' : '0')
                  .Append(r.Completed ? '1' : '0').Append(';');
            }
            return sb.ToString();
        }

        private static readonly object SaveGate = new();

        public static bool SaveAtomic(GlobalAppState state)
        {
            // Serialize writers: the UI timer and the updater worker can both
            // save, and they must never share the same settings.json.tmp file.
            lock (SaveGate) return SaveAtomicCore(state);
        }

        private static bool SaveAtomicCore(GlobalAppState state)
        {
            try
            {
                string finalPath = GetConfigFilePath();
                string tmpPath = finalPath + ".tmp";
                string json;
                lock (state.SyncRoot)
                {
                    state.Settings.GlassBlurRadius = Math.Clamp(state.Settings.GlassBlurRadius, 0.0f, 40.0f);
                    state.Settings.CornerRadiusScale = Math.Clamp(state.Settings.CornerRadiusScale, 0.15f, 1.0f);
                    SyncLauncherSlotsToSettings(state);
                    json = JsonSerializer.Serialize(state.Settings, new JsonSerializerOptions { WriteIndented = true });
                }
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, finalPath, overwrite: true);
                SaveClipboardPinsAtomic(state);
                SaveRemindersAtomic(state);
                return true;
            }
            catch
            {
                try
                {
                    string finalPath = GetConfigFilePath();
                    string json = JsonSerializer.Serialize(state.Settings, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(finalPath, json);
                    return true;
                }
                catch { return false; }
            }
        }
    }
}
