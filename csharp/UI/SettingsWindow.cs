using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // OpenPixel Settings - a calm, spacious menu:
    // - Inter typeface (bundled) with a single consistent type scale
    // - Animated navigation pill, hover fades, sliding segmented pills,
    //   springing toggle knobs, eased scrolling and a content fade/slide
    // - Every visible control is wired to real behaviour
    // ========================================================================
    public sealed class SettingsWindow : Form
    {
        private const float UiScaleBase = 1.15f;
        private const float RailWidth = 222.0f;
        private const float ContentLeft = 248.0f;
        private const float TopBarHeight = 38.0f;
        private const float HeaderBottom = 86.0f;
        private const float ViewTop = 94.0f;
        private const float ViewBottomPad = 10.0f;

        // Scales row heights cleanly whenever the user increases Font size (TextScale > 100%)
        private float UiScale => Math.Max(1.0f, Math.Clamp(_state.Settings.TextScale, 0.80f, 1.50f));
        // Russian segmented rows stack the label above the track, so they are taller.
        private float SegH => 40.0f + (UiScale - 1.0f) * 20.0f + (Localization.IsRussian ? 38.0f : 0.0f);
        // Russian descriptions wrap to a second line, so toggle rows are taller.
        private float ToggleRowH => 44.0f + (UiScale - 1.0f) * 28.0f + (Localization.IsRussian ? 12.0f : 0.0f);
        private float SliderH => 32.0f + (UiScale - 1.0f) * 14.0f;
        private const float HairH = 14.0f;

        private readonly GlobalAppState _state;
        private readonly Action _onSettingsChanged;
        private readonly Action _onOpenIslandPreview;
        private readonly Action _onOpenOnboarding;
        private readonly LiquidGlassRenderer _renderer = new();

        private bool _langDropdownOpen = false;
        private RectangleF _langAnchorRect = RectangleF.Empty;
        private bool _versionDropdownOpen = false;
        private RectangleF _versionAnchorRect = RectangleF.Empty;
        private int _versionDropdownStart = 0;
        private long _lastAboutPaintMs = 0;
        private int _aboutReleasesRevision = 0;
        private Bitmap _wheelBitmap;
        private RectangleF _wheelRect = RectangleF.Empty;
        private RectangleF _valBarRect = RectangleF.Empty;
        private bool _draggingWheel = false;
        private bool _draggingValBar = false;
        private RectangleF _lockCanvasRect = RectangleF.Empty;
        private readonly List<(string Id, RectangleF Rect)> _lockCanvasCards = new();
        private string _draggingLockWidgetId = null;
        private float _dragLockOffX = 0.0f;
        private float _dragLockOffY = 0.0f;
        private float _wheelHue = 0.0f;
        private float _wheelSat = 0.0f;
        private float _wheelVal = 1.0f;
        private int _wheelSyncArgb = 0;

        // Every language the app has text for, in display order.
        private static readonly (string Code, string Label)[] LanguageOptions = Localization.LanguageOptions;

        private static string AppVersionString
        {
            get
            {
                Version v = typeof(SettingsWindow).Assembly.GetName().Version;
                return v != null ? v.ToString(4) : AutoUpdater.CurrentVersion + ".0";
            }
        }

        private float _uiScale = UiScaleBase;
        private float LogicalWidth => Width / _uiScale;
        private float LogicalHeight => Height / _uiScale;

        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;
        private float _scrollShown = 0.0f;
        private float _scrollTarget = 0.0f;
        private float _previewTimeSec = 0.0f;
        private float _previewOpenAnim = 1.0f;
        private float _maxScroll = 0.0f;

        private bool _draggingTitlebar = false;
        private int _dragOffX, _dragOffY;
        private long _lastDiscordJoinMs = 0;

        private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 350 };
        private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };
        private long _lastAnimMs;
        private bool _savePending = false;
        private bool _rendering = false;
        private bool _repaintQueued = false;

        // Cached composited window backdrop (glass blur + scrim + sheen + borders)
        // so scrolling and hover animations blit in <0.5ms instead of re-blurring/re-blending the full window.
        private Bitmap _bgCacheBitmap;
        private Rectangle _bgCacheBounds = Rectangle.Empty;
        private SurfaceTheme _bgCacheTheme = (SurfaceTheme)(-1);
        private float _bgCacheBlur = -1.0f;
        private float _bgCacheScale = -1.0f;
        private long _bgCacheMs = 0;

        // Animated state
        private float _navY = 0.0f;
        private float _navTargetY = 0.0f;
        private float _contentFade = 1.0f;
        private float _windowReveal = 1.0f;
        private float _scrollBarFade = 0.0f;
        private bool _searchFocused;
        private long _lastSearchPaintMs;
        private long _lastSearchKeystrokeMs;
        private float _contentOriginY;
        private string _pendingScrollQuery = "";
        private string _pendingScrollFallbackTitle = "";
        private string _highlightLabel = "";
        private long _highlightUntilMs = 0;
        private static readonly RectangleF SearchFieldRect = new(12, 50, RailWidth - 24, 32);
        private readonly Dictionary<string, float> _toggleValue = new();
        private readonly Dictionary<string, float> _toggleTarget = new();
        private readonly Dictionary<string, float> _segValue = new();
        private readonly Dictionary<string, float> _segTarget = new();
        private readonly Dictionary<string, float> _hoverValue = new();
        private readonly Dictionary<string, float> _hoverTarget = new();
        private readonly List<(SettingsCategory Cat, string Label, string Icon)> _visibleCats = new();
        private DesktopWidgetForm _widgetPreviewForm;
        private readonly HashSet<WidgetType> _failedDesktopPreviews = new();
        private string _infoTipText = "";
        private string _lastInfoTipText = "";
        private RectangleF _infoTipAnchor = RectangleF.Empty;
        private readonly List<(RectangleF Rect, string Text)> _infoBadges = new();

        private float MeasureSettingsTitleW(string title, float maxW)
        {
            if (string.IsNullOrEmpty(title)) return 0.0f;
            return Math.Clamp(_renderer.MeasureTextDip(title, 11.2f, bold: true), 12.0f, Math.Max(20.0f, maxW));
        }

        private void DrawInfoBadge(float x, float y, string infoText, ThemeSpec theme)
        {
            if (string.IsNullOrWhiteSpace(infoText)) return;
            var badge = new RectangleF(x, y, 14.0f, 14.0f);
            float cx = badge.X + 7.0f;
            float cy = badge.Y + 7.0f;
            bool hovered = badge.Contains(_mouseX, _mouseY);
            Color ring = hovered
                ? Color.FromArgb(250, 255, 255, 255)
                : (theme.IsLight ? Color.FromArgb(145, 20, 20, 28) : Color.FromArgb(132, 200, 204, 218));
            if (hovered)
            {
                _renderer.FillCircle(cx, cy, 7.0f, Color.FromArgb(46, 255, 255, 255));
                _infoTipText = infoText;
                _infoTipAnchor = badge;
            }
            _renderer.DrawCircle(cx, cy, 6.2f, ring, 1.0f);
            // Sub-pixel centered geometric 'i' (dot + stem) — zero font baseline drift at any DPI!
            _renderer.FillCircle(cx, cy - 2.65f, 0.9f, ring);
            _renderer.DrawLine(cx, cy - 0.5f, cx, cy + 3.2f, ring, 1.25f);
            _infoBadges.Add((badge, infoText));
        }

        private void RenderInfoTooltip()
        {
            if (string.IsNullOrWhiteSpace(_infoTipText) || _infoTipAnchor.IsEmpty) return;
            float tipW = Math.Min(310.0f, LogicalWidth - 40.0f);
            float lineH = 14.5f;
            int estLines = Math.Max(1, (int)MathF.Ceiling(_infoTipText.Length / 44.0f));
            float tipH = Math.Clamp(22.0f + estLines * lineH, 40.0f, 130.0f);
            using (var f = UiFonts.Get(9.0f, false))
            {
                var sz = _renderer.G.MeasureString(_infoTipText, f, (int)(tipW - 22.0f));
                tipH = Math.Clamp(sz.Height + 18.0f, 36.0f, 160.0f);
            }
            float tx = _infoTipAnchor.Right + 8.0f;
            if (tx + tipW > LogicalWidth - 16.0f)
                tx = Math.Max(16.0f, _infoTipAnchor.Left - tipW - 8.0f);
            float ty = Math.Clamp(_infoTipAnchor.Top - 6.0f, 52.0f, LogicalHeight - tipH - 16.0f);
            var box = new RectangleF(tx, ty, tipW, tipH);
            _renderer.FillRoundedRect(box, 10.0f, Color.FromArgb(244, 18, 20, 28));
            _renderer.DrawRoundedRect(box, 10.0f, Color.FromArgb(92, 255, 255, 255), 1.0f);
            _renderer.DrawTextStr(_infoTipText, new RectangleF(tx + 11.0f, ty + 9.0f, tipW - 22.0f, tipH - 16.0f),
                9.0f, false, Color.FromArgb(245, 236, 238, 244), noWrap: false);
        }

        private bool _easySnapExpanded = false;
        private bool _radialConvExpanded = false;
        private bool _streamDeckExpanded = false;
        private bool _forceShowPairingQr = false;

        private float GetDropdownAnim(string key, bool targetOpen)
        {
            return GetToggle($"dd-anim-{key}", targetOpen);
        }

        private void CollapsibleHeader(string title, string key, bool isOpen, float x, ref float y, float w, ThemeSpec theme, Action onToggle)
        {
            var rect = new RectangleF(x, y, w, 34.0f);
            bool hov = rect.Contains(_mouseX, _mouseY);
            Color bg = hov
                ? (theme.IsLight ? Color.FromArgb(24, 12, 12, 18) : Color.FromArgb(30, 255, 255, 255))
                : (theme.IsLight ? Color.FromArgb(12, 12, 12, 18) : Color.FromArgb(14, 255, 255, 255));
            _renderer.FillRoundedRect(rect, 9.0f, bg);
            _renderer.DrawRoundedRect(rect, 9.0f, theme.IsLight ? Color.FromArgb(28, 12, 12, 18) : Color.FromArgb(28, 255, 255, 255), 1.0f);
            _renderer.DrawTextStr(title, new RectangleF(x + 12.0f, y, w - 42.0f, 34.0f), 9.6f, true, theme.TextPrimary, mono: true);
            _renderer.DrawLucideIcon(isOpen ? "chevron-up" : "chevron-down", rect.Right - 18.0f, rect.Y + 17.0f, 13.0f, theme.TextMuted, 1.9f);
            if (ControlVisible(rect))
                _renderer.AddHitRegion($"dd-{key}", rect, onToggle);
            y += 42.0f;
        }

        private static readonly (SettingsCategory Cat, string Label, string Icon)[] Categories =
        {
            (SettingsCategory.General,       "General",         "sliders-horizontal"),
            (SettingsCategory.Appearance,    "Appearance",      "palette"),
            (SettingsCategory.Island,        "Notch & Island",  "island"),
            (SettingsCategory.Panels,        "Notifications",   "bell"),
            (SettingsCategory.Taskbar,       "Taskbar",         "taskbar"),
            (SettingsCategory.Widgets,       "Widgets",         "gauge"),
            (SettingsCategory.Wallpaper,     "Wallpaper",       "image"),
            (SettingsCategory.LockScreen,    "Lock Screen",     "lock"),
            (SettingsCategory.Calls,         "Calls & Stream",  "headphones"),
            (SettingsCategory.Gaming,        "Gaming",          "gamepad"),
            (SettingsCategory.Tools,         "Phone & AI",      "smartphone"),
            (SettingsCategory.Keys,          "Shortcuts",       "command"),
            (SettingsCategory.Accessibility, "Accessibility",   "eye"),
            (SettingsCategory.About,         "About & Configs", "info")
        };

        private readonly record struct SearchSettingItem(
            string Title, string Description, SettingsCategory Cat, string Keywords);

        private static readonly SearchSettingItem[] SearchCatalog =
        {
            // General
            new("Language", "Choose the display language for OpenPixel", SettingsCategory.General, "language locale english spanish french german"),
            new("Run at startup", "Start OpenPixel automatically when signing in to Windows", SettingsCategory.General, "startup boot autostart launch windows login"),
            new("Draw with the processor", "Software rendering fallback if GPU driver causes black box or flicker", SettingsCategory.General, "cpu processor software render black box flicker gpu"),
            new("Easy Snap (Window Zones)", "Drag any window + hold Shift to snap into custom per-monitor zones", SettingsCategory.General, "easy snap window zones tiling shift layout"),
            new("Zone spacing", "Gap in pixels between snapped Easy Snap windows", SettingsCategory.General, "zone spacing gap margin padding easy snap window zones"),

            // Appearance
            new("Shape (Island / Notch)", "Floating island or notch joined to the top edge", SettingsCategory.Appearance, "shape island notch pill style"),
            new("Size & Open size", "Adjust the resting pill size and expanded open notch size", SettingsCategory.Appearance, "size pill open width height scale"),
            new("Idle length & Idle width", "Customize the length and thickness of the slim idle strip (or hide it)", SettingsCategory.Appearance, "idle length width thickness slim line hidden bar"),
            new("Font size", "Scale text across OpenPixel (80% – 140%)", SettingsCategory.Appearance, "font size text scale bigger smaller readability"),
            new("Motion speed", "Fluid, balanced, or battery saver spring animations", SettingsCategory.Appearance, "motion animation speed fluid balanced battery"),
            new("Theme & Surface (Liquid Glass / Acrylic)", "Switch between Liquid Glass, Candy Glass, Acrylic, Pure Black, Soft themes", SettingsCategory.Appearance, "theme surface liquid glass acrylic candy frosted dark light rose lavender peach sakura"),
            new("Glass blur", "Adjust Liquid Glass & Acrylic backdrop blur intensity", SettingsCategory.Appearance, "glass blur radius transparency frosted"),
            new("Accent color & Sync to audio", "Pick a custom accent color or tint UI to match playing music", SettingsCategory.Appearance, "accent color palette sync audio music tint"),
            new("Card background & Corners", "Album colors vs plain surface and corner roundness", SettingsCategory.Appearance, "card background corners radius roundness"),
            new("Music visuals (Progress bar & Visualizer)", "Customize scrub bar animation and closed-pill equaliser style", SettingsCategory.Appearance, "music visuals progress bar wave pixels comet visualizer equalizer"),

            // Notch & Island
            new("Auto-hide notch", "Keep normal pill on desktop and collapse to slim strip over maximized apps", SettingsCategory.Island, "auto hide autohide slim strip collapse idle maximized"),
            new("When the island opens (Last tab / Music)", "Reopen onto the last-viewed tab or always open on Music", SettingsCategory.Island, "reopen last tab music open behavior"),
            new("Edge & Monitor placement", "Choose Top centre / Left / Right edge, target display, or follow cursor", SettingsCategory.Island, "edge monitor display multi monitor follow cursor placement"),
            new("Hover open delay", "How long to hover before the notch expands", SettingsCategory.Island, "hover delay open speed sensitivity"),
            new("Tab scroll speed", "Customize mouse scroll-wheel speed across notch tabs", SettingsCategory.Island, "tab scroll speed wheel sensitivity"),
            new("Show clock when idle", "Toggle the live clock on or off in the resting idle notch", SettingsCategory.Island, "clock time idle resting hide show"),
            new("Show song title in closed island", "Display track name between cover art and equalizer bars", SettingsCategory.Island, "song title track name closed pill"),
            new("Show live lyrics on resting notch", "Display synced Spotify lyrics directly on the resting notch", SettingsCategory.Island, "lyrics spotify resting notch live"),
            new("Screenshot mode & Privacy", "Lock notch open (Ctrl+Alt+P), mockup music, or hide from screenshots/OBS", SettingsCategory.Island, "screenshot privacy hide obs discord lock open mockup"),
            new("Notch modules (Reorder & Toggle)", "Enable, disable, and drag-reorder tabs in the notch", SettingsCategory.Island, "modules tabs reorder drag calendar focus weather stocks notes todo ram storage terminal"),

            // Notifications
            new("Notifications in the island", "Show incoming Windows & phone notifications in the notch", SettingsCategory.Panels, "notifications alerts banner popup toast"),
            new("Clock timestamps in notifications", "Show exact time (14:32) instead of relative time", SettingsCategory.Panels, "timestamps clock time notifications"),
            new("Volume in the island", "Show volume level OSD popup in the top notch", SettingsCategory.Panels, "volume osd sound audio popup"),
            new("Clipboard history", "Keep local history of copied text & verification codes", SettingsCategory.Panels, "clipboard history copy paste otp"),
            new("Excluded notification apps", "Block notifications from specific apps (Discord, Chrome, Slack...)", SettingsCategory.Panels, "exclude block mute apps notifications"),

            // Taskbar
            new("OpenPixel bottom taskbar", "Custom Liquid Glass taskbar with Start, pinned apps, tray overflow & clock", SettingsCategory.Taskbar, "taskbar bottom bar dock tray overflow arrow"),
            new("Auto-hide taskbar when maximized", "Hide custom taskbar behind maximized windows", SettingsCategory.Taskbar, "taskbar auto hide maximized"),
            new("Show on every monitor & Window previews", "Multi-monitor taskbar, per-screen apps, hover previews, Win+1-9 shortcuts", SettingsCategory.Taskbar, "taskbar monitor previews win number shortcut"),

            // Widgets
            new("Desktop widgets", "Day clock, minimal clock, vinyl player, album card, lyrics, calendar, focus, weather, stats, todo, batteries", SettingsCategory.Widgets, "widgets desktop clock vinyl album lyrics calendar focus weather stats todo world clock photos batteries"),
            new("Clock style", "Choose Mond, Sonoma, Flip, Pixel, Stack, or Cyber style for the desktop clock", SettingsCategory.Widgets, "clock style mond sonoma flip pixel stack cyber dot matrix"),
            new("Widget style & color wheel", "Resize desktop widgets and pick global or per-widget colors", SettingsCategory.Widgets, "widget style color wheel hex size outline"),

            // Lock Screen
            new("Sync wallpaper to Windows Lock Screen", "Apply your OpenPixel wallpaper or live wallpaper frame to the real Windows Lock Screen", SettingsCategory.LockScreen, "lock screen wallpaper sync windows"),
            new("Lock Screen widgets", "Add Weather, Date, System Specs, or a custom note in Liquid Glass to your real Windows Lock Screen", SettingsCategory.LockScreen, "lock screen widgets weather date stats note position corner"),
            new("Welcome message on boot & unlock", "Show a clean Good Morning / Good Afternoon message in the top notch on startup or unlock", SettingsCategory.LockScreen, "welcome greeting boot morning afternoon evening unlock notch"),

            // Wallpaper
            new("Desktop wallpaper picker", "Carousel picker for images & videos with per-monitor screen selector", SettingsCategory.Wallpaper, "wallpaper picker folder carousel monitor screen per screen"),
            new("Play a live video wallpaper", "Hardware-accelerated looping MP4/MOV/MKV/WebM wallpaper across all monitors", SettingsCategory.Wallpaper, "live video wallpaper mp4 mkv mov webm openplayer multi monitor"),
            new("Pause wallpaper under maximized windows", "Automatically pause live video when covered by a maximized window or game", SettingsCategory.Wallpaper, "pause video wallpaper covered maximized battery cpu gpu"),
            new("Wallpaper colors (Hue, Saturation, Brightness, Contrast)", "Live color grading sliders for your video wallpaper", SettingsCategory.Wallpaper, "hue saturation brightness contrast color grading wallpaper"),

            // Calls
            new("Global mic mute notice & voice waveform", "Ctrl+Alt+M mute banner and curved voice wave bar along the notch", SettingsCategory.Calls, "microphone mic mute voice waveform discord call"),

            // Streaming
            new("Stream chat drawer & OBS recording pill", "Movable Twitch/YouTube chat overlay and live OBS recording timer", SettingsCategory.Streaming, "stream twitch youtube chat obs recording"),

            // Gaming
            new("Fullscreen game overlay & FPS strip", "Show compact telemetry/FPS strip or hide OpenPixel completely in games", SettingsCategory.Gaming, "gaming fps overlay fullscreen strip"),

            // AI Agents
            new("Coding agent monitor (AI tokens)", "Track Claude Code, Codex, and Antigravity live & all-time token usage", SettingsCategory.AiAgents, "ai agents claude codex antigravity tokens usage tracker"),

            // Phone & Tools
            new("PC Deck & Phone App (Android & iOS)", "Wireless Wi-Fi remote, QR pairing for Android APK & iOS Web App, OTP sync", SettingsCategory.Tools, "phone deck android ios iphone qr pair wifi otp sms"),
            new("Stream Deck keys (Phone Apps)", "Configure 6 quick-launch app slots for your phone remote", SettingsCategory.Tools, "stream deck launcher keys phone apps"),
            new("Second Screen (phone as extra display)", "Show this PC's screen on the paired phone and control the mouse and keyboard over Wi-Fi", SettingsCategory.Tools, "second screen monitor display phone extra display remote touch"),
            new("Radial File Converter", "GTA-style radial wheel to convert images, audio, and video files", SettingsCategory.Tools, "radial file converter png jpg webp mp3 mp4"),

            // Shortcuts
            new("Quick Start launcher (Alt + Space)", "Raycast-style Rust command palette for apps, math, units & clipboard", SettingsCategory.Keys, "quick start raycast launcher alt space calculator"),
            new("Global shortcuts", "Customize keyboard hotkeys for OpenPixel actions", SettingsCategory.Keys, "shortcuts hotkeys keybindings keyboard"),

            // Accessibility
            new("Higher contrast & Reduce motion", "Stronger borders, snap transitions without spring bounce, notice duration", SettingsCategory.Accessibility, "accessibility contrast reduce motion notice duration"),

            // About
            new("Version, Updates & Rollback", "Install the latest version, roll back, or pick any older release. Export diagnostics, rerun setup, join Discord.", SettingsCategory.About, "about version update rollback downgrade older release history diagnostics onboarding discord github star"),

            // Configs
            new("Share your look, or load a look from a friend", "A config is one short line. Send it in a chat, paste it here, and the island looks the same.", SettingsCategory.Configs, "configs config profile profiles share export import paste copy look theme template"),
            new("Profiles", "Each saved look has a name. Use one to switch the whole look at once.", SettingsCategory.Configs, "profiles use delete rename name saved")
        };

        private static string CategoryLabelFor(SettingsCategory cat)
        {
            var found = Array.Find(Categories, c => c.Cat == cat);
            return string.IsNullOrEmpty(found.Label) ? cat.ToString() : found.Label;
        }

        // Built once: the search filter asks for every category on every frame, and
        // the old version built fifteen strings per frame for the same answer.
        private static readonly Dictionary<SettingsCategory, string> _searchKeywordsCache = new();

        private static string SearchKeywordsFor(SettingsCategory cat)
        {
            if (_searchKeywordsCache.TryGetValue(cat, out string cached)) return cached;
            var sb = new System.Text.StringBuilder();
            foreach (var item in SearchCatalog)
            {
                if (item.Cat == cat)
                {
                    sb.Append(item.Title).Append(' ').Append(item.Description).Append(' ').Append(item.Keywords).Append(' ');
                }
            }
            cached = sb.ToString();
            _searchKeywordsCache[cat] = cached;
            return cached;
        }

        private static readonly Color[] AccentChoices =
        {
            Color.FromArgb(255, 88, 166, 255), Color.FromArgb(255, 156, 113, 255),
            Color.FromArgb(255, 255, 105, 180), Color.FromArgb(255, 255, 159, 67),
            Color.FromArgb(255, 48, 209, 88), Color.FromArgb(255, 245, 245, 247)
        };

        public SettingsWindow(GlobalAppState state, Action onSettingsChanged, Action onOpenIslandPreview = null, Action onOpenOnboarding = null)
        {
            _state = state;
            _onSettingsChanged = onSettingsChanged;
            _onOpenIslandPreview = onOpenIslandPreview;
            _onOpenOnboarding = onOpenOnboarding;
            Text = $"OpenPixel {AutoUpdater.CurrentVersion} Settings";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            try { Icon = BrandLogo.WindowIcon() ?? System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? ""); } catch { }
            TopMost = false;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            _saveTimer.Tick += (_, _) => FlushPendingSave();
            _animTimer.Tick += (_, _) => StepAnimations();

            Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1366, 768);
            float dpi = 1.0f;
            try
            {
                using var probe = Graphics.FromHwnd(IntPtr.Zero);
                dpi = Math.Clamp(probe.DpiX / 96.0f, 1.0f, 2.5f);
            }
            catch { }
            _uiScale = Math.Min(UiScaleBase * dpi, 4.0f);

            int w = Math.Min(Math.Max((int)(860 * dpi), 680), (int)(work.Width * 0.90f));
            int h = Math.Min(Math.Max((int)(620 * dpi), 500), (int)(work.Height * 0.88f));
            Bounds = new Rectangle(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                return cp;
            }
        }

        private bool _swallowing = false;
        private Rectangle _normalBounds = Rectangle.Empty;
        private readonly List<(PanelId Pid, RectangleF GripRect, RectangleF RowRect, int OrderPos, string Name, string Sub)> _moduleDragSlots = new();
        private PanelId? _dragModulePid;
        private float _dragModuleOffsetY;
        private float _dragModuleCurY;
        private float _dragModuleTargetY;
        private string _dragModuleName = "";
        private string _dragModuleSub = "";

        public void DismissWithSwallow()
        {
            FlushPendingSave();
            _langDropdownOpen = false;
            _versionDropdownOpen = false;
            _draggingTitlebar = false;
            _draggingWheel = false;
            _draggingValBar = false;
            _dragModulePid = null;
            Cursor = Cursors.Default;
            _renderer.ClearActiveDrag();
            if (Capture) Capture = false;
            if (!Visible) return;
            if (!_swallowing && Width >= 600 && Height >= 400) _normalBounds = Bounds;
            if (_state.Settings.ReduceMotion)
            {
                _swallowing = false;
                Hide();
                return;
            }
            _swallowing = true;
            _lastAnimMs = Environment.TickCount64;
            if (!_animTimer.Enabled) _animTimer.Start();
        }

        public void ToggleVisibility()
        {
            if (Visible && !_swallowing) DismissWithSwallow();
            else
            {
                _swallowing = false;
                _draggingTitlebar = false;
                _draggingWheel = false;
                _draggingValBar = false;
                _dragModulePid = null;
                Cursor = Cursors.Default;
                _renderer.ClearActiveDrag();
                if (!_normalBounds.IsEmpty && _normalBounds.Width >= 600 && _normalBounds.Height >= 400)
                    Bounds = _normalBounds;
                else if (Width >= 600 && Height >= 400)
                    _normalBounds = Bounds;

                if (_state.Settings.ReduceMotion)
                {
                    _windowReveal = 1.0f;
                    _contentFade = 1.0f;
                }
                else
                {
                    // No fade-in and no slide: the window and its glass are complete
                    // on the first frame. Only the close still fades out.
                    _windowReveal = 1.0f;
                    _contentFade = 0.0f;
                }
                _bgCacheBounds = Rectangle.Empty;
                _lastAnimMs = Environment.TickCount64;
                Show();
                Activate();
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderNow();
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            _draggingTitlebar = false;
            _draggingWheel = false;
            _draggingValBar = false;
            if (_dragModulePid.HasValue)
            {
                _dragModulePid = null;
                Cursor = Cursors.Default;
                RequestRender();
            }
            _renderer.ClearActiveDrag();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            bool needRepaint = _searchFocused || _langDropdownOpen || _versionDropdownOpen;
            _searchFocused = false;
            _langDropdownOpen = false;
            _versionDropdownOpen = false;
            _draggingTitlebar = false;
            _draggingWheel = false;
            _draggingValBar = false;
            _renderer.ClearActiveDrag();
            if (Capture) Capture = false;
            _mouseX = -1000.0f;
            _mouseY = -1000.0f;
            if (needRepaint) RequestRender();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) _searchFocused = false;
            if (Visible)
            {
                _lastAnimMs = 0;
                _animTimer.Start();
                RenderNow();
            }
            else
            {
                _animTimer.Stop();
                FlushPendingSave();
                _bgCacheBitmap?.Dispose();
                _bgCacheBitmap = null;
                _renderer.TrimIdleMemory();
                MemoryTrimmer.RequestTrim();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                DismissWithSwallow();
                return;
            }
            base.OnFormClosing(e);
        }

        private int _recordingShortcutIdx = -1;

        private string GetShortcutValue(int idx) => idx switch
        {
            0 => _state.Settings.HotkeyOpenIsland,
            1 => _state.Settings.HotkeyPlayPause,
            2 => _state.Settings.HotkeyMuteMic,
            3 => _state.Settings.HotkeyHideIsland,
            4 => _state.Settings.HotkeyScreenshot,
            5 => _state.Settings.HotkeyColorPicker,
            6 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickStart) ? "Alt+Space" : _state.Settings.HotkeyQuickStart,
            7 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickLaunch1) ? "Ctrl+Alt+1" : _state.Settings.HotkeyQuickLaunch1,
            8 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickLaunch2) ? "Ctrl+Alt+2" : _state.Settings.HotkeyQuickLaunch2,
            9 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickLaunch3) ? "Ctrl+Alt+3" : _state.Settings.HotkeyQuickLaunch3,
            10 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickLaunch4) ? "Ctrl+Alt+4" : _state.Settings.HotkeyQuickLaunch4,
            11 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickLaunch5) ? "Ctrl+Alt+5" : _state.Settings.HotkeyQuickLaunch5,
            12 => string.IsNullOrWhiteSpace(_state.Settings.HotkeyQuickLaunch6) ? "Ctrl+Alt+6" : _state.Settings.HotkeyQuickLaunch6,
            _ => "Ctrl+Alt+N"
        };

        private void SetShortcutValue(int idx, string val)
        {
            switch (idx)
            {
                case 0: _state.Settings.HotkeyOpenIsland = val; break;
                case 1: _state.Settings.HotkeyPlayPause = val; break;
                case 2: _state.Settings.HotkeyMuteMic = val; break;
                case 3: _state.Settings.HotkeyHideIsland = val; break;
                case 4: _state.Settings.HotkeyScreenshot = val; break;
                case 5: _state.Settings.HotkeyColorPicker = val; break;
                case 6: _state.Settings.HotkeyQuickStart = val; break;
                case 7: _state.Settings.HotkeyQuickLaunch1 = val; break;
                case 8: _state.Settings.HotkeyQuickLaunch2 = val; break;
                case 9: _state.Settings.HotkeyQuickLaunch3 = val; break;
                case 10: _state.Settings.HotkeyQuickLaunch4 = val; break;
                case 11: _state.Settings.HotkeyQuickLaunch5 = val; break;
                case 12: _state.Settings.HotkeyQuickLaunch6 = val; break;
            }
            ConfigManager.SaveAtomic(_state);
            NotifyChanged();
            IslandMainForm.ReRegisterGlobalHotkeys();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            // A Configs text field takes the keys while it has focus.
            if (_cfgFocus != 0 && _state.ActiveSettingsCat == SettingsCategory.Configs)
            {
                if (e.Control && e.KeyCode == Keys.V)
                {
                    try
                    {
                        if (Clipboard.ContainsText())
                        {
                            string clip = Clipboard.GetText() ?? "";
                            if (_cfgFocus == 1) _cfgName = (clip.Length > 28 ? clip.Substring(0, 28) : clip).TrimStart();
                            else if (_cfgFocus == 2) _cfgPaste = clip.Length > Configs.MaxTextLength ? clip.Substring(0, Configs.MaxTextLength) : clip;
                            else if (_cfgFocus == 3) _cfgRenameText = (clip.Length > 28 ? clip.Substring(0, 28) : clip).TrimStart();
                            RequestRender();
                        }
                    }
                    catch { }
                    e.Handled = true;
                    return;
                }
                if (e.KeyCode == Keys.Back)
                {
                    if (_cfgFocus == 1 && _cfgName.Length > 0) _cfgName = _cfgName.Substring(0, _cfgName.Length - 1);
                    else if (_cfgFocus == 2 && _cfgPaste.Length > 0) _cfgPaste = _cfgPaste.Substring(0, _cfgPaste.Length - 1);
                    else if (_cfgFocus == 3 && _cfgRenameText.Length > 0) _cfgRenameText = _cfgRenameText.Substring(0, _cfgRenameText.Length - 1);
                    RequestRender();
                    e.Handled = true;
                    return;
                }
                if (e.KeyCode == Keys.Enter)
                {
                    if (_cfgFocus == 3) CommitRename();
                    else if (_cfgFocus == 2) AddProfileFromFields();
                    else { _cfgFocus = 0; RequestRender(); }
                    e.Handled = true;
                    return;
                }
                if (e.KeyCode == Keys.Escape)
                {
                    _cfgFocus = 0;
                    _cfgRenameIdx = -1;
                    RequestRender();
                    e.Handled = true;
                    return;
                }
            }
            if (_recordingShortcutIdx >= 0)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    _recordingShortcutIdx = -1;
                    RequestRender();
                    e.Handled = true;
                    return;
                }
                if (e.KeyCode == Keys.ControlKey || e.KeyCode == Keys.Menu || e.KeyCode == Keys.ShiftKey ||
                    e.KeyCode == Keys.LControlKey || e.KeyCode == Keys.RControlKey ||
                    e.KeyCode == Keys.LShiftKey || e.KeyCode == Keys.RShiftKey ||
                    e.KeyCode == Keys.LMenu || e.KeyCode == Keys.RMenu ||
                    e.KeyCode == Keys.LWin || e.KeyCode == Keys.RWin)
                {
                    e.Handled = true;
                    return;
                }
                var parts = new List<string>();
                if (e.Control) parts.Add("Ctrl");
                if (e.Alt) parts.Add("Alt");
                if (e.Shift) parts.Add("Shift");
                string keyName = (e.KeyCode >= Keys.D0 && e.KeyCode <= Keys.D9)
                    ? ((char)('0' + (e.KeyCode - Keys.D0))).ToString()
                    : e.KeyCode.ToString();
                parts.Add(keyName);
                string combo = string.Join("+", parts);
                int idx = _recordingShortcutIdx;
                _recordingShortcutIdx = -1;
                SetShortcutValue(idx, combo);
                RequestRender();
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Escape)
            {
                if (!string.IsNullOrEmpty(_state.SettingsSearchQuery))
                {
                    _state.SettingsSearchQuery = "";
                    _searchFocused = false;
                    _lastAnimMs = Environment.TickCount64;
                    if (!_animTimer.Enabled) _animTimer.Start();
                    RequestRender();
                }
                else
                {
                    _searchFocused = false;
                    DismissWithSwallow();
                }
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Back && !string.IsNullOrEmpty(_state.SettingsSearchQuery))
            {
                _searchFocused = true;
                _lastSearchKeystrokeMs = Environment.TickCount64;
                _lastAnimMs = _lastSearchKeystrokeMs;
                if (!_animTimer.Enabled) _animTimer.Start();
                _state.SettingsSearchQuery = _state.SettingsSearchQuery.Substring(0, _state.SettingsSearchQuery.Length - 1);
                _scrollTarget = 0.0f;
                _scrollShown = 0.0f;
                RequestRender();
                e.Handled = true;
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (char.IsControl(e.KeyChar)) return;
            if (_cfgFocus != 0 && _state.ActiveSettingsCat == SettingsCategory.Configs)
            {
                if (_cfgFocus == 1 && _cfgName.Length < 28) _cfgName += e.KeyChar;
                else if (_cfgFocus == 2 && _cfgPaste.Length < Configs.MaxTextLength) _cfgPaste += e.KeyChar;
                else if (_cfgFocus == 3 && _cfgRenameText.Length < 28) _cfgRenameText += e.KeyChar;
                RequestRender();
                e.Handled = true;
                return;
            }
            if (_state.SettingsSearchQuery.Length >= 24) return;
            // Typing anywhere in Settings goes to search. Showing the focused pulse
            // makes that keyboard capture obvious instead of silently filtering.
            _searchFocused = true;
            _lastSearchPaintMs = 0;
            _lastSearchKeystrokeMs = Environment.TickCount64;
            _lastAnimMs = _lastSearchKeystrokeMs;
            if (!_animTimer.Enabled) _animTimer.Start();
            _state.SettingsSearchQuery += e.KeyChar;
            _scrollTarget = 0.0f;
            _scrollShown = 0.0f;
            RequestRender();
            e.Handled = true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_versionDropdownOpen && _state.ActiveSettingsCat == SettingsCategory.About)
            {
                _versionDropdownStart += e.Delta > 0 ? -1 : 1;
                int maxStart = Math.Max(0, AutoUpdater.Releases.Count - 8);
                _versionDropdownStart = Math.Clamp(_versionDropdownStart, 0, maxStart);
                RequestRender();
                return;
            }
            float delta = -(e.Delta / 120.0f) * 72.0f;
            if (_state.Settings.ReverseScrolling) delta = -delta;
            _scrollTarget = Math.Clamp(_scrollTarget + delta, 0.0f, Math.Max(0.0f, _maxScroll));
            if (!_animTimer.Enabled)
            {
                _lastAnimMs = Environment.TickCount64;
                _animTimer.Start();
            }
        }

        private void NotifyChanged()
        {
            _savePending = true;
            _saveTimer.Stop();
            _saveTimer.Start();
            _onSettingsChanged?.Invoke();
            RequestRender();
        }

        private void FlushPendingSave()
        {
            _saveTimer.Stop();
            if (!_savePending) return;
            _savePending = false;
            ConfigManager.SaveAtomic(_state);
        }

        private bool _repaintScheduled;

        // Toggles used to paint the whole panel synchronously, so every click paid
        // for a full Liquid Glass capture. Coalesce bursts of changes into one
        // paint on the next message loop turn instead.
        private void RequestRender()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;
            if (_rendering) { _repaintQueued = true; return; }
            if (_repaintScheduled) return;
            _repaintScheduled = true;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    _repaintScheduled = false;
                    if (!IsDisposed && Visible) RenderNow();
                }));
            }
            catch
            {
                _repaintScheduled = false;
            }
        }

        private void ScheduleRepaint()
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke(new Action(() => { if (!IsDisposed) RenderNow(); }));
            }
            catch { }
        }

        // ---- --perf-test counters -------------------------------------------
        // Frame cost of this window, so the benchmark reports a measured number
        // instead of an opinion. Incrementing two longs per frame costs nothing.
        public static int PerfFrames;
        public static double PerfFrameMs;
        public static double PerfFrameMaxMs;
        public static int PerfDragFrames;
        // Bounds.Top of the backdrop the last frame actually sampled.
        public static int PerfFrameTop;
        public static bool PerfMeasuring;
        // Did the very first presented frame already show the blurred desktop?
        public static bool PerfFirstFrameGlass;
        public static int PerfFramesWithGlass;

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (_rendering) { _repaintQueued = true; return; }
            _rendering = true;
            long perfStart = PerfMeasuring ? Stopwatch.GetTimestamp() : 0;
            try { RenderFrame(); }
            catch { /* A failed GDI+ frame must never take down the app. */ }
            finally
            {
                _rendering = false;
                if (perfStart != 0)
                {
                    double ms = Stopwatch.GetElapsedTime(perfStart).TotalMilliseconds;
                    ++PerfFrames;
                    PerfFrameMs += ms;
                    if (ms > PerfFrameMaxMs) PerfFrameMaxMs = ms;
                }
                if (_repaintQueued)
                {
                    _repaintQueued = false;
                    ScheduleRepaint();
                }
            }
        }

        private long _lastDragPaintMs;

        // Title drag moved the window. This used to do nothing, so the glass kept
        // the backdrop of the old position until the mouse came up. Repaint at
        // 30 fps while dragging: the glass then tracks the window in real time.
        private void OnTitleDragMoved()
        {
            long now = Environment.TickCount64;
            if (now - _lastDragPaintMs < 33) return;
            _lastDragPaintMs = now;
            RenderNow();
        }

        // --perf-test hook: move the window exactly the way a title drag does,
        // then let the production drag path decide when to repaint.
        public void TestDragStep(int dx, int dy)
        {
            _draggingTitlebar = true;
            Location = new Point(Left + dx, Top + dy);
            OnTitleDragMoved();
        }

        // Dev harness: the pixels of the last presented frame, for the before/after
        // image compare of the Settings window.
        public bool SaveFramePng(string path) => _renderer.SaveSurfacePng(path);

        internal float TestUiScale => _uiScale;
        internal string TestQuery => _state.SettingsSearchQuery ?? "";
        internal float TestMaxScroll => _maxScroll;

        // Dev harness: jump the page to a scroll offset without a mouse wheel.
        public void TestScrollTo(float y)
        {
            _scrollTarget = y;
            _scrollShown = y;
        }

        // Dev harness: press a drawn control the same way a mouse click does, so the
        // click path itself is tested and not only the method behind it.
        public bool TestClickHit(string id)
        {
            IReadOnlyList<HitRegion> regions = _renderer.HitRegions;
            for (int i = regions.Count - 1; i >= 0; --i)
            {
                HitRegion region = regions[i];
                if (region == null || !string.Equals(region.Id, id, StringComparison.Ordinal)) continue;
                try { region.OnClick?.Invoke(); } catch { return false; }
                return true;
            }
            return false;
        }

        // Dev harness: put text in the Configs name field as if it had been typed.
        public void TestSetConfigName(string name) => _cfgName = name ?? "";

        public void TestDragEnd()
        {
            _draggingTitlebar = false;
            _bgCacheBounds = Rectangle.Empty;
            RequestRender();
        }

        // --------------------------------------------------------------------
        // Animation clock
        // --------------------------------------------------------------------
        private static float Approach(float value, float target, float dt, float rate)
            => value + (target - value) * (1.0f - MathF.Exp(-rate * dt));

        private static bool EaseMap(Dictionary<string, float> values, Dictionary<string, float> targets, float dt, float rate)
        {
            bool moved = false;
            foreach (var pair in targets)
            {
                if (!values.TryGetValue(pair.Key, out float current)) current = pair.Value;
                float target = pair.Value;
                float next = current + (target - current) * Math.Min(1.0f, dt * rate);
                if (MathF.Abs(next - target) < 0.004f)
                {
                    next = target;
                    moved |= MathF.Abs(current - target) > 0.0001f;
                }
                else moved = true;
                values[pair.Key] = next;
            }
            return moved;
        }

        private void StepAnimations()
        {
            if (!Visible)
            {
                _animTimer.Stop();
                return;
            }

            long now = Environment.TickCount64;
            float dt = _lastAnimMs > 0 ? Math.Clamp((now - _lastAnimMs) / 1000.0f, 0.001f, 0.08f) : 0.016f;
            _lastAnimMs = now;

            bool moved = false;

            float nav = Approach(_navY, _navTargetY, dt, 11.5f);
            if (MathF.Abs(nav - _navTargetY) > 0.15f) moved = true; else nav = _navTargetY;
            _navY = nav;

            float revealTarget = _swallowing ? 0.0f : 1.0f;
            float revealRate = _swallowing ? 14.5f : 9.5f;
            float reveal = Approach(_windowReveal, revealTarget, dt, revealRate);
            if (MathF.Abs(reveal - revealTarget) > 0.012f) moved = true;
            else reveal = revealTarget;
            _windowReveal = reveal;


            if (_swallowing && _windowReveal <= 0.015f)
            {
                _swallowing = false;
                if (!_normalBounds.IsEmpty) Bounds = _normalBounds;
                Hide();
                return;
            }

            if (_contentFade < 1.0f)
            {
                _contentFade = Math.Min(1.0f, _contentFade + dt * 3.8f);
                moved = true;
            }

            if (_dragModulePid.HasValue)
            {
                float nextDragY = Approach(_dragModuleCurY, _dragModuleTargetY, dt, 18.0f);
                if (MathF.Abs(nextDragY - _dragModuleTargetY) > 0.2f) moved = true;
                else nextDragY = _dragModuleTargetY;
                _dragModuleCurY = nextDragY;
            }

            float scroll = Approach(_scrollShown, _scrollTarget, dt, 13.0f);
            if (MathF.Abs(scroll - _scrollTarget) > 0.15f) moved = true; else scroll = _scrollTarget;
            _scrollShown = scroll;

            float barFadeTarget = _maxScroll > 1.0f && _scrollShown > 0.5f ? 1.0f : 0.35f;
            _scrollBarFade = Approach(_scrollBarFade, barFadeTarget, dt, 9.0f);

            moved |= EaseMap(_toggleValue, _toggleTarget, dt, 11.5f);
            moved |= EaseMap(_segValue, _segTarget, dt, 12.5f);
            moved |= EaseMap(_hoverValue, _hoverTarget, dt, 12.0f);
            if (_highlightUntilMs > Environment.TickCount64) moved = true;

            // Browser-style caret blink (~530ms cycle) without excessive repaints
            if (_searchFocused && now - _lastSearchPaintMs >= 260)
            {
                _lastSearchPaintMs = now;
                moved = true;
            }

            if (_state.ActiveSettingsCat == SettingsCategory.Appearance)
            {
                float openTarget = _previewResting ? 0.0f : 1.0f;
                float nextOpen = Approach(_previewOpenAnim, openTarget, dt, _state.Settings.ReduceMotion ? 40.0f : 14.0f);
                if (MathF.Abs(nextOpen - openTarget) > 0.004f) moved = true; else nextOpen = openTarget;
                _previewOpenAnim = nextOpen;

                if (!_state.Settings.ReduceMotion)
                {
                    _previewTimeSec += dt;
                    if (_previewPlaying && !_state.Media.HasSession)
                    {
                        _previewProgress += dt * 0.018f;
                        if (_previewProgress > 1.0f) _previewProgress = 0.0f;
                    }
                    // The preview only earns frames while it is moving and being looked
                    // at: 30 fps, not 50, and none at all while the pointer is away.
                    bool previewMoving = (_state.Media.HasSession && _state.Media.IsPlaying) ||
                                         (_previewPlaying && !_state.Media.HasSession);
                    bool pointerOverWindow = _mouseX > -1.0f && _mouseY > -1.0f &&
                                             _mouseX <= LogicalWidth && _mouseY <= LogicalHeight;
                    if (previewMoving && pointerOverWindow && now - _lastHoverPaintMs >= 33)
                    {
                        _lastHoverPaintMs = now;
                        moved = true;
                    }
                }
            }

            // The About pane shows live download progress and the release list.
            bool aboutLive = _state.ActiveSettingsCat == SettingsCategory.About &&
                (AutoUpdater.IsBusy || AutoUpdater.Releases.Count == 0 ||
                 AutoUpdater.ReleasesRevision != _aboutReleasesRevision);
            if (aboutLive && now - _lastAboutPaintMs >= 250)
            {
                _lastAboutPaintMs = now;
                moved = true;
            }

            // A focused Configs field blinks its caret, so it needs frames.
            if (_cfgFocus != 0 && _state.ActiveSettingsCat == SettingsCategory.Configs && now - _lastSearchPaintMs >= 260)
            {
                _lastSearchPaintMs = now;
                moved = true;
            }

            if (moved) RenderNow();
            else if (_state.ActiveSettingsCat != SettingsCategory.Appearance && !_searchFocused && _cfgFocus == 0)
                _animTimer.Stop();
        }

        private float GetToggle(string key, bool value)
        {
            float target = value ? 1.0f : 0.0f;
            if (!_toggleTarget.ContainsKey(key)) { _toggleTarget[key] = target; _toggleValue[key] = target; }
            return _toggleValue.TryGetValue(key, out float v) ? v : target;
        }

        private float GetSeg(string key, int index)
        {
            if (!_segTarget.ContainsKey(key)) { _segTarget[key] = index; _segValue[key] = index; }
            return _segValue.TryGetValue(key, out float v) ? v : index;
        }

        private float GetHover(string key, bool hovered)
        {
            _hoverTarget[key] = hovered ? 1.0f : 0.0f;
            if (!_hoverValue.ContainsKey(key)) _hoverValue[key] = 0.0f;
            return _hoverValue[key];
        }

        private static Color Mix(Color a, Color b, float t)
        {
            t = Math.Clamp(t, 0.0f, 1.0f);
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        private static ThemeSpec FadedSurface(ThemeSpec theme, float alpha)
        {
            if (alpha >= 0.999f) return theme;
            var bg = new ThemeSpec
            {
                Name = theme.Name,
                Fill = theme.Fill,
                Edge = theme.Fill,
                Accent = theme.Fill,
                TextPrimary = theme.Fill,
                TextMuted = theme.Fill,
                TextFaint = theme.Fill,
                DefaultBar = theme.DefaultBar,
                IsGlass = theme.IsGlass,
                IsLight = theme.IsLight
            };
            return ThemeSpec.Lerp(bg, theme, alpha);
        }

        private static ThemeSpec SettingsSurfaceTheme(ThemeSpec theme)
        {
            if (!theme.IsGlass) return theme;
            return new ThemeSpec
            {
                Name = theme.Name,
                Fill = Color.FromArgb(242, theme.Fill.R, theme.Fill.G, theme.Fill.B),
                Edge = theme.Edge,
                Accent = theme.Accent,
                TextPrimary = theme.TextPrimary,
                TextMuted = theme.TextMuted,
                TextFaint = theme.TextFaint,
                DefaultBar = theme.DefaultBar,
                IsGlass = theme.IsGlass,
                IsLight = theme.IsLight
            };
        }

        // --------------------------------------------------------------------
        // Frame
        // --------------------------------------------------------------------
        private void RenderFrame()
        {
            lock (_state.SyncRoot)
            {
                if (!_renderer.BeginLayeredFrame(Width, Height, _uiScale)) return;
                _renderer.ClearHitRegions();

                float LW = LogicalWidth;
                float LH = LogicalHeight;
                var s = _state.Settings;
                ThemeSpec islandTheme = _state.CurrentTheme;
                ThemeSpec theme = SettingsSurfaceTheme(islandTheme);

                Color cardBg = theme.IsLight ? Color.FromArgb(14, 12, 12, 14) : Color.FromArgb(17, 255, 255, 255);
                Color cardBg2 = theme.IsLight ? Color.FromArgb(9, 12, 12, 14) : Color.FromArgb(10, 255, 255, 255);
                Color hairline = theme.IsLight ? Color.FromArgb(26, 12, 12, 14) : Color.FromArgb(24, 255, 255, 255);

                _scrollShown = Math.Clamp(_scrollShown, 0.0f, Math.Max(0.0f, _maxScroll));
                _infoTipText = "";
                _infoTipAnchor = RectangleF.Empty;
                _infoBadges.Clear();

                // Window frame adopting the active global theme (Pure black, Pure white, Candy glass tint, Rosé/Lavender/Peach/Sakura, etc.)
                var frame = new RectangleF(0.5f, 0.5f, LW - 1.0f, LH - 1.0f);
                Color winFill = s.Theme switch
                {
                    SurfaceTheme.PureBlack => Color.FromArgb(255, 0, 0, 0),
                    SurfaceTheme.PureWhite => Color.FromArgb(255, 246, 246, 244),
                    SurfaceTheme.Graphite => Color.FromArgb(255, 24, 24, 26),
                    SurfaceTheme.CandyGlass => Color.FromArgb(255, 28, 13, 25),
                    SurfaceTheme.Rose => Color.FromArgb(255, 28, 15, 20),
                    SurfaceTheme.Lavender => Color.FromArgb(255, 20, 17, 30),
                    SurfaceTheme.Peach => Color.FromArgb(255, 30, 19, 14),
                    SurfaceTheme.Sakura => Color.FromArgb(255, 31, 16, 23),
                    _ => Color.FromArgb(255, 11, 11, 12)
                };
                Color railDivider = theme.IsLight ? Color.FromArgb(255, 224, 224, 226) : Color.FromArgb(32, 255, 255, 255);
                Color outerEdge = s.Theme == SurfaceTheme.CandyGlass
                    ? Color.FromArgb(145, 255, 158, 207)
                    : (theme.IsLight ? Color.FromArgb(255, 210, 210, 214) : Color.FromArgb(255, 34, 34, 38));
                bool animatingWindow = _swallowing || _windowReveal < 0.99f || _dragModulePid.HasValue;
                // The glass belongs on the very first frame. Waiting for the reveal
                // animation to end is what made it appear late, on its own.
                bool useBlurBg = s.Theme == SurfaceTheme.LiquidGlass || s.Theme == SurfaceTheme.CandyGlass || s.Theme == SurfaceTheme.Acrylic;
                bool activelyScrolling = MathF.Abs(_scrollShown - _scrollTarget) > 0.4f || _draggingTitlebar || _draggingWheel || _draggingValBar || animatingWindow;
                float effectiveBlur = MathF.Max(16.0f, s.GlassBlurRadius);
                long bgNow = Environment.TickCount64;
                bool bgCacheValid = _bgCacheBitmap != null &&
                                    _bgCacheBitmap.Width == Width &&
                                    _bgCacheBitmap.Height == Height &&
                                    (_bgCacheBounds == Bounds) &&
                                    _bgCacheTheme == s.Theme &&
                                    MathF.Abs(_bgCacheBlur - effectiveBlur) < 0.25f &&
                                    MathF.Abs(_bgCacheScale - _uiScale) < 0.001f &&
                                    (!useBlurBg || activelyScrolling || (bgNow - _bgCacheMs < 1800));

                bool glassThisFrame = false;
                if (bgCacheValid)
                {
                    glassThisFrame = true;
                    var prevState = _renderer.G.Save();
                    _renderer.G.ResetTransform();
                    _renderer.G.CompositingMode = CompositingMode.SourceCopy;
                    _renderer.G.DrawImage(_bgCacheBitmap,
                        new Rectangle(0, 0, Width, Height),
                        new Rectangle(0, 0, _bgCacheBitmap.Width, _bgCacheBitmap.Height),
                        GraphicsUnit.Pixel);
                    _renderer.G.Restore(prevState);
                }
                else
                {
                    bool drewSettingsBlur = false;
                    if (useBlurBg)
                    {
                        using var gp = CreateRoundedPath(frame, 12);
                        var blurClipState = _renderer.G.Save();
                        _renderer.G.SetClip(gp, CombineMode.Replace);
                        Color blurTint = s.Theme == SurfaceTheme.CandyGlass
                            ? Color.FromArgb(165, 36, 12, 32)
                            : (s.Theme == SurfaceTheme.Acrylic ? Color.FromArgb(185, 16, 16, 20) : Color.FromArgb(178, 12, 12, 15));
                        drewSettingsBlur = _renderer.RenderBlurBackdrop(
                            Bounds, 0, 0, LW, LH,
                            effectiveBlur, blurTint);
                        glassThisFrame = drewSettingsBlur;
                        if (PerfMeasuring) PerfFrameTop = Bounds.Top;
                        _renderer.G.Restore(blurClipState);
                    }
                    if (!drewSettingsBlur)
                    {
                        _renderer.FillRoundedRect(frame, 12, winFill);
                        if (s.Theme == SurfaceTheme.CandyGlass)
                        {
                            using var candyGlow = new LinearGradientBrush(frame,
                                Color.FromArgb(46, 225, 85, 165), Color.FromArgb(16, 120, 45, 155), LinearGradientMode.ForwardDiagonal);
                            using var gp = CreateRoundedPath(frame, 12);
                            _renderer.G.FillPath(candyGlow, gp);
                        }
                    }
                    if (drewSettingsBlur)
                    {
                        _renderer.DrawRoundedRect(
                            new RectangleF(frame.X + 1, frame.Y + 1, frame.Width - 2, frame.Height - 2), 11,
                            Color.FromArgb(24, 255, 255, 255), 1.0f);
                    }
                    _renderer.DrawRoundedRect(frame, 12, outerEdge, 1.0f);

                    // A drag changes the bounds every move, so the cache can never be
                    // reused there; copying 3 MB of pixels each move only costs time.
                    if (!_swallowing && !_draggingTitlebar && Width > 4 && Height > 4)
                    {
                        if (_bgCacheBitmap == null || _bgCacheBitmap.Width != Width || _bgCacheBitmap.Height != Height)
                        {
                            _bgCacheBitmap?.Dispose();
                            _bgCacheBitmap = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                        }
                        if (_renderer.CopySurfaceTo(_bgCacheBitmap))
                        {
                            _bgCacheBounds = Bounds;
                            _bgCacheTheme = s.Theme;
                            _bgCacheBlur = effectiveBlur;
                            _bgCacheScale = _uiScale;
                            _bgCacheMs = bgNow;
                        }
                    }
                }

                if (PerfMeasuring)
                {
                    ++PerfFramesWithGlass;
                    if (glassThisFrame && PerfFramesWithGlass == 1) PerfFirstFrameGlass = true;
                }

                // Top chrome bar: brand mark badge + bold OpenPixel + mono version + close X
                DrawTopBarBadge(new RectangleF(18, 12, 22, 22));
                _renderer.DrawTextStr("OpenPixel", new RectangleF(48, 10, 96, 26), 13.0f, true, Color.FromArgb(255, 245, 245, 247));
                _renderer.DrawTextStr(AppVersionString, new RectangleF(134, 12, 92, 24), 9.0f, false, Color.FromArgb(255, 120, 120, 126), mono: true);

                var closeBtn = new RectangleF(LW - 38, 10, 26, 26);
                float closeHover = GetHover("btn-close", _renderer.IsHovered(closeBtn, _mouseX, _mouseY));
                if (closeHover > 0.01f)
                    _renderer.FillRoundedRect(closeBtn, 7, Color.FromArgb((int)(34 * closeHover), 255, 255, 255));
                DrawCloseGlyph(closeBtn, Mix(Color.FromArgb(255, 158, 158, 164), Color.White, closeHover));
                _renderer.AddHitRegion("settings-close", closeBtn, DismissWithSwallow);

                // Rounded pill search field at the top of the left rail (clean standard caret, no pulsing cursor animation)
                RectangleF searchBox = SearchFieldRect;
                bool searchHover = _renderer.IsHovered(searchBox, _mouseX, _mouseY);
                bool hasQuery = !string.IsNullOrEmpty(_state.SettingsSearchQuery);
                _renderer.FillRoundedRect(searchBox, 16, _searchFocused
                    ? Color.FromArgb(255, 22, 22, 26)
                    : Color.FromArgb(255, 16, 16, 18));
                _renderer.DrawRoundedRect(searchBox, 16,
                    _searchFocused ? theme.Accent : (searchHover ? Color.FromArgb(255, 68, 68, 74) : Color.FromArgb(255, 42, 42, 46)),
                    _searchFocused ? 1.2f : 1.0f);
                _renderer.DrawLucideIcon("search", searchBox.X + 16, searchBox.Y + 16, 11.0f,
                    _searchFocused ? theme.TextPrimary : Color.FromArgb(255, 130, 130, 136), 1.4f);
                string dispSearch = hasQuery ? _state.SettingsSearchQuery : "Search settings";
                var searchTextRect = new RectangleF(searchBox.X + 30, searchBox.Y, searchBox.Width - 38, searchBox.Height);
                _renderer.DrawTextStr(dispSearch,
                    searchTextRect,
                    10.2f, false, hasQuery
                        ? Color.FromArgb(255, 240, 240, 242)
                        : Color.FromArgb(255, 130, 130, 136));
                if (_searchFocused)
                {
                    long sinceKey = Environment.TickCount64 - _lastSearchKeystrokeMs;
                    bool caretVisible = sinceKey < 450 || (((sinceKey - 450) / 530) % 2 == 0);
                    if (caretVisible)
                    {
                        float caretX = hasQuery
                            ? Math.Min(searchBox.Right - 9.0f, _renderer.MeasureTextEndX(_state.SettingsSearchQuery, searchTextRect, 10.2f, false, false) + 1.0f)
                            : searchBox.X + 30.5f;
                        _renderer.FillRoundedRect(
                            new RectangleF(caretX, searchBox.Y + 8.5f, 1.3f, 15.0f), 0.65f,
                            Color.FromArgb(235, theme.TextPrimary));
                    }
                }
                _renderer.AddHitRegion("settings-search-focus", searchBox, () =>
                {
                    _searchFocused = true;
                    _lastSearchKeystrokeMs = Environment.TickCount64;
                    _lastSearchPaintMs = 0;
                    if (!_animTimer.Enabled) _animTimer.Start();
                    RequestRender();
                });
                if (hasQuery)
                {
                    var clrRect = new RectangleF(searchBox.Right - 24, searchBox.Y + 4, 20, 24);
                    bool clrHov = _renderer.IsHovered(clrRect, _mouseX, _mouseY);
                    _renderer.DrawTextStr("\u2715", clrRect, 8.8f, true, clrHov ? theme.TextPrimary : Color.FromArgb(255, 145, 145, 152), hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion("settings-search-clear", clrRect, () =>
                    {
                        _state.SettingsSearchQuery = "";
                        _searchFocused = false;
                        _scrollTarget = 0.0f;
                        _scrollShown = 0.0f;
                        RequestRender();
                    });
                }

                // Filter the rail live across tab names AND setting keywords
                _visibleCats.Clear();
                string query = (_state.SettingsSearchQuery ?? "").Trim();
                foreach (var entry in Categories)
                {
                    if (query.Length == 0 ||
                        entry.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        SearchKeywordsFor(entry.Cat).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _visibleCats.Add(entry);
                    }
                }

                float navTop = 94.0f;
                float navStep = Math.Clamp((LH - navTop - 56.0f) / Math.Max(1, _visibleCats.Count), 22.0f, 32.0f);
                float navH = navStep - 3.0f;

                // Slide the highlight pill to the active row
                int activeIndex = _visibleCats.FindIndex(c => c.Cat == _state.ActiveSettingsCat);
                if (activeIndex >= 0) _navTargetY = navTop + activeIndex * navStep;
                if (_navY <= 0.0f && activeIndex >= 0) _navY = _navTargetY;

                if (activeIndex >= 0)
                {
                    var pill = new RectangleF(12, _navY, RailWidth - 24, navH);
                    Color activePillFill = theme.IsLight ? Color.FromArgb(22, 12, 12, 14) : Color.FromArgb(26, 255, 255, 255);
                    _renderer.FillRoundedRect(pill, 8, activePillFill);
                    // Small 4x4 square dot on the right edge of the active item (themed accent on soft/candy themes)
                    Color dotCol = s.Theme == SurfaceTheme.CandyGlass ? Color.FromArgb(255, 255, 128, 184) : theme.TextPrimary;
                    using var dotBrush = new SolidBrush(dotCol);
                    _renderer.G.FillRectangle(dotBrush, pill.Right - 14.0f, pill.Y + (navH - 4.0f) * 0.5f, 4.0f, 4.0f);
                }

                for (int i = 0; i < _visibleCats.Count; ++i)
                {
                    var (cat, label, icon) = _visibleCats[i];
                    float rowY = navTop + i * navStep;
                    var row = new RectangleF(12, rowY, RailWidth - 24, navH);
                    bool hov = _renderer.IsHovered(row, _mouseX, _mouseY);
                    float hoverT = GetHover($"cat-{cat}", hov && cat != _state.ActiveSettingsCat);
                    if (hoverT > 0.01f) _renderer.FillRoundedRect(row, 8, Color.FromArgb((int)(16 * hoverT), 255, 255, 255));

                    bool active = cat == _state.ActiveSettingsCat;
                    float lift = active ? 0.0f : hoverT;
                    Color rowText = active
                        ? Color.FromArgb(255, 245, 245, 247)
                        : Mix(Color.FromArgb(255, 168, 168, 174), Color.FromArgb(255, 240, 240, 242), lift);
                    DrawSidebarIcon(icon, row.X + 18, row.Y + navH * 0.5f, 12.5f, rowText);
                    _renderer.DrawTextStr(label, new RectangleF(row.X + 36, row.Y, row.Width - 52, navH), 11.0f, active, rowText);

                    var capCat = cat;
                    _renderer.AddHitRegion($"cat-{i}", row, () =>
                    {
                        _langDropdownOpen = false;
                        _versionDropdownOpen = false;
                        if (_state.ActiveSettingsCat == capCat) return;
                        _state.ActiveSettingsCat = capCat;
                        _scrollTarget = 0.0f;
                        _scrollShown = 0.0f;
                        _contentFade = _state.Settings.ReduceMotion ? 1.0f : 0.0f;
                        _lastAnimMs = Environment.TickCount64;
                        _animTimer.Start();
                        RenderNow();
                    });
                }

                if (_visibleCats.Count == 0)
                {
                    _renderer.DrawTextStr("No matches", new RectangleF(20, navTop, RailWidth - 32, 24), 10.5f, false, Color.FromArgb(255, 120, 120, 126));
                }

                // Bottom-left Discord "Join" pill button (cleanly spaced below About)
                {
                    float pillW = 92.0f;
                    float pillH = 26.0f;
                    var joinPill = new RectangleF((RailWidth - pillW) * 0.5f, LH - pillH - 10.0f, pillW, pillH);
                    float jHov = GetHover("set-join-discord", _renderer.IsHovered(joinPill, _mouseX, _mouseY));
                    Color dcBg = Color.FromArgb(Math.Clamp((int)(225 + 30 * jHov), 0, 255), 88, 101, 242);
                    _renderer.FillRoundedRect(joinPill, pillH * 0.5f, dcBg);
                    _renderer.DrawRoundedRect(joinPill, pillH * 0.5f, Color.FromArgb(Math.Clamp((int)(70 + 80 * jHov), 0, 255), 255, 255, 255), 1.0f);
                    _renderer.DrawLucideIcon("discord", joinPill.X + 24.0f, joinPill.Y + pillH * 0.5f, 13.5f, Color.White, 1.6f);
                    _renderer.DrawTextStr("Join", new RectangleF(joinPill.X + 35.0f, joinPill.Y, pillW - 44.0f, pillH),
                        10.6f, true, Color.White, hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion("set-join-discord", joinPill, () =>
                    {
                        long nowMs = Environment.TickCount64;
                        if (nowMs - _lastDiscordJoinMs < 1200) return;
                        _lastDiscordJoinMs = nowMs;
                        _draggingTitlebar = false;
                        _draggingWheel = false;
                        _draggingValBar = false;
                        _renderer.ClearActiveDrag();
                        if (Capture) Capture = false;
                        // Offload ShellExecuteEx off the WinForms STA UI thread so opening the
                        // browser/Discord never blocks, re-enters message loops, or freezes Settings.
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://discord.gg/wtTcA6WaaK")
                                {
                                    UseShellExecute = true
                                });
                            }
                            catch { }
                        });
                    });
                }

                // Subtle vertical border between left rail and content
                _renderer.DrawLine(RailWidth, TopBarHeight + 2, RailWidth, LH - 2, railDivider, 1.0f);

                // ---- Content -------------------------------------------------
                float paneX = ContentLeft;
                float paneW = LW - paneX - 20.0f;
                if (paneW < 120.0f) paneW = 120.0f;

                var contentTheme = FadedSurface(theme, _contentFade);
                float fadeOffset = (1.0f - _contentFade) * 6.0f;

                bool searchActive = !string.IsNullOrWhiteSpace(query);
                bool appearancePage = !searchActive && _state.ActiveSettingsCat == SettingsCategory.Appearance;
                if (appearancePage)
                    RenderAppearancePreview(paneX, Math.Max(160.0f, paneW - 24.0f), 44.0f, islandTheme, s);

                var (_, titleLabel, _) = Array.Find(Categories, c => c.Cat == _state.ActiveSettingsCat);
                float titleTop = appearancePage ? 196.0f : 42.0f;
                float viewTop = appearancePage ? 256.0f : ViewTop;
                _renderer.DrawTextStr(searchActive ? "SEARCH RESULTS" : "SETTINGS", new RectangleF(paneX, titleTop - fadeOffset, 240, 14), 8.2f, false, Color.FromArgb(255, 116, 116, 122), mono: true);
                _renderer.DrawTextStr(searchActive ? $"\"{query}\"" : (titleLabel ?? "Settings"), new RectangleF(paneX, titleTop + 14 - fadeOffset, 420, 32), 20.5f, true, Color.FromArgb(255, 245, 245, 247));

                float viewBottom = LH - ViewBottomPad;
                float viewH = Math.Max(40.0f, viewBottom - viewTop);

                var clipState = _renderer.G.Save();
                _renderer.G.SetClip(new RectangleF(paneX - 8, viewTop, paneW + 26, viewH), CombineMode.Intersect);

                float py = viewTop - _scrollShown + fadeOffset;
                _contentOriginY = py;
                _viewTop = viewTop;
                _viewBottom = viewBottom;
                _langAnchorRect = RectangleF.Empty;
                _wheelRect = RectangleF.Empty;
                _valBarRect = RectangleF.Empty;

                if (searchActive)
                {
                    string[] terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    int matchCount = 0;
                    foreach (var item in SearchCatalog)
                    {
                        bool allMatch = true;
                        string catLbl = CategoryLabelFor(item.Cat);
                        foreach (string t in terms)
                        {
                            if (item.Title.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0 &&
                                item.Description.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0 &&
                                item.Keywords.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0 &&
                                catLbl.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                allMatch = false;
                                break;
                            }
                        }
                        if (!allMatch) continue;
                        matchCount++;
                        float rowH = 62.0f;
                        var rowRect = new RectangleF(paneX, py, paneW, rowH);
                        bool hov = _renderer.IsHovered(rowRect, _mouseX, _mouseY);
                        float hAmt = GetHover($"sres-{matchCount}", hov);
                        _renderer.FillRoundedRect(rowRect, 12.0f, Mix(cardBg, Color.FromArgb(255, 30, 32, 40), hAmt));
                        _renderer.DrawRoundedRect(rowRect, 12.0f, Mix(hairline, theme.Accent, hAmt * 0.85f), 1.0f);

                        var badgeRect = new RectangleF(rowRect.Right - 118, py + 18, 104, 24);
                        _renderer.FillRoundedRect(badgeRect, 12.0f, Color.FromArgb(32, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                        _renderer.DrawTextStr(catLbl, badgeRect, 8.6f, true, theme.Accent, hAlign: StringAlignment.Center);

                        _renderer.DrawTextStr(item.Title, new RectangleF(paneX + 14, py + 11, paneW - 144, 20), 11.2f, true, contentTheme.TextPrimary);
                        _renderer.DrawTextStr(item.Description, new RectangleF(paneX + 14, py + 32, paneW - 144, 20), 9.4f, false, contentTheme.TextMuted);

                        if (ControlVisible(rowRect))
                        {
                            SettingsCategory destCat = item.Cat;
                            string capturedQuery = query.Trim();
                            string capturedTitle = item.Title;
                            _renderer.AddHitRegion($"sres-{matchCount}", rowRect, () =>
                            {
                                _state.SettingsSearchQuery = "";
                                _searchFocused = false;
                                _state.ActiveSettingsCat = destCat;
                                _pendingScrollQuery = capturedQuery;
                                _pendingScrollFallbackTitle = capturedTitle;
                                _scrollTarget = 0.0f;
                                _scrollShown = 0.0f;
                                _contentFade = 0.0f;
                                if (!_animTimer.Enabled) _animTimer.Start();
                                RequestRender();
                            });
                        }
                        py += rowH + 8.0f;
                    }
                    if (matchCount == 0)
                    {
                        _renderer.DrawTextStr("No settings matched your search. Try \"video\", \"clock\", \"blur\", \"taskbar\", \"ios\", or \"shortcuts\".",
                            new RectangleF(paneX, py + 8, paneW, 44), 10.2f, false, contentTheme.TextMuted, noWrap: false);
                        py += 56.0f;
                    }
                }
                else
                switch (_state.ActiveSettingsCat)
                {
                    case SettingsCategory.Appearance:
                    {
                        Section("APPEARANCE", paneX, ref py, contentTheme);
                        // The card has to measure every row it actually draws.
                        float surfaceH = CardHeight(
                            SegH, SliderH, SliderH, SliderH, SliderH, SliderH, SliderH, SegH, HairH,   // shape, sizes, idle length, idle width, font, top icon size, motion
                            22.0f, 46.0f, 82.0f,                           // Surface title, copy, theme pills
                            SliderH, SegH,                                 // glass blur, accent palette
                            24.0f, 38.0f, 78.0f,                           // Font title, copy, font pills
                            SegH, HairH, SliderH);                         // card background, corners
                        Card(py, surfaceH, paneX, paneW, cardBg, hairline);
                        float cy = py + 14.0f;
                        Segmented("Shape", "Floating island or notch joined to the screen edge", paneX + 16, ref cy, paneW - 32,
                            new[] { "Island", "Notch" }, (int)s.Shape, "shape", contentTheme, idx =>
                            {
                                s.Shape = (IslandShape)idx;
                                _state.NotchSpring.SetTarget(s.Shape == IslandShape.Notch ? 100.0f : 0.0f, s.ReduceMotion);
                                NotifyChanged();
                            });
                        Slider("Size", $"{(int)s.PillSizePercent}%", paneX + 16, ref cy, paneW - 32,
                            (s.PillSizePercent - 70.0f) / 130.0f, "pillsize", contentTheme,
                            n => { s.PillSizePercent = Math.Clamp(70.0f + n * 130.0f, 70.0f, 200.0f); _state.SnapNextGeometryFrame = true; NotifyChanged(); });
                        Slider("Open size", $"{(int)s.OpenSizePercent}%", paneX + 16, ref cy, paneW - 32,
                            (s.OpenSizePercent - 70.0f) / 130.0f, "opensize", contentTheme,
                            n => { s.OpenSizePercent = Math.Clamp(70.0f + n * 130.0f, 70.0f, 200.0f); _state.SnapNextGeometryFrame = true; NotifyChanged(); });
                        string idleLenLabel = s.IdleNotchLengthPercent <= 0.5f ? "Hidden" : $"{(int)Math.Round(s.IdleNotchLengthPercent)}%";
                        Slider("Idle length", idleLenLabel, paneX + 16, ref cy, paneW - 32,
                            Math.Clamp(s.IdleNotchLengthPercent / 150.0f, 0.0f, 1.0f), "idlelen", contentTheme,
                            n => { float v = n * 150.0f; s.IdleNotchLengthPercent = v < 4.0f ? 0.0f : Math.Clamp(v, 0.0f, 150.0f); _state.SnapNextGeometryFrame = true; NotifyChanged(); });
                        string idleWidthLabel = s.IdleNotchWidthPercent <= 0.5f ? "Hidden" : $"{(int)Math.Round(s.IdleNotchWidthPercent)}%";
                        Slider("Idle width", idleWidthLabel, paneX + 16, ref cy, paneW - 32,
                            Math.Clamp(s.IdleNotchWidthPercent / 250.0f, 0.0f, 1.0f), "idlewidth", contentTheme,
                            n => { float v = n * 250.0f; s.IdleNotchWidthPercent = v < 4.0f ? 0.0f : Math.Clamp(v, 0.0f, 250.0f); _state.SnapNextGeometryFrame = true; NotifyChanged(); });
                        Slider("Font size", $"{(int)Math.Round(s.TextScale * 100.0f)}%", paneX + 16, ref cy, paneW - 32,
                            (s.TextScale - 0.80f) / 0.60f, "textsize", contentTheme,
                            n => { s.TextScale = Math.Clamp(0.80f + n * 0.60f, 0.80f, 1.40f); NotifyChanged(); });
                        Slider("Top icon size", $"{(int)Math.Round(s.TabIconSizePercent)}%", paneX + 16, ref cy, paneW - 32,
                            (s.TabIconSizePercent - 70.0f) / 90.0f, "tabiconsize", contentTheme,
                            n => { s.TabIconSizePercent = Math.Clamp(70.0f + n * 90.0f, 70.0f, 160.0f); NotifyChanged(); });
                        int motionIndex = s.MotionSpeed switch
                        {
                            MotionSpeed.Quick => 0,
                            MotionSpeed.Normal => 1,
                            _ => 2
                        };
                        Segmented("Motion", "Fluid, balanced or lower-power movement", paneX + 16, ref cy, paneW - 32,
                            new[] { "Fluid", "Balanced", "Battery saver" }, motionIndex, "motionfeel", contentTheme,
                            idx =>
                            {
                                s.MotionSpeed = idx switch
                                {
                                    0 => MotionSpeed.Quick,
                                    1 => MotionSpeed.Normal,
                                    _ => MotionSpeed.Calm
                                };
                                NotifyChanged();
                            });
                        Hairline(paneX + 16, cy, paneW - 32, hairline, contentTheme); cy += HairH;

                        // Exact 11 Surface Theme pills in 2 rows matching image_8
                        string surfaceDesc = "Glass bends and softly blurs what's behind the island; Graphite is a lighter black; Acrylic lets the desktop show through; Pure black is true OLED black. Ros\u00E9, Lavender, Peach, Sakura and Candy glass are soft themes.";
                        _renderer.DrawTextStr("Surface", new RectangleF(paneX + 16, cy, 70, 20), 11.4f, true, contentTheme.TextPrimary);
                        DrawInfoBadge(paneX + 74, cy + 2.5f, surfaceDesc, contentTheme);
                        cy += 28.0f;

                        (string Label, SurfaceTheme Theme)[] row1Themes =
                        {
                            ("Black", SurfaceTheme.Black),
                            ("Pure black", SurfaceTheme.PureBlack),
                            ("Pure white", SurfaceTheme.PureWhite),
                            ("Graphite", SurfaceTheme.Graphite),
                            ("Glass", SurfaceTheme.LiquidGlass),
                            ("Acrylic", SurfaceTheme.Acrylic)
                        };
                        (string Label, SurfaceTheme Theme)[] row2Themes =
                        {
                            ("Ros\u00E9", SurfaceTheme.Rose),
                            ("Lavender", SurfaceTheme.Lavender),
                            ("Peach", SurfaceTheme.Peach),
                            ("Sakura", SurfaceTheme.Sakura),
                            ("Candy glass", SurfaceTheme.CandyGlass)
                        };

                        var themeBox = new RectangleF(paneX + 16, cy, paneW - 32, 72.0f);
                        _renderer.FillRoundedRect(themeBox, 12, Color.FromArgb(20, 255, 255, 255));
                        _renderer.DrawRoundedRect(themeBox, 12, hairline, 1.0f);
                        DrawThemePillRow(row1Themes, themeBox.X + 6, themeBox.Y + 6, themeBox.Width - 12, s.Theme, contentTheme, chosen =>
                        {
                            _state.QueueTheme(chosen);
                            _state.CommitPendingParametersOnRenderTick();
                            AuxiliaryWindows.UpdateBottomTaskbar(_state);
                            NotifyChanged();
                        });
                        DrawThemePillRow(row2Themes, themeBox.X + 6, themeBox.Y + 38, themeBox.Width - 12, s.Theme, contentTheme, chosen =>
                        {
                            _state.QueueTheme(chosen);
                            _state.CommitPendingParametersOnRenderTick();
                            AuxiliaryWindows.UpdateBottomTaskbar(_state);
                            NotifyChanged();
                        });
                        cy += 82.0f;

                        // Glass blur slider (0%-100%, default 50%)
                        int blurPct = Math.Clamp((int)MathF.Round((s.GlassBlurRadius / 40.0f) * 100.0f), 0, 100);
                        Slider("Glass blur", $"{blurPct}%", paneX + 16, ref cy, paneW - 32, blurPct / 100.0f, "blur", contentTheme, n =>
                        {
                            _state.QueueBlurRadius(n * 40.0f);
                            _state.CommitPendingParametersOnRenderTick();
                            AuxiliaryWindows.UpdateBottomTaskbar(_state);
                            NotifyChanged();
                        });

                        // Glass clarity: soft glass on the left, clear glass on the right.
                        Slider("Glass clarity", $"{Math.Clamp(s.GlassClarity, 0, 100)}%", paneX + 16, ref cy, paneW - 32, Math.Clamp(s.GlassClarity, 0, 100) / 100.0f, "clarity", contentTheme, n =>
                        {
                            s.GlassClarity = Math.Clamp((int)MathF.Round(n * 100.0f), 0, 100);
                            OpenPixel.Rendering.SkiaLiquidGlass.GlassClarity = s.GlassClarity;
                            OpenPixel.Rendering.SkiaLiquidGlass.InvalidateBackdrop();
                            NotifyChanged();
                        });

                        // Accent color picker
                        AccentPalette(paneX + 16, ref cy, paneW - 32, contentTheme, s.AccentColorArgb, argb =>
                        {
                            s.AccentColorArgb = argb;
                            AuxiliaryWindows.UpdateBottomTaskbar(_state);
                            NotifyChanged();
                        });

                        // Font selector (6 fonts: Geist default, Inter, Roboto, Noto Sans, Manrope, Nunito)
                        _renderer.DrawTextStr("Font", new RectangleF(paneX + 16, cy + 4, paneW - 32, 20), 11.4f, true, contentTheme.TextPrimary);
                        cy += 24.0f;
                        _renderer.DrawTextStr(
                            "The letters the island, the taskbar and this window write in. Every one writes all of OpenPixel's languages; numbers keep their own even-width font.",
                            new RectangleF(paneX + 16, cy, paneW - 32, 34), 9.4f, false, contentTheme.TextMuted, noWrap: false);
                        cy += 38.0f;
                        var fontBox = new RectangleF(paneX + 16, cy, Math.Min(paneW - 32, 360.0f), 68.0f);
                        _renderer.FillRoundedRect(fontBox, 12, Color.FromArgb(20, 255, 255, 255));
                        _renderer.DrawRoundedRect(fontBox, 12, hairline, 1.0f);
                        DrawFontPillRow(new[] { (0, "Geist"), (1, "Inter"), (2, "Roboto"), (3, "Noto Sans") },
                            fontBox.X + 6, fontBox.Y + 6, s.FontIndex, contentTheme, idx =>
                            {
                                s.FontIndex = idx;
                                UiFonts.EnsureFontAvailable(idx, () =>
                                {
                                    try { if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => { RenderNow(); _onSettingsChanged?.Invoke(); })); } catch { }
                                });
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });
                        DrawFontPillRow(new[] { (4, "Manrope"), (5, "Nunito") },
                            fontBox.X + 6, fontBox.Y + 36, s.FontIndex, contentTheme, idx =>
                            {
                                s.FontIndex = idx;
                                UiFonts.EnsureFontAvailable(idx, () =>
                                {
                                    try { if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => { RenderNow(); _onSettingsChanged?.Invoke(); })); } catch { }
                                });
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });
                        cy += 78.0f;

                        Segmented("Card background", "Use album colors or a plain surface", paneX + 16, ref cy, paneW - 32,
                            new[] { "Album art", "Plain" }, (int)s.CardBackground, "cardbackground", contentTheme,
                            idx => { s.CardBackground = (CardBackgroundMode)idx; NotifyChanged(); });
                        Hairline(paneX + 16, cy, paneW - 32, hairline, contentTheme); cy += HairH;
                        Slider("Corners", $"{(int)(s.CornerRadiusScale * 100)}%", paneX + 16, ref cy, paneW - 32, (s.CornerRadiusScale - 0.15f) / 0.85f, "corners", contentTheme, n =>
                        {
                            _state.QueueCornerRadiusScale(0.15f + n * 0.85f);
                            _state.CommitPendingParametersOnRenderTick();
                            NotifyChanged();
                        });
                        py += surfaceH + 20.0f;

                        ToggleCard("Sync UI colors to playing audio", "Tints buttons, accents, and sub-colors to match your current song", paneX, ref py, paneW,
                            s.SyncThemeToAudioColor, "syncaudiocol", cardBg, hairline, contentTheme,
                            () => { s.SyncThemeToAudioColor = !s.SyncThemeToAudioColor; NotifyChanged(); });

                        Section("MUSIC VISUALS", paneX, ref py, contentTheme);
                        float visualsH = CardHeight(SegH, SegH);
                        Card(py, visualsH, paneX, paneW, cardBg, hairline);
                        cy = py + 14.0f;
                        Segmented("Progress bar", "Scrub bar animation", paneX + 16, ref cy, paneW - 32,
                            new[] { "Wave", "Pixels", "Comet", "Shape", "Simple", "Hearts" }, (int)s.ProgressBar, "bar", contentTheme,
                            idx => { s.ProgressBar = (OpenPixel.Core.ProgressBarStyle)idx; NotifyChanged(); });
                        Segmented("Visualizer", "Closed pill equaliser style", paneX + 16, ref cy, paneW - 32,
                            new[] { "Pixels", "Bars" }, (int)s.Visualizer, "viz", contentTheme,
                            idx => { s.Visualizer = (VisualizerStyle)idx; NotifyChanged(); });
                        py += visualsH + 20.0f;
                        break;
                    }

                    case SettingsCategory.Island:
                    {
                        Section("BEHAVIOR", paneX, ref py, contentTheme);
                        ToggleCard("Auto-hide notch", "Stays in normal pill mode on your desktop and collapses to the slim idle line over maximized/fullscreen apps.", paneX, ref py, paneW,
                            s.NotchAutoHide, "notch_autohide", cardBg, hairline, contentTheme, () =>
                            {
                                s.NotchAutoHide = !s.NotchAutoHide;
                                s.SlimStripUnderMaximized = s.NotchAutoHide;
                                NotifyChanged();
                            });
                        ToggleCard("Reopen onto last-viewed tab", "On restores the tab you were last viewing; off always opens onto Music.", paneX, ref py, paneW,
                            s.ReopenOnLastTab, "lasttab", cardBg, hairline, contentTheme, () =>
                            {
                                s.ReopenOnLastTab = !s.ReopenOnLastTab;
                                NotifyChanged();
                            });

                        Section("PLACEMENT & IDLE DISPLAY", paneX, ref py, contentTheme);
                        float placementH = CardHeight(SegH, SegH, ToggleRowH, SliderH, SliderH, ToggleRowH, ToggleRowH, ToggleRowH) + 34.0f;
                        Card(py, placementH, paneX, paneW, cardBg, hairline);
                        float cy = py + 14.0f;
                        Segmented("Edge", "Top centre or a side edge", paneX + 16, ref cy, paneW - 32,
                            new[] { "Top centre", "Left edge", "Right edge" }, (int)s.Edge, "edge", contentTheme,
                            idx => { s.Edge = (EdgePlacement)idx; NotifyChanged(); });
                        Screen[] allDisplays = Screen.AllScreens;
                        int dispCount = Math.Max(1, allDisplays.Length);
                        string[] dispLabels = new string[dispCount];
                        for (int di = 0; di < dispCount; ++di) dispLabels[di] = di == 0 ? "Primary" : $"Display {di + 1}";
                        Segmented("Monitor", string.Format(Localization.T("Display that hosts the island ({0} detected)"), dispCount), paneX + 16, ref cy, paneW - 32,
                            dispLabels, Math.Clamp(s.MonitorIndex, 0, dispCount - 1), "monitor", contentTheme,
                            idx => { s.MonitorIndex = idx; NotifyChanged(); });
                        ToggleRow("Follow cursor across monitors", "Automatically moves the notch to whichever display your mouse is on", paneX + 16, ref cy, paneW - 32,
                            s.FollowActiveMonitor, "followmon", contentTheme, () => { s.FollowActiveMonitor = !s.FollowActiveMonitor; NotifyChanged(); });
                        Slider("Hover open delay", $"{s.HoverOpenDelaySec:F2}s", paneX + 16, ref cy, paneW - 32,
                            s.HoverOpenDelaySec / 1.5f, "hoverdelay", contentTheme,
                            n => { s.HoverOpenDelaySec = Math.Clamp(MathF.Round(n * 15.0f) / 10.0f, 0.0f, 1.5f); NotifyChanged(); });
                        Slider("Tab scroll speed", $"{s.TabScrollSpeed:F2}x", paneX + 16, ref cy, paneW - 32,
                            Math.Clamp((s.TabScrollSpeed - 0.25f) / 1.75f, 0.0f, 1.0f), "tabscrollspeed", contentTheme,
                            n => { s.TabScrollSpeed = Math.Clamp(MathF.Round((0.25f + n * 1.75f) * 20.0f) / 20.0f, 0.25f, 2.0f); NotifyChanged(); });
                        ToggleRow("Show clock when idle", "Display the live time in the resting notch", paneX + 16, ref cy, paneW - 32,
                            s.ShowIdleClock, "idleclock", contentTheme,
                            () => { s.ShowIdleClock = !s.ShowIdleClock; NotifyChanged(); });
                        ToggleRow("Show song title in the closed island", "Track name between cover and bars", paneX + 16, ref cy, paneW - 32,
                            s.ShowSongTitleInClosedPill, "songtitle", contentTheme,
                            () => { s.ShowSongTitleInClosedPill = !s.ShowSongTitleInClosedPill; NotifyChanged(); });
                        ToggleRow("Show live lyrics on resting notch", "Always-On required · rises up smoothly with synced Spotify lyrics", paneX + 16, ref cy, paneW - 32,
                            s.ShowLyricsOnRestingNotch, "restinglyrics", contentTheme,
                            () =>
                            {
                                s.ShowLyricsOnRestingNotch = !s.ShowLyricsOnRestingNotch;
                                if (s.ShowLyricsOnRestingNotch)
                                {
                                    // Always-On resting notch must be enabled for live resting lyrics
                                    s.NotchAutoHide = false;
                                }
                                NotifyChanged();
                            });
                        py = cy + 20.0f;

                        Section("PRIVACY", paneX, ref py, contentTheme);
#if DEBUG
                        ToggleCard("Lock notch open (Dev screenshot mode · Ctrl+Alt+P)", "Keeps the notch open without going to idling until turned off.", paneX, ref py, paneW,
                            s.ScreenshotModeBypass, "shotbypass", cardBg, hairline, contentTheme, () =>
                            {
                                s.ScreenshotModeBypass = !s.ScreenshotModeBypass;
                                WindowsSystemHooks.ApplyCaptureAffinityToOwnedWindows(_state);
                                NotifyChanged();
                            });
                        ToggleCard("Mockup music (Dev visualizer)", "Shows Static Bloom with live animated visualizer & green glow, no audio", paneX, ref py, paneW,
                            s.DemoMusicMockup, "demomusic", cardBg, hairline, contentTheme, () =>
                            {
                                s.DemoMusicMockup = !s.DemoMusicMockup;
                                WindowsSystemHooks.ApplyDemoMusicMockup(_state);
                                NotifyChanged();
                            });
#endif
                        ToggleCard("Hide from screenshots and recordings", "Optional privacy mode: hides OpenPixel windows from screenshots, OBS, and screen shares when enabled (off by default).", paneX, ref py, paneW,
                            s.HideFromScreenshots, "hideshots", cardBg, hairline, contentTheme, () =>
                            {
                                s.HideFromScreenshots = !s.HideFromScreenshots;
                                WindowsSystemHooks.ApplyCaptureAffinityToOwnedWindows(_state);
                                NotifyChanged();
                            });

                        py += 8.0f;
                        Section("NOTCH MODULES (REORDER & TOGGLE)", paneX, ref py, contentTheme);
                        var modLookup = new Dictionary<PanelId, (string Name, string Sub)>
                        {
                            [PanelId.Music]         = ("Music",         "Now playing controls, album art & synced lyrics"),
                            [PanelId.Web]           = ("Web",           "Quick web search & shortcuts"),
                            [PanelId.Notifications] = ("Notifications", "Windows notifications & coding agent alerts"),
                            [PanelId.Chat]          = ("Chat",          "Live stream chat feed"),
                            [PanelId.Shelf]         = ("Shelf",         "Drag-and-drop file tray & recent captures"),
                            [PanelId.Clipboard]     = ("Clipboard",     "Clipboard history & pinned snippets"),
                            [PanelId.Widgets]       = ("Widgets",       "Clock, calendar, weather, timer & stats"),
                            [PanelId.Controls]      = ("Controls",      "Audio, brightness & system toggles"),
                            [PanelId.Launcher]      = ("Launcher",      "Pinned apps & quick launch grid"),
                            [PanelId.PhoneDeck]     = ("Phone Deck",    "QR pairing & phone companion"),
                            [PanelId.Calls]         = ("Mic",           "Microphone mute, level meter & calls"),
                            [PanelId.Memory]        = ("RAM Optimizer", "Live memory usage, per-app trim & deep RAM cleaner"),
                            [PanelId.Terminal]      = ("Terminal",      "Expanded inline command shell (off by default)"),
                            [PanelId.GitHub]        = ("GitHub",        "Full-year contribution graph & year switcher (off by default)"),
                            [PanelId.AiChat]        = ("AI Assistant",  "Direct local AI chat (off by default)"),
                            [PanelId.AiUsage]       = ("AI Usage",      "Token & usage monitor for installed AI tools (off by default)"),
                            [PanelId.Discord]       = ("Discord",       "Discord voice & call status (off by default)"),
                            [PanelId.Wallpapers]    = ("Wallpapers",    "Quick wallpaper controls & desktop picker (off by default)")
                        };

                        // Build display order: enabled modules in their exact user order first, then disabled modules
                        s.PanelOrder ??= new List<PanelId>(AppSettings.DefaultPanelOrder);
                        var orderedPids = new List<PanelId>();
                        foreach (var pid in s.PanelOrder)
                            if (modLookup.ContainsKey(pid) && !orderedPids.Contains(pid)) orderedPids.Add(pid);
                        foreach (var pid in AppSettings.AllConfigurablePanels)
                            if (modLookup.ContainsKey(pid) && !orderedPids.Contains(pid)) orderedPids.Add(pid);

                        _moduleDragSlots.Clear();

                        for (int mi = 0; mi < orderedPids.Count; mi++)
                        {
                            PanelId capPid = orderedPids[mi];
                            var info = modLookup[capPid];
                            int orderPos = s.PanelOrder.IndexOf(capPid);
                            bool on = orderPos >= 0;
                            float rowH = 52.0f;
                            var rowRect = new RectangleF(paneX, py, paneW, rowH);
                            var gripRect = new RectangleF(paneX, py + 8.0f, 24.0f, rowH - 16.0f);

                            if (on)
                            {
                                _moduleDragSlots.Add((capPid, gripRect, rowRect, orderPos, info.Name, info.Sub));
                            }

                            if (IsRowVisible(py, rowH + 8.0f))
                            {
                                bool isBeingDragged = _dragModulePid.HasValue && _dragModulePid.Value == capPid;
                                float hover = GetHover($"ftog-mod-{capPid}", !isBeingDragged && _renderer.IsHovered(rowRect, _mouseX, _mouseY));

                                if (isBeingDragged)
                                {
                                    // Subtle drop-slot placeholder while the user drags this module smoothly
                                    _renderer.FillRoundedRect(new RectangleF(paneX, py + 2.0f, paneW, rowH - 4.0f), 10.0f,
                                        Color.FromArgb(18, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                                    _renderer.DrawRoundedRect(new RectangleF(paneX, py + 2.0f, paneW, rowH - 4.0f), 10.0f,
                                        Color.FromArgb(72, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.0f);
                                }
                                else
                                {
                                    if (hover > 0.01f)
                                        _renderer.FillRoundedRect(new RectangleF(paneX - 4.0f, py + 2.0f, paneW + 8.0f, rowH - 4.0f), 9.0f,
                                            Color.FromArgb((int)(14 * hover), 255, 255, 255));

                                    // 6-dot drag grip handle (⋮⋮) for picking up & reordering enabled modules
                                    float textLeft = paneX;
                                    if (on)
                                    {
                                        bool gripHov = _renderer.IsHovered(gripRect, _mouseX, _mouseY);
                                        Color dotCol = Color.FromArgb(gripHov ? 230 : (int)(110 + 75 * hover), 255, 255, 255);
                                        float gx0 = paneX + 6.0f;
                                        float gy0 = py + rowH * 0.5f - 6.0f;
                                        for (int dr = 0; dr < 3; ++dr)
                                        {
                                            for (int dc = 0; dc < 2; ++dc)
                                            {
                                                _renderer.FillCircle(gx0 + dc * 5.2f, gy0 + dr * 5.5f, 1.35f, dotCol);
                                            }
                                        }
                                        textLeft = paneX + 24.0f;
                                    }

                                    float rightPad = (on ? 126.0f : 74.0f) + (textLeft - paneX);
                                    _renderer.DrawTextStr(info.Name, new RectangleF(textLeft, py + 6, paneW - rightPad, 20), 11.2f, true, Color.FromArgb(255, 245, 245, 247));
                                    _renderer.DrawTextStr(info.Sub, new RectangleF(textLeft, py + 28, paneW - rightPad, 18), 9.3f, false, Color.FromArgb(255, 152, 152, 158));

                                    if (on)
                                    {
                                        // Up / Down reorder buttons for enabled modules
                                        var upBtn = new RectangleF(paneX + paneW - 114.0f, py + 13.0f, 26.0f, 24.0f);
                                        var dnBtn = new RectangleF(paneX + paneW - 84.0f, py + 13.0f, 26.0f, 24.0f);
                                        bool canUp = orderPos > 0;
                                        bool canDn = orderPos < s.PanelOrder.Count - 1;
                                        _renderer.FillRoundedRect(upBtn, 6, Color.FromArgb(canUp ? 28 : 12, 255, 255, 255));
                                        _renderer.DrawTextStr("↑", upBtn, 10.5f, true, Color.FromArgb(canUp ? 235 : 80, 255, 255, 255), hAlign: StringAlignment.Center);
                                        _renderer.FillRoundedRect(dnBtn, 6, Color.FromArgb(canDn ? 28 : 12, 255, 255, 255));
                                        _renderer.DrawTextStr("↓", dnBtn, 10.5f, true, Color.FromArgb(canDn ? 235 : 80, 255, 255, 255), hAlign: StringAlignment.Center);
                                        if (ControlVisible(upBtn) && canUp)
                                        {
                                            int pos = orderPos;
                                            _renderer.AddHitRegion($"mod-up-{capPid}", upBtn, () =>
                                            {
                                                (s.PanelOrder[pos - 1], s.PanelOrder[pos]) = (s.PanelOrder[pos], s.PanelOrder[pos - 1]);
                                                NotifyChanged();
                                            });
                                        }
                                        if (ControlVisible(dnBtn) && canDn)
                                        {
                                            int pos = orderPos;
                                            _renderer.AddHitRegion($"mod-dn-{capPid}", dnBtn, () =>
                                            {
                                                (s.PanelOrder[pos + 1], s.PanelOrder[pos]) = (s.PanelOrder[pos], s.PanelOrder[pos + 1]);
                                                NotifyChanged();
                                            });
                                        }
                                    }

                                    const float swW = 46.0f, swH = 26.0f;
                                    var swRect = new RectangleF(paneX + paneW - swW, py + 12.0f, swW, swH);
                                    DrawSwitch(swRect.X, swRect.Y, swW, swH, GetToggle($"mod-{capPid}", on), hover, contentTheme, true);
                                    if (ControlVisible(swRect))
                                    {
                                        _renderer.AddHitRegion($"mod-tog-{capPid}", swRect, () =>
                                        {
                                            if (s.PanelOrder.Contains(capPid))
                                            {
                                                s.PanelOrder.RemoveAll(p => p == capPid);
                                                if (_state.ActivePanel == capPid && s.PanelOrder.Count > 0)
                                                    _state.SelectPanel(s.PanelOrder[0]);
                                            }
                                            else
                                            {
                                                s.PanelOrder.Add(capPid);
                                            }
                                            _toggleTarget[$"mod-{capPid}"] = s.PanelOrder.Contains(capPid) ? 1.0f : 0.0f;
                                            ConfigManager.SaveAtomic(_state);
                                            NotifyChanged();
                                        });
                                    }
                                }
                                _renderer.DrawLine(paneX, py + rowH, paneX + paneW, py + rowH, Color.FromArgb(255, 30, 30, 32), 1.0f);
                            }
                            py += rowH + 8.0f;
                        }

                        // Render the picked-up module floating smoothly over the list with elevated glass highlight
                        if (_dragModulePid.HasValue)
                        {
                            var floatRect = new RectangleF(paneX - 4.0f, _dragModuleCurY, paneW + 8.0f, 52.0f);
                            _renderer.FillRoundedRect(new RectangleF(floatRect.X + 2.0f, floatRect.Y + 4.0f, floatRect.Width, floatRect.Height), 11.0f,
                                Color.FromArgb(95, 0, 0, 0));
                            _renderer.FillRoundedRect(floatRect, 11.0f, Color.FromArgb(242, 26, 28, 34));
                            _renderer.DrawRoundedRect(floatRect, 11.0f, Color.FromArgb(165, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.25f);
                            float gx0 = floatRect.X + 10.0f;
                            float gy0 = floatRect.Y + 20.0f;
                            for (int dr = 0; dr < 3; ++dr)
                                for (int dc = 0; dc < 2; ++dc)
                                    _renderer.FillCircle(gx0 + dc * 5.2f, gy0 + dr * 5.5f, 1.45f, theme.Accent);
                            _renderer.DrawTextStr(_dragModuleName, new RectangleF(floatRect.X + 28.0f, floatRect.Y + 6.0f, floatRect.Width - 100.0f, 20.0f),
                                11.4f, true, Color.White);
                            _renderer.DrawTextStr(_dragModuleSub, new RectangleF(floatRect.X + 28.0f, floatRect.Y + 28.0f, floatRect.Width - 100.0f, 18.0f),
                                9.3f, false, Color.FromArgb(255, 178, 182, 192));
                        }
                        SmallButton("Reset modules to defaults", paneX, py + 4.0f, 200.0f, contentTheme, () =>
                        {
                            s.PanelOrder = new List<PanelId>(AppSettings.DefaultPanelOrder);
                            if (!s.PanelOrder.Contains(_state.ActivePanel)) _state.SelectPanel(PanelId.Music);
                            NotifyChanged();
                        });
                        py += 44.0f;
                        break;
                    }

                    case SettingsCategory.General:
                    {
                        Section("LANGUAGE", paneX, ref py, contentTheme);
                        {
                            float leftW = paneW - 220.0f;
                            _renderer.DrawTextStr("Language", new RectangleF(paneX, py + 4, leftW, 20), 11.4f, true, contentTheme.TextPrimary);
                            // Taller box: the Russian sentence needs a third line.
                            _renderer.DrawTextStr("The island, its notices and this window. Changes apply straight away.",
                                new RectangleF(paneX, py + 26, leftW, 52), 9.6f, false, contentTheme.TextMuted, noWrap: false);

                            float ddW = 204.0f;
                            var ddRect = new RectangleF(paneX + paneW - ddW, py + 12, ddW, 34);
                            _langAnchorRect = ddRect;
                            float ddHov = GetHover("gen-lang", _renderer.IsHovered(ddRect, _mouseX, _mouseY) || _langDropdownOpen);
                            _renderer.FillRoundedRect(ddRect, 8, Mix(Color.FromArgb(255, 16, 16, 18), Color.FromArgb(255, 24, 24, 28), ddHov));
                            _renderer.DrawRoundedRect(ddRect, 8, Mix(Color.FromArgb(255, 44, 44, 48), Color.FromArgb(255, 76, 76, 82), ddHov), 1.0f);
                            _renderer.DrawTextStr(GetLanguageDisplayLabel(s.Language),
                                new RectangleF(ddRect.X + 12, ddRect.Y, ddRect.Width - 34, ddRect.Height), 10.2f, false, contentTheme.TextPrimary);
                            DrawChevronDown(ddRect.Right - 16, ddRect.Y + ddRect.Height * 0.5f, Color.FromArgb(255, 164, 164, 170));
                            if (ControlVisible(ddRect))
                            {
                                _renderer.AddHitRegion("gen-lang", ddRect, () =>
                                {
                                    _langDropdownOpen = !_langDropdownOpen;
                                    RenderNow();
                                });
                            }
                            py += 88.0f;
                            _renderer.DrawLine(paneX, py, paneX + paneW, py, Color.FromArgb(255, 30, 30, 32), 1.0f);
                            py += 20.0f;
                        }

                        Section("GENERAL", paneX, ref py, contentTheme);
                        FlatToggleRow(
                            "Run at startup",
                            "Start OpenPixel when you sign in to Windows.",
                            paneX, ref py, paneW, s.LaunchAtStartup, "startup", contentTheme, 58.0f, true,
                            () =>
                            {
                                s.LaunchAtStartup = !s.LaunchAtStartup;
                                ConfigManager.ApplyLaunchAtStartup(s.LaunchAtStartup);
                                NotifyChanged();
                            });

                        FlatToggleRow(
                            "Draw with the processor",
                            "If a black box shows around the island, or it flickers, your graphics card's driver is the likely cause: the processor draws OpenPixel instead. It uses a little more of the processor. Takes effect the next time OpenPixel starts (quit it from the tray and open it again).",
                            paneX, ref py, paneW, s.DrawWithProcessor, "cpu", contentTheme, 96.0f, true,
                            () => { s.DrawWithProcessor = !s.DrawWithProcessor; NotifyChanged(); });

                        py += 8.0f;
                        CollapsibleHeader("EASY SNAP (WINDOW ZONES)", "easysnap", _easySnapExpanded, paneX, ref py, paneW, contentTheme,
                            () => { _easySnapExpanded = !_easySnapExpanded; _toggleTarget["dd-anim-easysnap"] = _easySnapExpanded ? 1.0f : 0.0f; RequestRender(); });
                        float easyAnim = GetDropdownAnim("easysnap", _easySnapExpanded);
                        if (easyAnim > 0.01f)
                        {
                        float ddStart = py;
                        float ddSavedOp = _renderer.Opacity;
                        _renderer.Opacity = ddSavedOp * easyAnim;
                        FlatToggleRow(
                            "Enable Easy Snap",
                            "Drag any window or pulled-out browser tab and hold your shortcut key (default: Shift) to show snap zones and drop it into place. Customize layouts independently per monitor.",
                            paneX, ref py, paneW, s.EasySnapEnabled, "easysnap-en", contentTheme, 74.0f, true,
                            () => { s.EasySnapEnabled = !s.EasySnapEnabled; NotifyChanged(); });

                        // Shortcut selector row
                        {
                            _renderer.DrawTextStr("Hold shortcut while dragging", new RectangleF(paneX, py + 4, paneW, 18), 10.6f, true, contentTheme.TextPrimary);
                            py += 26.0f;
                            EasySnapShortcut[] shortcuts = { EasySnapShortcut.Shift, EasySnapShortcut.Ctrl, EasySnapShortcut.Alt, EasySnapShortcut.RightClick, EasySnapShortcut.Always };
                            float gap = 8.0f;
                            float bw = (paneW - gap * (shortcuts.Length - 1)) / shortcuts.Length;
                            for (int i = 0; i < shortcuts.Length; ++i)
                            {
                                var br = new RectangleF(paneX + i * (bw + gap), py, bw, 30.0f);
                                bool act = s.EasySnapShortcut == shortcuts[i];
                                _renderer.FillRoundedRect(br, 15.0f, act ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 20, 20, 24));
                                _renderer.DrawRoundedRect(br, 15.0f, act ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 44, 44, 48), 1.0f);
                                _renderer.DrawTextStr(EasySnapService.ShortcutDisplayName(shortcuts[i]), br, 9.4f, act,
                                    act ? Color.FromArgb(255, 16, 16, 18) : contentTheme.TextPrimary, hAlign: StringAlignment.Center);
                                EasySnapShortcut capSc = shortcuts[i];
                                if (ControlVisible(br))
                                    _renderer.AddHitRegion($"es-sc-{i}", br, () => { s.EasySnapShortcut = capSc; NotifyChanged(); });
                            }
                            py += 44.0f;
                        }

                        // Per-monitor layout customization
                        {
                            Screen[] screens = Screen.AllScreens;
                            if (screens.Length == 0) screens = new[] { Screen.PrimaryScreen };
                            _state.EasySnapSelectedMonitorIdx = Math.Clamp(_state.EasySnapSelectedMonitorIdx, 0, screens.Length - 1);
                            Screen selScr = screens[_state.EasySnapSelectedMonitorIdx];
                            var mCfg = EasySnapService.GetOrCreateMonitorConfig(s, selScr.DeviceName);

                            _renderer.DrawTextStr("Per-monitor layout", new RectangleF(paneX, py, paneW, 18), 10.6f, true, contentTheme.TextPrimary);
                            py += 24.0f;

                            float mx = paneX;
                            for (int m = 0; m < screens.Length; ++m)
                            {
                                string mLabel = $"Monitor {m + 1} ({screens[m].Bounds.Width}×{screens[m].Bounds.Height})";
                                float mw = Math.Min(180.0f, Math.Max(120.0f, mLabel.Length * 6.4f + 20.0f));
                                var mr = new RectangleF(mx, py, mw, 28.0f);
                                bool act = m == _state.EasySnapSelectedMonitorIdx;
                                _renderer.FillRoundedRect(mr, 14.0f, act ? contentTheme.Accent : Color.FromArgb(255, 20, 20, 24));
                                _renderer.DrawTextStr(mLabel, mr, 9.0f, act, act ? ThemeSpec.AdaptiveInkForBackground(contentTheme.Accent) : contentTheme.TextPrimary, hAlign: StringAlignment.Center);
                                int capM = m;
                                if (ControlVisible(mr))
                                    _renderer.AddHitRegion($"es-mon-{m}", mr, () => { _state.EasySnapSelectedMonitorIdx = capM; EasySnapService.PreviewMonitorLayout(_state, screens[capM]); RenderNow(); });
                                mx += mw + 8.0f;
                                if (mx + 120.0f > paneX + paneW) { mx = paneX; py += 34.0f; }
                            }
                            py += 38.0f;

                            FlatToggleRow(
                                $"Enable snapping on Monitor {_state.EasySnapSelectedMonitorIdx + 1}",
                                "Turn off to disable snap zones on this specific monitor only.",
                                paneX, ref py, paneW, mCfg.Enabled, "es-mon-en", contentTheme, 56.0f, true,
                                () => { mCfg.Enabled = !mCfg.Enabled; NotifyChanged(); });

                            EasySnapLayoutPreset[] presets =
                            {
                                EasySnapLayoutPreset.PriorityGrid, EasySnapLayoutPreset.Columns2,
                                EasySnapLayoutPreset.Columns3, EasySnapLayoutPreset.Grid2x2,
                                EasySnapLayoutPreset.Rows2, EasySnapLayoutPreset.LeftMainRightStack,
                                EasySnapLayoutPreset.RightMainLeftStack, EasySnapLayoutPreset.FocusCenter
                            };
                            float pGap = 8.0f;
                            float pw = (paneW - pGap * 3.0f) / 4.0f;
                            for (int i = 0; i < presets.Length; ++i)
                            {
                                int col = i % 4, row = i / 4;
                                var pr = new RectangleF(paneX + col * (pw + pGap), py + row * 38.0f, pw, 32.0f);
                                bool act = mCfg.Layout == presets[i];
                                _renderer.FillRoundedRect(pr, 10.0f, act ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 20, 20, 24));
                                _renderer.DrawRoundedRect(pr, 10.0f, act ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 44, 44, 48), 1.0f);
                                _renderer.DrawTextStr(EasySnapService.PresetDisplayName(presets[i]), pr, 9.2f, act,
                                    act ? Color.FromArgb(255, 16, 16, 18) : contentTheme.TextPrimary, hAlign: StringAlignment.Center);
                                EasySnapLayoutPreset capP = presets[i];
                                if (ControlVisible(pr))
                                    _renderer.AddHitRegion($"es-preset-{i}", pr, () =>
                                    {
                                        mCfg.Layout = capP;
                                        NotifyChanged();
                                        EasySnapService.PreviewMonitorLayout(_state, selScr);
                                    });
                            }
                            py += 86.0f;

                            Slider("Zone spacing", $"{mCfg.GapPx} px", paneX, ref py, paneW,
                                mCfg.GapPx / 24.0f, "es-gap", contentTheme,
                                n => { mCfg.GapPx = Math.Clamp((int)MathF.Round(n * 24.0f), 0, 24); NotifyChanged(); });
                        }
                        _renderer.Opacity = ddSavedOp;
                        py = ddStart + (py - ddStart) * easyAnim;
                        }

                        // Collapsible Radial File Converter moved into General
                        py += 8.0f;
                        CollapsibleHeader("RADIAL FILE CONVERTER", "radialconv", _radialConvExpanded, paneX, ref py, paneW, contentTheme,
                            () => { _radialConvExpanded = !_radialConvExpanded; _toggleTarget["dd-anim-radialconv"] = _radialConvExpanded ? 1.0f : 0.0f; RequestRender(); });
                        float radAnim = GetDropdownAnim("radialconv", _radialConvExpanded);
                        if (radAnim > 0.01f)
                        {
                            float radStart = py;
                            float radSavedOp = _renderer.Opacity;
                            _renderer.Opacity = radSavedOp * radAnim;
                            FlatToggleRow(
                                "Enable radial file converter",
                                "Select a file in Windows File Explorer and hold your shortcut to open the GTA-style conversion wheel.",
                                paneX, ref py, paneW, s.RadialConverterEnabled, "radial-conv", contentTheme, 56.0f, true, () =>
                                {
                                    s.RadialConverterEnabled = !s.RadialConverterEnabled;
                                    NotifyChanged();
                                });
                            string radialKey = string.IsNullOrWhiteSpace(s.HotkeyRadialConverter) ? "Fn" : s.HotkeyRadialConverter;
                            if (IsRowVisible(py, 58.0f))
                            {
                                _renderer.DrawTextStr("Hold shortcut key", new RectangleF(paneX, py + 4, paneW - 220, 20), 11.2f, true, contentTheme.TextPrimary);
                                _renderer.DrawTextStr($"Current: {radialKey} (Alt+Q fallback on laptops)",
                                    new RectangleF(paneX, py + 24, paneW - 220, 24), 9.0f, false, contentTheme.TextMuted);
                                SmallButton("Change key", paneX + paneW - 210, py + 10, 98, contentTheme, () =>
                                {
                                    string next = TextPromptForm.Ask("Radial converter shortcut",
                                        "Hold key or shortcut (e.g. Fn, Alt+Q, F8, Ctrl+Alt+C):", radialKey);
                                    if (!string.IsNullOrWhiteSpace(next))
                                    {
                                        s.HotkeyRadialConverter = next.Trim();
                                        NotifyChanged();
                                    }
                                });
                                SmallButton("Test wheel", paneX + paneW - 104, py + 10, 100, contentTheme, IslandMainForm.ShowRadialConverterDemo);
                            }
                            py += 58.0f;
                            FlatSliderRow("Image output quality", "Used for JPG, JPEG, and WEBP conversions.",
                                $"{s.FileConversionQuality}%", paneX, ref py, paneW,
                                (Math.Clamp(s.FileConversionQuality, 40, 100) - 40.0f) / 60.0f, "conv-qual", contentTheme,
                                n => { s.FileConversionQuality = Math.Clamp((int)MathF.Round(40 + n * 60), 40, 100); NotifyChanged(); });
                            _renderer.Opacity = radSavedOp;
                            py = radStart + (py - radStart) * radAnim;
                        }

                        // Quick Start moved into General
                        py += 8.0f;
                        Section("QUICK START LAUNCHER", paneX, ref py, contentTheme);
                        FlatToggleRow(
                            "Enable Quick Start",
                            "Press Alt+Space to open the quick launcher for apps, math, clipboard, and commands.",
                            paneX, ref py, paneW, s.QuickStartEnabled, "qs-gen-en", contentTheme, 56.0f, true, () =>
                            {
                                s.QuickStartEnabled = !s.QuickStartEnabled;
                                NotifyChanged();
                            });
                        break;
                    }

                    case SettingsCategory.Taskbar:
                    {
                        Section("OPENPIXEL TASKBAR", paneX, ref py, contentTheme);
                        FlatToggleRow(
                            "OpenPixel taskbar",
                            "A notch along the bottom of your main screen in place of Windows' taskbar, in the island's look: Start, your pinned and open apps, the song playing and the timer, the tray, quick settings and the clock. Right-click an app to pin it. Windows' taskbar comes back as it was when you turn this off or OpenPixel closes.",
                            paneX, ref py, paneW, s.BottomTaskbarEnabled, "tb-master", contentTheme, 108.0f, true,
                            () =>
                            {
                                s.BottomTaskbarEnabled = !s.BottomTaskbarEnabled;
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });

                        bool tbOn = s.BottomTaskbarEnabled;
                        // Taskbar style segmented picker: OpenPixel vs floating macOS Dock
                        {
                            TrackSearchAnchor("Taskbar style", "Switch between the OpenPixel bottom notch taskbar and a floating macOS Dock.", paneX, py, paneW, 54.0f, contentTheme);
                            _renderer.DrawTextStr("Taskbar style", new RectangleF(paneX, py, paneW * 0.5f, 18.0f), 11.2f, true, contentTheme.TextPrimary);
                            _renderer.DrawTextStr("Choose the OpenPixel notch taskbar or a floating macOS Dock with magnifying icons, running dots, and Trash.",
                                new RectangleF(paneX, py + 18.0f, paneW - 220.0f, 34.0f), 9.0f, false, contentTheme.TextMuted);
                            string[] styleNames = { "OpenPixel", "macOS Dock" };
                            float btnW = 98.0f, btnGap = 6.0f;
                            float bx0 = paneX + paneW - (btnW * 2 + btnGap);
                            for (int i = 0; i < 2; ++i)
                            {
                                bool act = (i == 1) == s.TaskbarMacDockStyle;
                                var br = new RectangleF(bx0 + i * (btnW + btnGap), py + 6.0f, btnW, 30.0f);
                                _renderer.FillRoundedRect(br, 9.0f, act ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 22, 22, 26));
                                _renderer.DrawRoundedRect(br, 9.0f, act ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 48, 48, 54), 1.0f);
                                _renderer.DrawTextStr(styleNames[i], br, 9.4f, act,
                                    act ? Color.FromArgb(255, 16, 16, 18) : contentTheme.TextPrimary, hAlign: StringAlignment.Center);
                                bool pickMac = i == 1;
                                if (ControlVisible(br))
                                    _renderer.AddHitRegion($"tb-style-{i}", br, () =>
                                    {
                                        s.TaskbarMacDockStyle = pickMac;
                                        AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                        NotifyChanged();
                                    });
                            }
                            py += 58.0f;

                            // One-click reset to match original Windows pinned order
                            _renderer.DrawTextStr("Sync pins from Windows", new RectangleF(paneX, py, paneW - 120.0f, 18.0f), 10.6f, true, contentTheme.TextPrimary);
                            _renderer.DrawTextStr("Reset your custom taskbar order to match your original Windows pinned shortcuts.",
                                new RectangleF(paneX, py + 17.0f, paneW - 120.0f, 20.0f), 8.9f, false, contentTheme.TextMuted);
                            var syncBtn = new RectangleF(paneX + paneW - 96.0f, py + 4.0f, 96.0f, 28.0f);
                            _renderer.FillRoundedRect(syncBtn, 8.0f, Color.FromArgb(255, 26, 26, 32));
                            _renderer.DrawRoundedRect(syncBtn, 8.0f, Color.FromArgb(255, 58, 58, 66), 1.0f);
                            _renderer.DrawTextStr("Sync now", syncBtn, 9.1f, true, contentTheme.TextPrimary, hAlign: StringAlignment.Center);
                            if (ControlVisible(syncBtn))
                                _renderer.AddHitRegion("tb-sync-pins", syncBtn, () =>
                                {
                                    lock (_state.SyncRoot) { _state.Settings.CustomTaskbarPins?.Clear(); }
                                    TaskbarApps.ForceRefresh();
                                    ConfigManager.SaveAtomic(_state);
                                    AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                    NotifyChanged();
                                });
                            py += 46.0f;
                        }

                        FlatToggleRow(
                            "Show Trash on macOS Dock",
                            "Show the Recycle Bin icon on the right side of the macOS Dock. You can also remove it by right-clicking Trash.",
                            paneX, ref py, paneW, s.TaskbarShowTrash, "tb-show-trash", contentTheme, 52.0f, tbOn && s.TaskbarMacDockStyle,
                            () =>
                            {
                                s.TaskbarShowTrash = !s.TaskbarShowTrash;
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });

                        FlatSliderRow(
                            "Taskbar size",
                            "Resize the bottom taskbar independently from the top notch size.",
                            $"{(int)MathF.Round(s.TaskbarSizePercent)}%",
                            paneX, ref py, paneW,
                            Math.Clamp((s.TaskbarSizePercent - 70.0f) / 60.0f, 0.0f, 1.0f),
                            "tb-size", contentTheme,
                            n =>
                            {
                                s.TaskbarSizePercent = Math.Clamp(70.0f + n * 60.0f, 70.0f, 130.0f);
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });
                        FlatToggleRow(
                            "On every screen",
                            "A taskbar along the bottom of each screen, with Start, your apps, the song, the timer, quick settings and the clock. The tray icons stay on the main screen's.",
                            paneX, ref py, paneW, s.TaskbarMultiMonitor, "tb-every", contentTheme, 74.0f, tbOn,
                            () =>
                            {
                                s.TaskbarMultiMonitor = !s.TaskbarMultiMonitor;
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });

                        FlatToggleRow(
                            "Each screen's own apps",
                            "Each taskbar shows the apps open on its own screen, with your pins on all of them, and an app started from one opens on its screen. Off, every taskbar shows every app, as Windows' does.",
                            paneX, ref py, paneW, s.TaskbarPerScreenApps, "tb-perscreen", contentTheme, 82.0f, tbOn,
                            () =>
                            {
                                s.TaskbarPerScreenApps = !s.TaskbarPerScreenApps;
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });

                        FlatToggleRow(
                            "Hide over maximized windows",
                            "Maximized windows get the whole screen, and OpenPixel's taskbar steps aside while one is in front. Push the pointer to the bottom edge to bring it back. Off, windows stop above the taskbar.",
                            paneX, ref py, paneW, s.TaskbarAutoHideMaximized, "tb-autohide", contentTheme, 82.0f, tbOn,
                            () =>
                            {
                                s.TaskbarAutoHideMaximized = !s.TaskbarAutoHideMaximized;
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });

                        FlatToggleRow(
                            "Window previews",
                            "Rest the pointer on an app to see each of its windows live, with its title. Click one to bring it forward, or close it with its X. Clicking an app with several windows shows them so you can choose. Off, a label names the app and a click goes to its next window.",
                            paneX, ref py, paneW, s.TaskbarLiveHoverPreviews, "tb-previews", contentTheme, 96.0f, tbOn,
                            () =>
                            {
                                s.TaskbarLiveHoverPreviews = !s.TaskbarLiveHoverPreviews;
                                AuxiliaryWindows.UpdateBottomTaskbar(_state);
                                NotifyChanged();
                            });

                        FlatToggleRow(
                            "Windows key + number opens the taskbar's apps",
                            "Win+1 to Win+9, and Win+0, bring forward the app at that place on OpenPixel's taskbar.",
                            paneX, ref py, paneW, s.TaskbarWinNumberHotkeys, "tb-winnum", contentTheme, 68.0f, tbOn,
                            () =>
                            {
                                s.TaskbarWinNumberHotkeys = !s.TaskbarWinNumberHotkeys;
                                NotifyChanged();
                            });
                        break;
                    }

                    case SettingsCategory.Accessibility:
                    {
                        Section("CONTRAST", paneX, ref py, contentTheme);
                        float textH = CardHeight(ToggleRowH);
                        Card(py, textH, paneX, paneW, cardBg, hairline);
                        float cy = py + 14.0f;
                        ToggleRow("Higher contrast", "Stronger borders and adaptive ink (adjust Font size in Appearance)", paneX + 16, ref cy, paneW - 32,
                            s.HigherContrast, "contrast", contentTheme,
                            () => { s.HigherContrast = !s.HigherContrast; NotifyChanged(); });
                        py += textH + 20.0f;

                        Section("ANIMATION ACCESSIBILITY", paneX, ref py, contentTheme);
                        float motionH = CardHeight(ToggleRowH, SliderH);
                        Card(py, motionH, paneX, paneW, cardBg, hairline);
                        cy = py + 14.0f;
                        ToggleRow("Reduce motion", "Snap transitions without spring bounce", paneX + 16, ref cy, paneW - 32,
                            s.ReduceMotion, "reducemotion", contentTheme,
                            () => { s.ReduceMotion = !s.ReduceMotion; NotifyChanged(); });
                        Slider("Notice duration", $"{s.NoticeDurationSec:F1}s", paneX + 16, ref cy, paneW - 32,
                            (s.NoticeDurationSec - 1.0f) / 9.0f, "noticedur", contentTheme,
                            n => { s.NoticeDurationSec = Math.Clamp(1.0f + n * 9.0f, 1.0f, 10.0f); NotifyChanged(); });
                        py += motionH + 20.0f;
                        break;
                    }

                    case SettingsCategory.Panels:
                    {
                        Section("NOTIFICATIONS, VOLUME & CLIPBOARD", paneX, ref py, contentTheme);
                        ToggleCard("Notifications in the island", "New notifications appear in the island and stay in one list", paneX, ref py, paneW,
                            s.NotificationsInIsland, "notifisland", cardBg, hairline, contentTheme,
                            () => { s.NotificationsInIsland = !s.NotificationsInIsland; NotifyChanged(); });
                        ToggleCard("Clock timestamps in notifications", "Show 14:32 instead of relative time", paneX, ref py, paneW,
                            s.ClockTimestampsInNotifications, "timestamps", cardBg, hairline, contentTheme,
                            () => { s.ClockTimestampsInNotifications = !s.ClockTimestampsInNotifications; NotifyChanged(); });
                        ToggleCard("Volume in the island", "Show volume level in the island popup", paneX, ref py, paneW,
                            s.VolumeInIsland, "volisland", cardBg, hairline, contentTheme,
                            () => { s.VolumeInIsland = !s.VolumeInIsland; NotifyChanged(); });
                        ToggleCard("Clipboard history", "Remember what you copy so you can paste it again locally", paneX, ref py, paneW,
                            s.ClipboardHistoryEnabled, "cliphist", cardBg, hairline, contentTheme,
                            () => { s.ClipboardHistoryEnabled = !s.ClipboardHistoryEnabled; NotifyChanged(); });

                        py += 8.0f;
                        Section("EXCLUDED NOTIFICATION APPS", paneX, ref py, contentTheme);
                        s.ExcludedNotificationApps ??= new List<string>();
                        if (IsRowVisible(py, 44.0f))
                        {
                            _renderer.DrawTextStr("Block notifications from specific apps (e.g. Discord, Chrome, Slack)",
                                new RectangleF(paneX, py + 8, paneW - 120, 20), 9.6f, false, contentTheme.TextMuted);
                            AccentButton("+ Add app", paneX + paneW - 108, py + 2, 108, contentTheme, () =>
                            {
                                string app = TextPromptForm.Ask("Exclude notification app",
                                    "Enter the app name to mute in OpenPixel notifications (e.g. Discord, Slack, Chrome):", "");
                                if (!string.IsNullOrWhiteSpace(app))
                                {
                                    string clean = app.Trim();
                                    if (!s.ExcludedNotificationApps.Exists(x => x.Equals(clean, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        s.ExcludedNotificationApps.Add(clean);
                                        NotifyChanged();
                                    }
                                }
                            });
                        }
                        py += 44.0f;
                        if (s.ExcludedNotificationApps.Count == 0)
                        {
                            if (IsRowVisible(py, 26.0f))
                                _renderer.DrawTextStr("No excluded apps yet — all notifications are shown.", new RectangleF(paneX, py + 2, paneW, 20), 9.4f, false, contentTheme.TextFaint);
                            py += 28.0f;
                        }
                        else
                        {
                            for (int ei = 0; ei < s.ExcludedNotificationApps.Count; ei++)
                            {
                                string exApp = s.ExcludedNotificationApps[ei];
                                if (IsRowVisible(py, 36.0f))
                                {
                                    _renderer.DrawTextStr(exApp, new RectangleF(paneX + 4, py + 6, paneW - 96, 20), 10.6f, true, contentTheme.TextPrimary);
                                    int capEi = ei;
                                    SmallButton("Remove", paneX + paneW - 84, py + 2, 80, contentTheme, () =>
                                    {
                                        if (capEi >= 0 && capEi < s.ExcludedNotificationApps.Count)
                                        {
                                            s.ExcludedNotificationApps.RemoveAt(capEi);
                                            NotifyChanged();
                                        }
                                    });
                                    _renderer.DrawLine(paneX, py + 34, paneX + paneW, py + 34, Color.FromArgb(18, 255, 255, 255), 1.0f);
                                }
                                py += 36.0f;
                            }
                        }
                        break;
                    }

                    case SettingsCategory.Widgets:
                    {
                        Section("WIDGETS", paneX, ref py, contentTheme);
                        s.IslandWidgets ??= new List<string> { "calendar", "focus", "weather", "stats" };
                        FlatToggleRow(
                            "Individual widget tabs in the notch",
                            "Give each widget its own full-size tab/page inside the Widgets panel instead of grouping 4 into a 2x2 grid.",
                            paneX, ref py, paneW, s.WidgetsTabbedMode, "wtabs-mode", contentTheme, 56.0f, true, () =>
                            {
                                s.WidgetsTabbedMode = !s.WidgetsTabbedMode;
                                NotifyChanged();
                            });
                        FlatToggleRow(
                            "Per-wallpaper widget layouts",
                            "Remember different widget positions and theme for each wallpaper. Turn off to keep the same layout across all wallpapers.",
                            paneX, ref py, paneW, s.PerWallpaperWidgetLayouts, "wperwall-mode", contentTheme, 56.0f, true, () =>
                            {
                                s.PerWallpaperWidgetLayouts = !s.PerWallpaperWidgetLayouts;
                                NotifyChanged();
                            });
                        float introH = Math.Max(26.0f, 22.0f * UiScale * (UiScale > 1.15f ? 1.85f : 1.15f));
                        _renderer.DrawTextStr(
                            $"{s.IslandWidgets.Count} of 4 on the island. Click a widget to add or remove it; pin any widget (including Custom date) to your desktop.",
                            new RectangleF(paneX, py, paneW, introH), 10.0f, false, contentTheme.TextMuted, noWrap: false);
                        py += introH + 6.0f;

                        RenderIslandWidgetCardsGrid(paneX, ref py, paneW, s, contentTheme);

                        py += 14.0f;
                        Section("WIDGET STYLE", paneX, ref py, contentTheme);
                        int dcScale = Math.Clamp(s.DayClockScalePercent, 50, 200);
                        FlatSliderRow("Desktop widget size", null, $"{dcScale}%", paneX, ref py, paneW, (dcScale - 50.0f) / 150.0f, "dc-size", contentTheme, n =>
                        {
                            s.DayClockScalePercent = Math.Clamp((int)MathF.Round(50.0f + n * 150.0f), 50, 200);
                            AuxiliaryWindows.ApplyDayClockSettings(_state);
                            NotifyChanged();
                        });

                        RenderDayClockColorWheelRow(paneX, ref py, paneW, s, contentTheme);
                        break;
                    }

                    case SettingsCategory.Wallpaper:
                    {
                        Section("DESKTOP WALLPAPER PICKER", paneX, ref py, contentTheme);
                        // Russian labels and buttons are wider: the buttons move under the text.
                        bool ruPicker = Localization.IsRussian;
                        if (IsRowVisible(py, ruPicker ? 104.0f : 68.0f))
                        {
                            string wpKey = string.IsNullOrWhiteSpace(s.HotkeyWallpaperPicker) ? "Ctrl+Alt+W" : s.HotkeyWallpaperPicker;
                            _renderer.DrawTextStr("Interactive home screen picker", new RectangleF(paneX, py + 4, ruPicker ? paneW : paneW - 290, 20), 11.4f, true, contentTheme.TextPrimary);
                            _renderer.DrawTextStr($"Floating carousel · Shortcut: {wpKey} (←/→, Enter, Esc)",
                                new RectangleF(paneX, py + 24, ruPicker ? paneW : paneW - 290, 32), 9.2f, false, contentTheme.TextMuted, noWrap: false);
                            float wpBtnX = ruPicker ? paneX : paneX + paneW - 282;
                            float wpBtnY = ruPicker ? py + 62.0f : py + 12.0f;
                            AccentButton("Open picker", wpBtnX, wpBtnY, ruPicker ? 124.0f : 96.0f, contentTheme, IslandMainForm.ToggleWallpaperPicker);
                            SmallButton("Hotkey", wpBtnX + (ruPicker ? 130.0f : 102.0f), wpBtnY + 1.0f, ruPicker ? 132.0f : 86.0f, contentTheme, () =>
                            {
                                string next = TextPromptForm.Ask("Wallpaper picker shortcut",
                                    "Global hotkey (e.g. Ctrl+Alt+W, Alt+W, F9):", wpKey);
                                if (!string.IsNullOrWhiteSpace(next))
                                {
                                    s.HotkeyWallpaperPicker = next.Trim();
                                    IslandMainForm.ReRegisterGlobalHotkeys();
                                    NotifyChanged();
                                }
                            });
                            SmallButton("Folder", wpBtnX + (ruPicker ? 268.0f : 194.0f), wpBtnY + 1.0f, 84, contentTheme, () => FeatureActions.PickWallpaperFolder(_state));
                        }
                        py += ruPicker ? 106.0f : 70.0f;

                        Section("LIVE WALLPAPER", paneX, ref py, contentTheme);
                        FlatToggleRow(
                            "Play a live wallpaper",
                            "A video of your own plays behind the desktop icons. It plays only while you can see the desktop, on battery too: it pauses under windows and in games, and lets its memory go when nobody has seen it for a minute.",
                            paneX, ref py, paneW, s.LiveVideoWallpaperEnabled, "wp-play", contentTheme, 92.0f, true,
                            () =>
                            {
                                s.LiveVideoWallpaperEnabled = !s.LiveVideoWallpaperEnabled;
                                AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                                NotifyChanged();
                            });

                        // Video file picker row (extra top clearance so description never clips against divider above)
                        py += 8.0f;
                        {
                            float leftW = paneW - 256.0f;
                            _renderer.DrawTextStr("Video", new RectangleF(paneX, py + 4, leftW, 20), 11.4f, true, contentTheme.TextPrimary);
                            _renderer.DrawTextStr(
                                "MP4, MOV, MKV, WebM, WMV or AVI from your own files. It plays without sound, decoded by the graphics card. A video the size of your screen, at 30 frames a second, costs the least.",
                                new RectangleF(paneX, py + 28, leftW, 60), 9.5f, false, contentTheme.TextMuted, noWrap: false);

                            string fileLabel = string.IsNullOrWhiteSpace(s.LiveVideoWallpaperPath)
                                ? "No video chosen"
                                : Path.GetFileName(s.LiveVideoWallpaperPath);
                            var btnRect = new RectangleF(paneX + paneW - 134, py + 28, 134, 30);
                            _renderer.DrawTextStr(fileLabel, new RectangleF(btnRect.X - 118, py + 33, 110, 20), 9.6f, false, contentTheme.TextMuted, hAlign: StringAlignment.Far);

                            float btnHov = GetHover("wp-choose", _renderer.IsHovered(btnRect, _mouseX, _mouseY));
                            _renderer.FillRoundedRect(btnRect, 15, Mix(Color.FromArgb(255, 16, 16, 18), Color.FromArgb(255, 28, 28, 32), btnHov));
                            _renderer.DrawRoundedRect(btnRect, 15, Mix(Color.FromArgb(255, 48, 48, 54), Color.FromArgb(255, 84, 84, 92), btnHov), 1.0f);
                            _renderer.DrawTextStr("Choose a video...", btnRect, 9.8f, true, contentTheme.TextPrimary, hAlign: StringAlignment.Center);
                            if (ControlVisible(btnRect))
                            {
                                _renderer.AddHitRegion("wp-choose", btnRect, () =>
                                {
                                    using var dialog = new OpenFileDialog
                                    {
                                        Title = "Choose a video wallpaper",
                                        Filter = "Video files (*.mp4;*.mov;*.mkv;*.webm;*.wmv;*.avi)|*.mp4;*.mov;*.mkv;*.webm;*.wmv;*.avi|All files (*.*)|*.*",
                                        CheckFileExists = true
                                    };
                                    if (dialog.ShowDialog() == DialogResult.OK)
                                    {
                                        s.MonitorVideoWallpapers?.Clear();
                                        s.LiveVideoWallpaperPath = dialog.FileName;
                                        s.LiveVideoWallpaperEnabled = true;
                                        AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                                        if (s.SyncWallpaperToLockScreen) WallpaperService.SyncToWindowsLockScreen(_state, dialog.FileName);
                                        NotifyChanged();
                                        RenderNow();
                                    }
                                });
                            }

                            py += 92.0f;
                            _renderer.DrawLine(paneX, py, paneX + paneW, py, Color.FromArgb(255, 30, 30, 32), 1.0f);
                            py += 12.0f;

                            string status = !s.LiveVideoWallpaperEnabled
                                ? "Off."
                                : string.IsNullOrWhiteSpace(s.LiveVideoWallpaperPath)
                                    ? "Ready — choose a video to start."
                                    : $"Playing {Path.GetFileName(s.LiveVideoWallpaperPath)}.";
                            _renderer.DrawTextStr(status, new RectangleF(paneX, py, paneW, 20), 9.6f, false, contentTheme.TextMuted);
                            py += 30.0f;
                        }

                        FlatToggleRow(
                            "Pause wallpaper under maximized windows",
                            "Automatically pauses live video decoding when a game or maximized app covers that display.",
                            paneX, ref py, paneW, s.PauseVideoWallpaperWhenCovered, "wpcovered", contentTheme, 66.0f, true,
                            () =>
                            {
                                s.PauseVideoWallpaperWhenCovered = !s.PauseVideoWallpaperWhenCovered;
                                NotifyChanged();
                            });

                        Section("COLORS", paneX, ref py, contentTheme);
                        float hueDeg = Math.Clamp(s.WallpaperHue, -180.0f, 180.0f);
                        FlatSliderRow(
                            "Hue",
                            "Turns every color of the video around the color wheel: 180 makes blue orange.",
                            $"{(int)MathF.Round(hueDeg)}\u00B0",
                            paneX, ref py, paneW, (hueDeg + 180.0f) / 360.0f, "wp-hue", contentTheme, n =>
                            {
                                s.WallpaperHue = MathF.Round(-180.0f + n * 360.0f);
                                AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                                NotifyChanged();
                            });

                        float satPct = Math.Clamp(s.WallpaperSaturation, 0.0f, 200.0f);
                        FlatSliderRow(
                            "Saturation",
                            "Less color to the left, more to the right. 100 is the video as it was made.",
                            $"{(int)MathF.Round(satPct)}%",
                            paneX, ref py, paneW, satPct / 200.0f, "wp-sat", contentTheme, n =>
                            {
                                s.WallpaperSaturation = MathF.Round(n * 200.0f);
                                AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                                NotifyChanged();
                            });

                        float brightOffset = Math.Clamp(s.WallpaperBrightness - 100.0f, -100.0f, 100.0f);
                        FlatSliderRow(
                            "Brightness",
                            "Darker below 0, lighter above it.",
                            $"{(int)MathF.Round(brightOffset)}",
                            paneX, ref py, paneW, (brightOffset + 100.0f) / 200.0f, "wp-bright", contentTheme, n =>
                            {
                                s.WallpaperBrightness = Math.Clamp(MathF.Round(n * 200.0f), 0.0f, 200.0f);
                                AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                                NotifyChanged();
                            });

                        float contrastPct = Math.Clamp(s.WallpaperContrast, 0.0f, 200.0f);
                        FlatSliderRow(
                            "Contrast",
                            "Lower softens highlights and shadows; 100 is original contrast.",
                            $"{(int)MathF.Round(contrastPct)}%",
                            paneX, ref py, paneW, contrastPct / 200.0f, "wp-contrast", contentTheme, n =>
                            {
                                s.WallpaperContrast = MathF.Round(n * 200.0f);
                                AuxiliaryWindows.UpdateLiveVideoWallpaper(_state);
                                NotifyChanged();
                            });
                        break;
                    }

                    case SettingsCategory.LockScreen:
                    {
                        void ApplyLockWidgets()
                        {
                            s.SyncWallpaperToLockScreen = true;
                            ConfigManager.SaveAtomic(_state);
                            WallpaperService.SyncCurrentWallpaperToLockScreen(_state);
                            NotifyChanged();
                        }

                        Section("LOCK SCREEN LAYOUT (DRAG WIDGETS TO MOVE)", paneX, ref py, contentTheme);
                        // Interactive 16:9 drag-and-drop canvas for real Windows Lock Screen widgets
                        {
                            float canvasW = Math.Min(paneW, 460.0f);
                            float canvasH = canvasW * 9.0f / 16.0f;
                            var canvasRect = new RectangleF(paneX, py, canvasW, canvasH);
                            _lockCanvasRect = canvasRect;
                            _lockCanvasCards.Clear();

                            if (IsRowVisible(py, canvasH + 10.0f))
                            {
                                _renderer.FillRoundedRect(canvasRect, 14.0f, Color.FromArgb(255, 16, 20, 30));
                                _renderer.DrawRoundedRect(canvasRect, 14.0f, Color.FromArgb(65, 255, 255, 255), 1.0f);
                                // Subtle Windows lock screen clock placeholder at top-center
                                _renderer.DrawTextStr(DateTime.Now.ToString(s.Use24HourClock ? "HH:mm" : "h:mm"),
                                    new RectangleF(canvasRect.X, canvasRect.Y + 14.0f, canvasRect.Width, 34.0f),
                                    24.0f, true, Color.FromArgb(110, 255, 255, 255), hAlign: StringAlignment.Center);
                                _renderer.DrawTextStr(DateTime.Now.ToString("dddd, MMMM d"),
                                    new RectangleF(canvasRect.X, canvasRect.Y + 46.0f, canvasRect.Width, 16.0f),
                                    9.2f, false, Color.FromArgb(85, 255, 255, 255), hAlign: StringAlignment.Center);

                                var activeCards = new List<(string Id, string Title, string Value, float W, float H)>();
                                float wScale = Math.Clamp(s.LockScreenWidgetScalePercent, 70, 150) / 100.0f;
                                float cw = Math.Clamp(116.0f * wScale, 82.0f, canvasW * 0.45f);
                                float ch = Math.Clamp(38.0f * wScale, 28.0f, canvasH * 0.30f);
                                if (s.LockScreenWidgetWeather) activeCards.Add(("weather", "WEATHER", $"{s.WeatherTempC}°C · {s.WeatherCondition}", cw, ch));
                                if (s.LockScreenWidgetDate) activeCards.Add(("date", "TODAY", DateTime.Now.ToString("ddd, MMM d"), cw, ch));
                                if (s.LockScreenWidgetStats) activeCards.Add(("stats", "SYSTEM", $"CPU {(int)_state.Telemetry.CpuPercent}% · RAM {(int)_state.Telemetry.RamPercent}%", cw, ch));
                                if (!string.IsNullOrWhiteSpace(s.LockScreenCustomNote)) activeCards.Add(("note", "NOTE", s.LockScreenCustomNote.Trim(), cw, ch));

                                s.LockScreenWidgetCoords ??= new Dictionary<string, float[]>();
                                Color cardTextCol = Color.FromArgb(s.LockScreenTextColorArgb == 0 ? Color.White.ToArgb() : s.LockScreenTextColorArgb);
                                int gAlpha = Math.Clamp((int)(Math.Clamp(s.LockScreenGlassOpacity, 10, 95) * 2.2f), 28, 225);

                                for (int idx = 0; idx < activeCards.Count; idx++)
                                {
                                    var c = activeCards[idx];
                                    if (!s.LockScreenWidgetCoords.TryGetValue(c.Id, out float[] norm) || norm == null || norm.Length < 2)
                                    {
                                        norm = new[] { 0.06f, Math.Clamp(0.88f - idx * 0.22f, 0.08f, 0.92f) };
                                        s.LockScreenWidgetCoords[c.Id] = norm;
                                    }
                                    float cx = canvasRect.X + Math.Clamp(norm[0], 0.0f, 1.0f) * Math.Max(1.0f, canvasW - c.W);
                                    float cy = canvasRect.Y + Math.Clamp(norm[1], 0.0f, 1.0f) * Math.Max(1.0f, canvasH - c.H);
                                    var cr = new RectangleF(cx, cy, c.W, c.H);
                                    _lockCanvasCards.Add((c.Id, cr));

                                    bool isDrag = _draggingLockWidgetId == c.Id;
                                    _renderer.FillRoundedRect(cr, 10.0f, Color.FromArgb(gAlpha, 22, 26, 36));
                                    _renderer.DrawRoundedRect(cr, 10.0f, isDrag ? contentTheme.Accent : Color.FromArgb(95, 255, 255, 255), isDrag ? 1.8f : 1.0f);
                                    _renderer.DrawTextStr(c.Title, new RectangleF(cr.X + 8, cr.Y + 4, cr.Width - 16, 12), 7.2f, true, Color.FromArgb(185, cardTextCol.R, cardTextCol.G, cardTextCol.B));
                                    _renderer.DrawTextStr(c.Value, new RectangleF(cr.X + 8, cr.Y + 16, cr.Width - 16, cr.Height - 20), 8.8f, true, cardTextCol);
                                }

                                if (activeCards.Count == 0)
                                {
                                    _renderer.DrawTextStr("Enable widgets below, then drag them anywhere here",
                                        new RectangleF(canvasRect.X + 12, canvasRect.Bottom - 34, canvasRect.Width - 24, 24),
                                        9.2f, false, Color.FromArgb(145, 220, 224, 232), hAlign: StringAlignment.Center);
                                }
                            }
                            py += canvasH + 12.0f;
                        }

                        Section("LOCK SCREEN WIDGETS & STYLE", paneX, ref py, contentTheme);
                        ToggleCard("Sync wallpaper to Windows Lock Screen", "Apply your wallpaper + positioned glass widgets to the real Windows Lock Screen", paneX, ref py, paneW,
                            s.SyncWallpaperToLockScreen, "ls-syncwp", cardBg, hairline, contentTheme,
                            () =>
                            {
                                s.SyncWallpaperToLockScreen = !s.SyncWallpaperToLockScreen;
                                ConfigManager.SaveAtomic(_state);
                                if (s.SyncWallpaperToLockScreen) WallpaperService.SyncCurrentWallpaperToLockScreen(_state);
                                NotifyChanged();
                            });
                        ToggleCard("Weather widget", "Live local temperature, condition, and high/low", paneX, ref py, paneW,
                            s.LockScreenWidgetWeather, "ls-w-weather", cardBg, hairline, contentTheme,
                            () => { s.LockScreenWidgetWeather = !s.LockScreenWidgetWeather; ApplyLockWidgets(); });
                        ToggleCard("Date & weekday widget", "Crisp glass card with weekday and full date", paneX, ref py, paneW,
                            s.LockScreenWidgetDate, "ls-w-date", cardBg, hairline, contentTheme,
                            () => { s.LockScreenWidgetDate = !s.LockScreenWidgetDate; ApplyLockWidgets(); });
                        ToggleCard("System stats widget", "CPU, RAM, PC name, and battery level", paneX, ref py, paneW,
                            s.LockScreenWidgetStats, "ls-w-stats", cardBg, hairline, contentTheme,
                            () => { s.LockScreenWidgetStats = !s.LockScreenWidgetStats; ApplyLockWidgets(); });

                        int lsScale = Math.Clamp(s.LockScreenWidgetScalePercent, 70, 150);
                        Slider("Widget size", $"{lsScale}%", paneX, ref py, paneW, (lsScale - 70.0f) / 80.0f, "ls-w-scale", contentTheme, n =>
                        {
                            s.LockScreenWidgetScalePercent = Math.Clamp((int)MathF.Round(70.0f + n * 80.0f), 70, 150);
                            NotifyChanged();
                        });
                        int lsOp = Math.Clamp(s.LockScreenGlassOpacity, 10, 95);
                        Slider("Glass opacity", $"{lsOp}%", paneX, ref py, paneW, (lsOp - 10.0f) / 85.0f, "ls-w-opacity", contentTheme, n =>
                        {
                            s.LockScreenGlassOpacity = Math.Clamp((int)MathF.Round(10.0f + n * 85.0f), 10, 95);
                            NotifyChanged();
                        });

                        Color[] lsColors = { Color.White, Color.FromArgb(255, 165, 222, 255), Color.FromArgb(255, 255, 214, 128), Color.FromArgb(255, 148, 255, 198), Color.FromArgb(255, 255, 168, 206) };
                        string[] lsColorNames = { "White", "Ice", "Amber", "Mint", "Rose" };
                        int lsColIdx = Math.Max(0, Array.FindIndex(lsColors, c => c.ToArgb() == s.LockScreenTextColorArgb));
                        Segmented("Widget text color", "Color of text inside Lock Screen glass cards", paneX, ref py, paneW,
                            lsColorNames, lsColIdx, "ls-w-col", contentTheme, i =>
                            {
                                s.LockScreenTextColorArgb = lsColors[i].ToArgb();
                                ApplyLockWidgets();
                            });

                        string noteSub = string.IsNullOrWhiteSpace(s.LockScreenCustomNote)
                            ? "Short quote or reminder on your lock screen"
                            : $"Current: \"{s.LockScreenCustomNote}\"";
                        ActionPill("Custom lock screen note", noteSub, "Edit note", paneX, ref py, paneW, "ls-w-note", contentTheme, () =>
                        {
                            string next = TextPromptForm.Ask("Custom lock screen note", "Enter a short note (leave blank to hide):", s.LockScreenCustomNote ?? "");
                            if (next != null) { s.LockScreenCustomNote = next.Trim(); ApplyLockWidgets(); }
                        });
                        ActionPill("Apply layout to Windows Lock Screen", "Save current widget positions, size, and opacity to your real lock screen", "Apply now", paneX, ref py, paneW, "ls-apply-now", contentTheme, ApplyLockWidgets);

                        Section("WELCOME MESSAGE", paneX, ref py, contentTheme);
                        ToggleCard("Welcome message on boot & unlock", "Clean \"Good Morning / Afternoon\" message in the top notch (off by default)", paneX, ref py, paneW,
                            s.BootGreetingEnabled, "ls-boot", cardBg, hairline, contentTheme,
                            () => { s.BootGreetingEnabled = !s.BootGreetingEnabled; ConfigManager.SaveAtomic(_state); NotifyChanged(); });
                        break;
                    }

                    case SettingsCategory.Calls:
                    {
                        Section("MICROPHONE", paneX, ref py, contentTheme);
                        ToggleCard("Global Ctrl+Alt+M mute notice", "Red microphone banner in the top notch", paneX, ref py, paneW,
                            s.ShowGlobalMuteNotice, "micnotice", cardBg, hairline, contentTheme,
                            () => { s.ShowGlobalMuteNotice = !s.ShowGlobalMuteNotice; NotifyChanged(); });
                        ToggleCard("Top-left green mic indicator", "Show the green/red mic status dot on the top left of the notch", paneX, ref py, paneW,
                            s.ShowMicIndicatorDot, "micdot", cardBg, hairline, contentTheme,
                            () => { s.ShowMicIndicatorDot = !s.ShowMicIndicatorDot; NotifyChanged(); });
                        bool netTabOn = s.PinnedNotchWidgets != null && s.PinnedNotchWidgets.Exists(w => string.Equals(w, "netspeed", StringComparison.OrdinalIgnoreCase));
                        ToggleCard("Network Speed tab in notch", "Show a live Download / Upload speed tab on the top bar of the notch", paneX, ref py, paneW,
                            netTabOn, "nettab", cardBg, hairline, contentTheme,
                            () =>
                            {
                                _state.TogglePinnedNotchWidget("netspeed");
                                ConfigManager.SaveAtomic(_state);
                                NotifyChanged();
                            });
                        ToggleCard("Top voice waveform bar", "Show live microphone animation on the resting notch (click X on the pill to dismiss)", paneX, ref py, paneW,
                            s.ShowVoiceWaveBar, "voicewavebar", cardBg, hairline, contentTheme,
                            () => { s.ShowVoiceWaveBar = !s.ShowVoiceWaveBar; NotifyChanged(); });
                        ToggleCard("USB device popups", "Show a brief toast when a physical USB device is plugged in or removed", paneX, ref py, paneW,
                            s.ShowUsbPopups, "usbpopups", cardBg, hairline, contentTheme,
                            () => { s.ShowUsbPopups = !s.ShowUsbPopups; NotifyChanged(); });
                        ToggleCard("Replace Windows desktop notifications", "Show desktop toasts in the top notch and hide the native Windows banner", paneX, ref py, paneW,
                            s.ReplaceWindowsToasts, "replacewintoasts", cardBg, hairline, contentTheme,
                            () => { s.ReplaceWindowsToasts = !s.ReplaceWindowsToasts; NotifyChanged(); });
                        py += 10.0f;
                        _renderer.DrawLine(paneX, py, paneX + paneW, py, hairline, 1.0f);
                        py += 14.0f;
                        Section("STREAMING & CAPTURE", paneX, ref py, contentTheme);
                        ToggleCard("Movable stream chat drawer", "Live Twitch and YouTube chat overlay", paneX, ref py, paneW,
                            s.StreamChatEnabled, "streamchat", cardBg, hairline, contentTheme, () =>
                            {
                                s.StreamChatEnabled = !s.StreamChatEnabled;
                                _state.ChatDrawerVisible = s.StreamChatEnabled;
                                AuxiliaryWindows.UpdateDrawers(_state);
                                ConfigManager.SaveAtomic(_state);
                                NotifyChanged();
                            });
                        ToggleCard("OBS recording pill", "Live recording timer while OBS records", paneX, ref py, paneW,
                            s.ShowObsRecPill, "obspill", cardBg, hairline, contentTheme,
                            () => { s.ShowObsRecPill = !s.ShowObsRecPill; NotifyChanged(); });
                        break;
                    }

                    case SettingsCategory.Streaming:
                    {
                        Section("CHAT & CAPTURE", paneX, ref py, contentTheme);
                        ToggleCard("Movable stream chat drawer", "Live Twitch and YouTube chat overlay", paneX, ref py, paneW,
                            s.StreamChatEnabled, "streamchat", cardBg, hairline, contentTheme, () =>
                            {
                                s.StreamChatEnabled = !s.StreamChatEnabled;
                                _state.ChatDrawerVisible = s.StreamChatEnabled;
                                AuxiliaryWindows.UpdateDrawers(_state);
                                ConfigManager.SaveAtomic(_state);
                                NotifyChanged();
                            });
                        ToggleCard("OBS recording pill", "Live recording timer while OBS records", paneX, ref py, paneW,
                            s.ShowObsRecPill, "obspill", cardBg, hairline, contentTheme,
                            () => { s.ShowObsRecPill = !s.ShowObsRecPill; NotifyChanged(); });
                        break;
                    }

                    case SettingsCategory.Gaming:
                    {
                        Section("FULLSCREEN GAME OVERLAY", paneX, ref py, contentTheme);
                        ToggleCard("Enable game overlay", "Off hides OpenPixel completely in fullscreen games", paneX, ref py, paneW,
                            s.GameOverlayMasterEnabled, "overlay", cardBg, hairline, contentTheme, () =>
                            {
                                s.GameOverlayMasterEnabled = !s.GameOverlayMasterEnabled;
                                if (!s.GameOverlayMasterEnabled) s.GameOverlayMode = GameOverlayMode.OffHideCompletely;
                                else if (s.GameOverlayMode == GameOverlayMode.OffHideCompletely) s.GameOverlayMode = GameOverlayMode.SlimStrip;
                                NotifyChanged();
                            });

                        float modeH = CardHeight(SegH, HairH, ToggleRowH);
                        Card(py, modeH, paneX, paneW, cardBg, hairline);
                        float cy = py + 14.0f;
                        Segmented("Mode", "Hide, slim telemetry strip, or normal", paneX + 16, ref cy, paneW - 32,
                            new[] { "Off / Hide", "Slim strip", "Normal" }, (int)s.GameOverlayMode, "overlaymode", contentTheme, idx =>
                            {
                                s.GameOverlayMode = (GameOverlayMode)idx;
                                s.GameOverlayMasterEnabled = s.GameOverlayMode != GameOverlayMode.OffHideCompletely;
                                NotifyChanged();
                            });
                        Hairline(paneX + 16, cy, paneW - 32, hairline, contentTheme); cy += HairH;
                        ToggleRow("Strip background", "Disable for lightweight numbers only", paneX + 16, ref cy, paneW - 32,
                            s.GameStripShowBackground, "stripbg", contentTheme,
                            () => { s.GameStripShowBackground = !s.GameStripShowBackground; NotifyChanged(); });
                        py += modeH + 20.0f;

                        Section("GAME DETECTION", paneX, ref py, contentTheme);
                        ActionPill("Mark the app in front as not a game",
                            "A browser, Explorer, a chat app or Office is never a game. Mark the app in front to remember it.",
                            "Mark", paneX, ref py, paneW, "notgame", contentTheme, () =>
                            {
                                string exe = WindowsSystemHooks.GetForegroundExeName();
                                if (string.IsNullOrWhiteSpace(exe)) return;
                                s.GameRulesBlockList ??= new List<string>();
                                bool known = false;
                                foreach (string rule in s.GameRulesBlockList)
                                {
                                    if (string.Equals(System.IO.Path.GetFileName(rule), exe, StringComparison.OrdinalIgnoreCase))
                                    {
                                        known = true;
                                        break;
                                    }
                                }
                                if (!known) s.GameRulesBlockList.Add(exe);
                                SkiaLiquidGlass.InvalidateBackdrop();
                                NotifyChanged();
                            });
                        py += 8.0f;
                        break;
                    }

                    case SettingsCategory.AiAgents:
                    {
                        Section("CODING AGENT MONITOR", paneX, ref py, contentTheme);
                        float agentH = CardHeight(26.0f, 50.0f, 42.0f);
                        Card(py, agentH, paneX, paneW, cardBg, hairline);
                        float cy = py + 14.0f;
                        _renderer.DrawTextStr("Claude Code, Codex, Antigravity, Hermes, OpenClaw & Free Buff", new RectangleF(paneX + 16, cy, paneW - 32, 22), 11.5f, true, contentTheme.TextPrimary);
                        cy += 26.0f;
                        _renderer.DrawTextStr("Connected via NotchAI \u00B7 Monitors local CLI agents and the loopback API.\nNotifies you when an agent finishes or needs input.",
                            new RectangleF(paneX + 16, cy, paneW - 32, 42), 10.5f, false, contentTheme.TextMuted, noWrap: false);
                        cy += 50.0f;
                        AccentButton("Simulate AI alert", paneX + 16, cy, 180, contentTheme, () =>
                        {
                            WindowsSystemHooks.UpsertAgentSession(_state, "NotchAI", "Task ready for review", "Needs input", 94, true, true);
                            long nowMs = ConfigManager.GetTickMs();
                            lock (_state.SyncRoot)
                            {
                                _state.ToastPopupType = TopPopupType.AgentNudge;
                                _state.ToastAppName = "NotchAI";
                                _state.ToastTitle = "NotchAI finished";
                                _state.ToastSubtitle = "Task ready for review";
                                _state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                                _state.ToastIsReminder = false;
                                _state.ToastStartMs = nowMs;
                                _state.ToastExpireMs = nowMs + 3800;
                                _state.ToastActive = true;
                                _state.Notifications.Insert(0, new NotificationItem
                                {
                                    Id = nowMs,
                                    AppName = "NotchAI",
                                    Title = "NotchAI finished",
                                    Body = "Task ready for review",
                                    TimeStr = DateTime.Now.ToString(_state.Settings.Use24HourClock ? "HH:mm" : "h:mm tt"),
                                    RelativeStr = "now",
                                    AccentColor = Color.FromArgb(255, 48, 209, 88),
                                    ProcessId = 0,
                                    TargetUrl = ""
                                });
                                if (_state.Notifications.Count > 24) _state.Notifications.RemoveAt(_state.Notifications.Count - 1);
                            }
                            WindowsSystemHooks.RequestUiWake();
                            NotifyChanged();
                        });
                        py += agentH + 16.0f;
                        break;
                    }

                    case SettingsCategory.Tools:
                    {
                        Section("PC DECK & PHONE APP", paneX, ref py, contentTheme);
                        string deckDesc = _state.IsNetworkPrivate
                            ? $"Private Wi-Fi \u00B7 {_state.LocalPrivateIp}:{s.PcDeckTlsPort} \u00B7 code {_state.ActivePairingCode}"
                            : "Switch the Windows Wi-Fi profile to Private to enable PC Deck";
                        ToggleCard("PC Deck (local Wi-Fi remote)", deckDesc, paneX, ref py, paneW,
                            s.PcDeckEnabled, "pcdeck", cardBg, hairline, contentTheme, () =>
                            {
                                if (LocalNetworkServers.DetectPrivateNetworkAndLocalIp(_state))
                                {
                                    s.PcDeckEnabled = !s.PcDeckEnabled;
                                    if (s.PcDeckEnabled) LocalNetworkServers.GenerateTwoMinutePairingCode(_state);
                                    LocalNetworkServers.ApplyDeckEnabled(_state);
                                }
                                NotifyChanged();
                            });

                        bool hasPairedPhone = _state.PairedDeckDevices != null && _state.PairedDeckDevices.Count > 0;
                        if (s.PcDeckEnabled && _state.IsNetworkPrivate && (!hasPairedPhone || _forceShowPairingQr))
                        {
                            Card(py, 180.0f, paneX, paneW, cardBg, hairline);
                            string qrPayload = LocalNetworkServers.BuildDeckPairingQrPayload(_state);
                            _renderer.DrawQrCode(qrPayload, paneX + 16, py + 16, 148, Color.FromArgb(255, 12, 12, 14), Color.FromArgb(255, 239, 237, 232));
                            float deckTextX = paneX + 180;
                            float deckTextW = paneW - 196;
                            _renderer.DrawTextStr($"Pairing code \u00B7 2 min", new RectangleF(deckTextX, py + 16, deckTextW, 16), 9.0f, true, contentTheme.TextFaint, mono: true);
                            _renderer.DrawTextStr(_state.ActivePairingCode, new RectangleF(deckTextX, py + 32, deckTextW, 30), 19.0f, true, contentTheme.Accent, mono: true);
                            _renderer.DrawTextStr("Scan with OpenPixel Deck on the same Wi-Fi", new RectangleF(deckTextX, py + 64, deckTextW, 18), 10.0f, false, contentTheme.TextMuted);
                            _renderer.DrawTextStr($"TLS pinned \u00B7 {_state.PairedDeckDevices.Count} phone(s)", new RectangleF(deckTextX, py + 82, deckTextW, 18), 9.5f, false, contentTheme.TextFaint);

                            SmallButton("New code", deckTextX, py + 106, 96, contentTheme, () =>
                            {
                                LocalNetworkServers.GenerateTwoMinutePairingCode(_state);
                                RenderNow();
                            });
                            SmallButton("Revoke all", deckTextX + 104, py + 106, 96, contentTheme, () =>
                            {
                                _state.PairedDeckDevices.Clear();
                                _forceShowPairingQr = false;
                                RenderNow();
                            });
                            py += 188.0f;
                        }
                        else if (s.PcDeckEnabled && hasPairedPhone)
                        {
                            ActionPill("Phone connected", $"{_state.PairedDeckDevices.Count} paired device(s) · TLS pinned on local Wi-Fi",
                                "Pair another", paneX, ref py, paneW, "deck-pair-more", contentTheme, () =>
                                {
                                    LocalNetworkServers.GenerateTwoMinutePairingCode(_state);
                                    _forceShowPairingQr = true;
                                    RenderNow();
                                });
                        }

                        // Stream Deck App (.exe) & Custom PNG Icon Manager as a clean collapsible dropdown
                        py += 6.0f;
                        CollapsibleHeader("STREAM DECK KEYS (PHONE APPS)", "streamdeck", _streamDeckExpanded, paneX, ref py, paneW, contentTheme,
                            () => { _streamDeckExpanded = !_streamDeckExpanded; _toggleTarget["dd-anim-streamdeck"] = _streamDeckExpanded ? 1.0f : 0.0f; RequestRender(); });
                        float sdAnim = GetDropdownAnim("streamdeck", _streamDeckExpanded);
                        if (sdAnim > 0.01f)
                        {
                        float sdStart = py;
                        float sdSavedOp = _renderer.Opacity;
                        _renderer.Opacity = sdSavedOp * sdAnim;
                        for (int slotIdx = 0; slotIdx < 6; ++slotIdx)
                        {
                            int capSlot = slotIdx;
                            var slot = _state.LauncherSlots[slotIdx];
                            string slotLabel = !string.IsNullOrEmpty(slot.TargetPath) ? slot.Label : string.Format(Localization.T("Slot {0} (Empty)"), slotIdx + 1);
                            string slotSub = !string.IsNullOrEmpty(slot.IconPath)
                                ? $"{Path.GetFileName(slot.TargetPath)} \u00B7 Icon: {Path.GetFileName(slot.IconPath)}"
                                : (!string.IsNullOrEmpty(slot.TargetPath) ? Path.GetFileName(slot.TargetPath) : "Pick an .exe and optional .png icon");

                            _renderer.DrawTextStr(slotLabel, new RectangleF(paneX + 4, py + 4, paneW - 236, 18), 11.0f, true, contentTheme.TextPrimary);
                            _renderer.DrawTextStr(slotSub, new RectangleF(paneX + 4, py + 22, paneW - 236, 15), 9.0f, false, contentTheme.TextMuted);

                            SmallButton("Pick .exe", paneX + paneW - 224, py + 7, 74, contentTheme, () =>
                            {
                                using var dlg = new OpenFileDialog
                                {
                                    Title = $"Choose app for Deck Slot {capSlot + 1}",
                                    Filter = "Apps (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|All files (*.*)|*.*",
                                    CheckFileExists = true
                                };
                                if (dlg.ShowDialog() == DialogResult.OK)
                                {
                                    _state.LauncherSlots[capSlot].TargetPath = dlg.FileName;
                                    _state.LauncherSlots[capSlot].Label = Path.GetFileNameWithoutExtension(dlg.FileName);
                                    ConfigManager.SyncLauncherSlotsToSettings(_state);
                                    NotifyChanged();
                                }
                            });
                            SmallButton("Pick .png", paneX + paneW - 144, py + 7, 74, contentTheme, () =>
                            {
                                using var dlg = new OpenFileDialog
                                {
                                    Title = $"Choose PNG icon for Deck Slot {capSlot + 1}",
                                    Filter = "PNG / Image (*.png;*.jpg;*.ico)|*.png;*.jpg;*.jpeg;*.ico|All files (*.*)|*.*",
                                    CheckFileExists = true
                                };
                                if (dlg.ShowDialog() == DialogResult.OK)
                                {
                                    _state.LauncherSlots[capSlot].IconPath = dlg.FileName;
                                    ConfigManager.SyncLauncherSlotsToSettings(_state);
                                    NotifyChanged();
                                }
                            });
                            SmallButton("Clear", paneX + paneW - 64, py + 7, 60, contentTheme, () =>
                            {
                                _state.LauncherSlots[capSlot].TargetPath = "";
                                _state.LauncherSlots[capSlot].IconPath = "";
                                _state.LauncherSlots[capSlot].Label = "+ Add";
                                ConfigManager.SyncLauncherSlotsToSettings(_state);
                                NotifyChanged();
                            });
                            _renderer.DrawLine(paneX, py + 44, paneX + paneW, py + 44, Color.FromArgb(18, 255, 255, 255), 1.0f);
                            py += 46.0f;
                        }
                        _renderer.Opacity = sdSavedOp;
                        py = sdStart + (py - sdStart) * sdAnim;
                        }
                        py += 10.0f;
                        _renderer.DrawLine(paneX, py, paneX + paneW, py, hairline, 1.0f);
                        py += 14.0f;

                        // AI AGENTS section merged below Phone
                        Section("AI AGENTS MONITOR", paneX, ref py, contentTheme);
                        {
                            float agentH = CardHeight(26.0f, 44.0f, 42.0f);
                            Card(py, agentH, paneX, paneW, cardBg, hairline);
                            float cyAi = py + 14.0f;
                            BrandLogo.Draw(_renderer.G, new RectangleF(paneX + 16, cyAi + 1, 20, 20));
                            _renderer.DrawTextStr("Claude Code, Codex, Antigravity, Hermes, OpenClaw & Free Buff", new RectangleF(paneX + 44, cyAi, paneW - 60, 22), 11.2f, true, contentTheme.TextPrimary);
                            cyAi += 26.0f;
                            _renderer.DrawTextStr("Monitors local CLI agents and notifies you when an agent finishes or needs input.",
                                new RectangleF(paneX + 16, cyAi, paneW - 32, 34), 10.0f, false, contentTheme.TextMuted, noWrap: false);
                            cyAi += 42.0f;
                            AccentButton("Simulate AI alert", paneX + 16, cyAi, 180, contentTheme, () =>
                            {
                                WindowsSystemHooks.UpsertAgentSession(_state, "OpenPixel", "Task ready for review", "Needs input", 94, true, true);
                                long nowMs = ConfigManager.GetTickMs();
                                lock (_state.SyncRoot)
                                {
                                    _state.ToastPopupType = TopPopupType.AgentNudge;
                                    _state.ToastAppName = "OpenPixel";
                                    _state.ToastTitle = "Agent finished";
                                    _state.ToastSubtitle = "Task ready for review";
                                    _state.ToastAccent = Color.FromArgb(255, 48, 209, 88);
                                    _state.ToastStartMs = nowMs;
                                    _state.ToastExpireMs = nowMs + 3800;
                                    _state.ToastActive = true;
                                }
                                WindowsSystemHooks.RequestUiWake();
                                NotifyChanged();
                            });
                            py += agentH + 16.0f;
                        }
                        break;
                    }

                    case SettingsCategory.Keys:
                    {
                        Section("QUICK START (RAYCAST-STYLE LAUNCHER)", paneX, ref py, contentTheme);
                        FlatToggleRow(
                            "Enable Quick Start",
                            "Rust-accelerated instant app launcher, calculator, unit converter, clipboard search, and window commands following your OpenPixel theme. Default shortcut: Alt + Space.",
                            paneX, ref py, paneW, s.QuickStartEnabled, "qs-enable", contentTheme, 74.0f, true,
                            () =>
                            {
                                s.QuickStartEnabled = !s.QuickStartEnabled;
                                NotifyChanged();
                                IslandMainForm.ReRegisterGlobalHotkeys();
                            });

                        Section("GLOBAL SHORTCUTS (CLICK ANY ROW TO EDIT)", paneX, ref py, contentTheme);
                        string[] labels =
                        {
                            "Open / close island",
                            "Play / pause media",
                            "Mute microphone",
                            "Hide / show island",
                            "Screenshot",
                            "Screen color picker",
                            "Quick Start launcher",
                            "Quick Launch 1",
                            "Quick Launch 2",
                            "Quick Launch 3",
                            "Quick Launch 4",
                            "Quick Launch 5",
                            "Quick Launch 6"
                        };
                        float keysH = CardHeight(20.0f, labels.Length * 42.0f);
                        Card(py, keysH, paneX, paneW, cardBg2, hairline);
                        float ky = py + 10.0f;
                        for (int i = 0; i < labels.Length; ++i)
                        {
                            int cap = i;
                            if (i > 0) Hairline(paneX + 16, ky, paneW - 32, hairline, contentTheme);
                            var rowRect = new RectangleF(paneX + 12, ky + 3, paneW - 24, 36);
                            bool rec = _recordingShortcutIdx == i;
                            float hov = GetHover($"hk-{i}", _renderer.IsHovered(rowRect, _mouseX, _mouseY));
                            if (rec || hov > 0.01f)
                                _renderer.FillRoundedRect(rowRect, 8, rec ? Color.FromArgb(46, contentTheme.Accent.R, contentTheme.Accent.G, contentTheme.Accent.B) : Color.FromArgb((int)(16 * hov), 255, 255, 255));
                            _renderer.DrawTextStr(labels[i], new RectangleF(paneX + 20, ky + 9, paneW - 200, 24), 11.5f, false, contentTheme.TextPrimary);
                            string val = rec ? "Press keys\u2026 (Esc cancels)" : GetShortcutValue(i).Replace("+", " + ");
                            var pill = new RectangleF(paneX + paneW - 184, ky + 7, 164, 26);
                            _renderer.FillRoundedRect(pill, 8, Color.FromArgb(24, 255, 255, 255));
                            _renderer.DrawTextStr(val, pill, 10.0f, true, rec ? Color.White : contentTheme.Accent, mono: true, hAlign: StringAlignment.Center);
                            if (ControlVisible(rowRect))
                                _renderer.AddHitRegion($"hk-{i}", rowRect, () => { _recordingShortcutIdx = cap; RequestRender(); });
                            ky += 42.0f;
                        }
                        py += keysH + 14.0f;
                        ActionPill("Reset shortcuts to defaults", "Restore Ctrl+Alt+1..6 for Quick Launch and default global shortcuts", "Reset", paneX, ref py, paneW, "hk-reset", contentTheme, () =>
                        {
                            s.HotkeyOpenIsland = "Ctrl+Alt+N";
                            s.HotkeyPlayPause = "Ctrl+Alt+P";
                            s.HotkeyMuteMic = "Ctrl+Alt+M";
                            s.HotkeyHideIsland = "Ctrl+Alt+H";
                            s.HotkeyScreenshot = "Ctrl+Alt+S";
                            s.HotkeyColorPicker = "Ctrl+Alt+C";
                            s.HotkeyQuickStart = "Alt+Space";
                            s.HotkeyQuickLaunch1 = "Ctrl+Alt+1";
                            s.HotkeyQuickLaunch2 = "Ctrl+Alt+2";
                            s.HotkeyQuickLaunch3 = "Ctrl+Alt+3";
                            s.HotkeyQuickLaunch4 = "Ctrl+Alt+4";
                            s.HotkeyQuickLaunch5 = "Ctrl+Alt+5";
                            s.HotkeyQuickLaunch6 = "Ctrl+Alt+6";
                            ConfigManager.SaveAtomic(_state);
                            IslandMainForm.ReRegisterGlobalHotkeys();
                            NotifyChanged();
                        });
                        break;
                    }

                    case SettingsCategory.About:
                    {
                        _versionAnchorRect = RectangleF.Empty;
                        Section($"OPENPIXEL {AutoUpdater.CurrentVersion}", paneX, ref py, contentTheme);
                        float aboutH = CardHeight(26.0f, 56.0f, 42.0f);
                        Card(py, aboutH, paneX, paneW, cardBg, hairline);
                        float cy = py + 16.0f;
                        _renderer.DrawTextStr("OpenPixel for Windows 10 & 11", new RectangleF(paneX + 16, cy, paneW - 32, 24), 13.0f, true, contentTheme.TextPrimary);
                        cy += 26.0f;
                        _renderer.DrawTextStr("Zero accounts, zero telemetry, zero ads. Inter typeface by Rasmus Andersson (OFL).\nAndroid companion: OpenPixel Deck.", new RectangleF(paneX + 16, cy, paneW - 32, 44), 10.5f, false, contentTheme.TextMuted, noWrap: false);
                        cy += 56.0f;
                        AccentButton("Save diagnostic report", paneX + 16, cy, 200, contentTheme, () =>
                        {
                            WindowsSystemHooks.SaveDiagnosticReportToDesktop(_state);
                            NotifyChanged();
                        });
                        if (_onOpenOnboarding != null)
                        {
                            SmallButton("Run welcome setup", paneX + 228, cy, 160, contentTheme, () => _onOpenOnboarding());
                        }
                        py += aboutH + 16.0f;

                        // Translator credit. Timur Korzhavin translated the app text and
                        // gave written permission to ship it.
                        if (IsRowVisible(py, 22.0f))
                        {
                            // One credit line per language. English keeps the Russian credit,
                            // so an English install reads exactly as before.
                            string credit = Localization.ActiveCode switch
                            {
                                Localization.RussianCode => "Перевод на русский язык: Timur Korzhavin.",
                                Localization.SpanishCode => "Traducción al español: automática.",
                                Localization.FrenchCode => "Traduction française : automatique.",
                                Localization.GermanCode => "Deutsche Übersetzung: automatisch.",
                                _ => "Russian translation by Timur Korzhavin."
                            };
                            _renderer.DrawTextStr(credit,
                                new RectangleF(paneX + 2, py, paneW - 4, 22), 9.6f, false, contentTheme.TextMuted, noWrap: false);
                        }
                        py += 30.0f;

                        // ---- Versions: latest, rollback, any release, and the opt-in toggle ----
                        Section("UPDATES", paneX, ref py, contentTheme);
                        AutoUpdater.EnsureReleasesLoaded();
                        _aboutReleasesRevision = AutoUpdater.ReleasesRevision;
                        string latestTag = AutoUpdater.LatestTag;
                        string previousTag = AutoUpdater.PreviousVersionFor(_state);
                        bool hasRecordedPrevious = AutoUpdater.HasRecordedPrevious(_state);
                        bool versionsLocked = s.AutoUpdateEnabled || AutoUpdater.IsBusy;
                        if (versionsLocked) _versionDropdownOpen = false;

                        FlatToggleRow(
                            "Auto-update latest features",
                            "When off, nothing installs until you press a button below. The version menu is locked while this is on.",
                            paneX, ref py, paneW, s.AutoUpdateEnabled, "autoupdate", contentTheme, 66.0f, true,
                            () =>
                            {
                                s.AutoUpdateEnabled = !s.AutoUpdateEnabled;
                                _versionDropdownOpen = false;
                                if (s.AutoUpdateEnabled) AutoUpdater.RequestImmediateCheck();
                                NotifyChanged();
                            });

                        // Installed build and the one-click path to the newest release.
                        if (IsRowVisible(py, 38.0f))
                        {
                            _renderer.DrawTextStr("Installed v" + AutoUpdater.CurrentVersion,
                                new RectangleF(paneX, py + 11, paneW - 226, 22), 11.2f, true, contentTheme.TextPrimary);
                        }
                        string downloadLabel = AutoUpdater.IsBusy
                            ? (AutoUpdater.ProgressPercent > 0 ? $"Downloading {AutoUpdater.ProgressPercent}%" : "Preparing\u2026")
                            : "Download latest version";
                        AccentButton(downloadLabel, paneX + paneW - 210, py + 3, 210, contentTheme, () =>
                        {
                            _ = AutoUpdater.InstallVersionAsync("", _state);
                        }, !AutoUpdater.IsBusy);
                        py += 42.0f;

                        // Rollback and the full release list side by side.
                        if (IsRowVisible(py, 32.0f))
                        {
                            string rollLabel = string.IsNullOrEmpty(previousTag)
                                ? "Roll back"
                                : (hasRecordedPrevious ? "Roll back to " : "Install ") + previousTag.TrimStart('v', 'V');
                            SmallButton(rollLabel, paneX, py + 2, 196, contentTheme, () =>
                            {
                                _ = AutoUpdater.InstallVersionAsync(previousTag, _state);
                            }, !versionsLocked && !string.IsNullOrEmpty(previousTag));

                            float ddW = 196.0f;
                            var vdRect = new RectangleF(paneX + paneW - ddW, py, ddW, 32);
                            _versionAnchorRect = vdRect;
                            bool vdOn = _versionDropdownOpen && !versionsLocked;
                            float vdHov = versionsLocked ? 0.0f : GetHover("about-ver", _renderer.IsHovered(vdRect, _mouseX, _mouseY) || vdOn);
                            _renderer.FillRoundedRect(vdRect, 8, Mix(Color.FromArgb(255, 16, 16, 18), Color.FromArgb(255, 24, 24, 28), vdHov));
                            _renderer.DrawRoundedRect(vdRect, 8, Mix(Color.FromArgb(255, 44, 44, 48), Color.FromArgb(255, 76, 76, 82), vdHov), 1.0f);
                            _renderer.DrawTextStr(versionsLocked ? "Versions locked" : "Other versions",
                                new RectangleF(vdRect.X + 12, vdRect.Y, vdRect.Width - 34, vdRect.Height), 10.0f, false,
                                versionsLocked ? contentTheme.TextFaint : contentTheme.TextPrimary);
                            DrawChevronDown(vdRect.Right - 16, vdRect.Y + vdRect.Height * 0.5f,
                                versionsLocked ? contentTheme.TextFaint : Color.FromArgb(255, 164, 164, 170));
                            if (!versionsLocked && ControlVisible(vdRect))
                            {
                                _renderer.AddHitRegion("about-ver", vdRect, () =>
                                {
                                    AutoUpdater.EnsureReleasesLoaded();
                                    _versionDropdownOpen = !_versionDropdownOpen;
                                    _versionDropdownStart = 0;
                                    RenderNow();
                                });
                            }
                        }
                        py += 40.0f;

                        if (IsRowVisible(py, 26.0f))
                        {
                            string statusLine = AutoUpdater.StatusText;
                            if (string.IsNullOrWhiteSpace(statusLine))
                            {
                                if (AutoUpdater.IsBusy) statusLine = "Working\u2026";
                                else if (string.IsNullOrEmpty(latestTag)) statusLine = string.IsNullOrEmpty(AutoUpdater.LastError)
                                    ? "Reading releases\u2026"
                                    : AutoUpdater.LastError;
                                else if (AutoUpdater.IsNewerVersion(latestTag, AutoUpdater.CurrentVersion)) statusLine = latestTag + " is available to download.";
                                else if (s.AutoUpdateEnabled) statusLine = "You are on the newest release. Auto-update is on.";
                                else statusLine = "You are on the newest release. Nothing installs by itself.";
                            }
                            _renderer.DrawTextStr(statusLine, new RectangleF(paneX, py, paneW, 26), 9.2f, false, contentTheme.TextMuted, noWrap: false);
                        }
                        if (AutoUpdater.IsBusy && AutoUpdater.ProgressPercent > 0)
                        {
                            float barW = Math.Max(4.0f, paneW * Math.Clamp(AutoUpdater.ProgressPercent, 0, 100) / 100.0f);
                            _renderer.FillRoundedRect(new RectangleF(paneX, py + 22, paneW, 3.0f), 1.5f, Color.FromArgb(255, 44, 44, 48));
                            _renderer.FillRoundedRect(new RectangleF(paneX, py + 22, barW, 3.0f), 1.5f, contentTheme.Accent);
                        }
                        py += 30.0f;

                        Section("SUPPORT OPENPIXEL", paneX, ref py, contentTheme);
                        float supportH = CardHeight(40.0f, 40.0f);
                        Card(py, supportH, paneX, paneW, cardBg2, hairline);
                        float supportY = py + 16.0f;
                        _renderer.DrawTextStr(
                            "OpenPixel is free and local-first. A GitHub star is optional — it never locks or unlocks features.",
                            new RectangleF(paneX + 16, supportY, paneW - 32, 34), 10.2f, false, contentTheme.TextMuted, noWrap: false);
                        AccentButton("Star on GitHub", paneX + 16, supportY + 44.0f, 168, contentTheme, IslandMainForm.OpenGitHubPage);
                        SmallButton("Join Discord", paneX + 194, supportY + 46.0f, 140, contentTheme, () =>
                        {
                            try { Process.Start(new ProcessStartInfo("https://discord.gg/openpixel") { UseShellExecute = true }); } catch { }
                        });
                        py += supportH + 16.0f;

                        FlatToggleRow(
                            "Daily star reminder",
                            "Show one small optional reminder a day. Turn it off anytime; nothing is locked either way.",
                            paneX, ref py, paneW, s.DailyStarReminder, "starreminder", contentTheme, 64.0f, true,
                            () =>
                            {
                                s.DailyStarReminder = !s.DailyStarReminder;
                                NotifyChanged();
                            });

                        // Quick Config export/reset & translation links + Apple disclaimer at the very bottom
                        py += 10.0f;
                        _renderer.DrawLine(paneX, py, paneX + paneW, py, hairline, 1.0f);
                        py += 14.0f;
                        Section("CONFIGS", paneX, ref py, contentTheme);
                        ActionPill("Open Configs manager", "Export, import, save, or share your OpenPixel look as one line of text.",
                            "Open", paneX, ref py, paneW, "about-open-cfg", contentTheme, () =>
                            {
                                _state.ActiveSettingsCat = SettingsCategory.Configs;
                                _scrollTarget = 0.0f; _scrollShown = 0.0f;
                                RequestRender();
                            });
                        py += 10.0f;
                        ActionPill("Russian translation", "Contribute or view the Russian localization site.",
                            "Open site", paneX, ref py, paneW, "about-ru-site", contentTheme, () =>
                            {
                                try { Process.Start(new ProcessStartInfo("https://github.com/AwabAbidar/OpenPixel") { UseShellExecute = true }); } catch { }
                            });
                        py += 8.0f;
                        _renderer.DrawTextStr(
                            "OpenPixel is an independent open-source project and is not affiliated with, endorsed by, or connected to Apple Inc.",
                            new RectangleF(paneX, py, paneW, 32.0f), 8.6f, false, contentTheme.TextFaint, noWrap: false);
                        py += 34.0f;
                        break;
                    }

                    case SettingsCategory.Configs:
                    {
                        _cfgNameRect = RectangleF.Empty;
                        _cfgPasteRect = RectangleF.Empty;
                        _cfgProfileRects.Clear();

                        // ---- The look as one line of text ------------------------
                        Section("YOUR LOOK", paneX, ref py, contentTheme);
                        string lookText = Configs.Export(s);
                        float lookH = CardHeight(24.0f, 176.0f, 40.0f);
                        Card(py, lookH, paneX, paneW, cardBg, hairline);
                        float cy = py + 14.0f;
                        if (IsRowVisible(cy, 24.0f))
                        {
                            string activeName = string.IsNullOrEmpty(s.ActiveProfile) ? "Built-in look" : s.ActiveProfile;
                            _renderer.DrawTextStr(activeName, new RectangleF(paneX + 16, cy, paneW - 32, 20), 11.5f, true, contentTheme.TextPrimary);
                        }
                        cy += 24.0f;
                        // Tall enough that the whole line of text is visible, not cut off.
                        var textBox = new RectangleF(paneX + 16, cy, paneW - 32, 170.0f);
                        if (IsRowVisible(textBox.Y, textBox.Height))
                        {
                            _renderer.FillRoundedRect(textBox, 10, Color.FromArgb(255, 15, 15, 17));
                            _renderer.DrawRoundedRect(textBox, 10, hairline, 1.0f);
                            _renderer.DrawTextStr(lookText,
                                new RectangleF(textBox.X + 10, textBox.Y + 8, textBox.Width - 20, textBox.Height - 14),
                                7.2f, false, Color.FromArgb(255, 216, 216, 222), mono: true, noWrap: false);
                        }
                        cy += 178.0f;
                        AccentButton("Copy config", paneX + 16, cy, 150, contentTheme, CopyConfigToClipboard);
                        DrawConfigMessage(0, paneX + 176, cy + 7, paneW - 200, contentTheme);
                        py += lookH + 16.0f;

                        // ---- Add a profile from a pasted text --------------------
                        Section("ADD A PROFILE", paneX, ref py, contentTheme);
                        float addH = CardHeight(26.0f, 38.0f, 84.0f, 42.0f);
                        Card(py, addH, paneX, paneW, cardBg, hairline);
                        float ay = py + 12.0f;
                        if (IsRowVisible(ay, 22.0f))
                            _renderer.DrawTextStr("Profile name", new RectangleF(paneX + 16, ay, paneW - 32, 20), 10.2f, false, contentTheme.TextMuted);
                        ay += 22.0f;
                        var nameRect = new RectangleF(paneX + 16, ay, Math.Min(320.0f, paneW - 32), 34.0f);
                        _cfgNameRect = nameRect;
                        DrawConfigField(nameRect, _cfgName, "For example: Sunset notch", _cfgFocus == 1, contentTheme);
                        if (ControlVisible(nameRect))
                            _renderer.AddHitRegion("cfg-name", nameRect, () => { _cfgFocus = 1; RequestRender(); });
                        ay += 40.0f;
                        var pasteRect = new RectangleF(paneX + 16, ay, paneW - 32, 76.0f);
                        _cfgPasteRect = pasteRect;
                        DrawConfigField(pasteRect, _cfgPaste, "Paste a config here", _cfgFocus == 2, contentTheme, multiLine: true);
                        if (ControlVisible(pasteRect))
                            _renderer.AddHitRegion("cfg-paste", pasteRect, () => { _cfgFocus = 2; RequestRender(); });
                        ay += 84.0f;
                        SmallButton("Paste", paneX + 16, ay, 84, contentTheme, PasteConfigFromClipboard);
                        AccentButton("Add profile", paneX + 108, ay, 140, contentTheme, AddProfileFromFields);
                        DrawConfigMessage(1, paneX + 258, ay + 7, paneW - 282, contentTheme);
                        py += addH + 16.0f;

                        // ---- Profiles --------------------------------------------
                        Section("PROFILES", paneX, ref py, contentTheme);
                        if (s.Profiles == null || s.Profiles.Count == 0)
                        {
                            if (IsRowVisible(py, 24.0f))
                                _renderer.DrawTextStr("No profiles yet. Paste a config above.",
                                    new RectangleF(paneX + 2, py, paneW - 4, 24), 10.2f, false, contentTheme.TextMuted, noWrap: false);
                            py += 30.0f;
                        }
                        else
                        {
                            for (int i = 0; i < s.Profiles.Count; ++i)
                            {
                                ConfigProfile profile = s.Profiles[i];
                                // Two lines: the name on top, the four actions under it. The pane
                                // is too narrow for a name and four buttons on one line.
                                float rowH = 78.0f + (Localization.IsRussian ? 6.0f : 0.0f);
                                var row = new RectangleF(paneX, py, paneW, rowH);
                                _cfgProfileRects.Add(row);
                                if (!IsRowVisible(row.Y, row.Height)) { py += rowH + 4.0f; continue; }

                                bool active = string.Equals(s.ActiveProfile, profile.Name, StringComparison.OrdinalIgnoreCase);
                                float rowHover = GetHover($"cfgrow-{i}", _renderer.IsHovered(row, _mouseX, _mouseY));
                                if (rowHover > 0.01f || active)
                                    _renderer.FillRoundedRect(new RectangleF(row.X - 6, row.Y, row.Width + 12, row.Height - 2), 9,
                                        Color.FromArgb(active ? 26 : (int)(14 * rowHover), 255, 255, 255));

                                // Each button is wide enough for the longest translation.
                                float useW = 68.0f;
                                float copyW = 92.0f;
                                float renameW = 102.0f;
                                float deleteW = 86.0f;
                                float btnGap = 6.0f;
                                float btnY = row.Y + 42.0f;
                                float deleteX = row.Right - deleteW;
                                float renameX = deleteX - renameW - btnGap;
                                float copyX = renameX - copyW - btnGap;
                                float useX = copyX - useW - btnGap;

                                bool renaming = _cfgFocus == 3 && _cfgRenameIdx == i;
                                if (renaming)
                                {
                                    var renameRect = new RectangleF(row.X + 4, row.Y + 6, row.Width - 16.0f, 30.0f);
                                    DrawConfigField(renameRect, _cfgRenameText, "Profile name", true, contentTheme);
                                    if (ControlVisible(renameRect))
                                        _renderer.AddHitRegion("cfg-rename-field", renameRect, () => { _cfgFocus = 3; RequestRender(); });
                                }
                                else
                                {
                                    float chipW = active ? 76.0f : 0.0f;
                                    _renderer.DrawTextStr(profile.Name,
                                        new RectangleF(row.X + 8, row.Y + 10, Math.Max(40.0f, row.Width - 24.0f - chipW), 20),
                                        11.5f, true, contentTheme.TextPrimary);
                                    if (active)
                                    {
                                        var chip = new RectangleF(row.Right - chipW, row.Y + 11, chipW - 8.0f, 15.0f);
                                        _renderer.FillRoundedRect(chip, 7.5f, Color.FromArgb(40, contentTheme.Accent.R, contentTheme.Accent.G, contentTheme.Accent.B));
                                        _renderer.DrawTextStr("In use", chip, 8.0f, true, contentTheme.Accent, hAlign: StringAlignment.Center);
                                    }
                                }

                                int capIdx = i;
                                string capName = profile.Name;
                                SmallButton("Use", useX, btnY, useW, contentTheme, () => UseProfileByName(capName), !active);
                                SmallButton("Copy", copyX, btnY, copyW, contentTheme, () => CopyProfileToClipboard(capName));
                                if (renaming)
                                {
                                    AccentButton("Save", renameX, btnY, renameW, contentTheme, CommitRename);
                                }
                                else
                                {
                                    SmallButton("Rename", renameX, btnY, renameW, contentTheme, () =>
                                    {
                                        _cfgRenameIdx = capIdx;
                                        _cfgRenameText = capName;
                                        _cfgFocus = 3;
                                        RequestRender();
                                    });
                                }
                                SmallButton("Delete", deleteX, btnY, deleteW, contentTheme, () => DeleteProfileByName(capName), true);
                                py += rowH + 4.0f;
                            }
                        }
                        break;
                    }
                }

                float totalContentBottom = (py - _contentOriginY) + viewTop;
                _maxScroll = Math.Max(0.0f, totalContentBottom - (viewBottom - 28.0f));
                if (_scrollTarget > _maxScroll) _scrollTarget = _maxScroll;
                if (_scrollShown > _maxScroll) _scrollShown = _maxScroll;
                if (!searchActive && !string.IsNullOrEmpty(_pendingScrollQuery))
                {
                    _pendingScrollQuery = "";
                    _pendingScrollFallbackTitle = "";
                }
                _renderer.G.Restore(clipState);

                // Slim scroll indicator
                if (_maxScroll > 1.0f)
                {
                    float trackTop = viewTop + 2.0f;
                    float trackH = viewH - 4.0f;
                    float thumbH = Math.Max(36.0f, trackH * (viewH / (viewH + _maxScroll)));
                    float thumbY = trackTop + (trackH - thumbH) * (_maxScroll <= 0.0f ? 0.0f : Math.Clamp(_scrollShown / _maxScroll, 0.0f, 1.0f));
                    _renderer.FillRoundedRect(new RectangleF(LW - 12, thumbY, 3.0f, thumbH), 1.5f,
                        Color.FromArgb((int)(90 * Math.Max(_scrollBarFade, 0.35f)), 255, 255, 255));
                }

                // Floating language dropdown menu (rendered above clip)
                if (_langDropdownOpen && _state.ActiveSettingsCat == SettingsCategory.General && !_langAnchorRect.IsEmpty)
                {
                    RenderLanguageDropdownPopup(_langAnchorRect);
                }
                if (_versionDropdownOpen && _state.ActiveSettingsCat == SettingsCategory.About && !_versionAnchorRect.IsEmpty)
                {
                    RenderVersionDropdownPopup(_versionAnchorRect);
                }
                RenderInfoTooltip();

                _renderer.EndLayeredFrame(Handle, Location, (byte)Math.Clamp((int)MathF.Round(254.0f * _windowReveal), 0, 254));
            }
        }

        private bool _previewResting = false;
        private bool _previewPlaying = true;
        private float _previewProgress = 0.46f;
        private int _previewTrackIdx = 0;
        private static readonly (string Title, string Artist)[] _previewTracks =
        {
            ("Neon Harbor", "Kavi Rao"),
            ("Midnight Glass", "Solara"),
            ("After Rain", "Milo Vance")
        };

        private void RenderAppearancePreview(float x, float w, float y, ThemeSpec theme, AppSettings settings)
        {
            // Deep navy-to-violet wallpaper backdrop matching the Settings reference preview
            var banner = new RectangleF(x, y, w, 144.0f);
            using (var bGrad = new LinearGradientBrush(banner, Color.FromArgb(255, 24, 48, 98), Color.FromArgb(255, 86, 30, 94), 16.0f))
            {
                bGrad.InterpolationColors = new ColorBlend
                {
                    Colors = new[]
                    {
                        Color.FromArgb(255, 24, 52, 108),
                        Color.FromArgb(255, 44, 44, 96),
                        Color.FromArgb(255, 92, 32, 98)
                    },
                    Positions = new[] { 0.0f, 0.52f, 1.0f }
                };
                using var bPath = _renderer.CreateIslandOrNotchPath(banner.X, banner.Y, banner.Width, banner.Height, 14.0f, 0.0f, EdgePlacement.TopCenter);
                _renderer.G.FillPath(bGrad, bPath);
            }
            _renderer.DrawRoundedRect(banner, 14.0f, Color.FromArgb(28, 255, 255, 255), 1.0f);

            // Smooth spring-interpolated geometry between Resting pill and Open island
            float openT = Math.Clamp(_previewOpenAnim, 0.0f, 1.0f);
            float notch = settings.Shape == IslandShape.Notch ? 1.0f : 0.0f;
            float pillW = 148.0f * Math.Clamp(settings.PillSizePercent / 100.0f, 0.8f, 1.25f);
            float pillH = 28.0f;
            float openW = Math.Min(w - 28.0f, 360.0f * Math.Clamp(settings.OpenSizePercent / 100.0f, 0.85f, 1.15f));
            float openH = 104.0f;
            float hudW = pillW + (openW - pillW) * openT;
            float hudH = pillH + (openH - pillH) * openT;
            float hudX = x + (w - hudW) * 0.5f;
            float hudY = y + (settings.Shape == IslandShape.Notch ? 0.0f : 7.0f);
            float rad = Math.Min(hudH * 0.5f, (14.0f + 10.0f * openT) * Math.Clamp(settings.CornerRadiusScale, 0.25f, 1.0f));

            var hudRect = new RectangleF(hudX, hudY, hudW, hudH);
            float hudHover = GetHover("preview-hud", _renderer.IsHovered(hudRect, _mouseX, _mouseY));

            // Desktop icon silhouettes visible when resting
            if (openT < 0.75f)
            {
                int iconA = (int)((1.0f - openT) * 190);
                _renderer.FillRoundedRect(new RectangleF(x + 14, y + 20, 22, 22), 5.0f, Color.FromArgb(iconA / 2, 160, 175, 210));
                _renderer.FillRoundedRect(new RectangleF(x + 12, y + 46, 26, 3.0f), 1.5f, Color.FromArgb(iconA / 2, 220, 225, 240));
                _renderer.FillRoundedRect(new RectangleF(x + 48, y + 20, 22, 22), 5.0f, Color.FromArgb(iconA, 215, 168, 72));
                _renderer.FillRoundedRect(new RectangleF(x + 46, y + 46, 26, 3.0f), 1.5f, Color.FromArgb(iconA / 2, 220, 225, 240));
            }

            // Real-time themed & glass-blur-reactive island surface
            using GraphicsPath path = _renderer.CreateIslandOrNotchPath(hudX, hudY, hudW, hudH, rad, notch, EdgePlacement.TopCenter);
            int glassAlpha = theme.IsGlass
                ? Math.Clamp((int)(130 + (settings.GlassBlurRadius / 40.0f) * 85), 110, 225)
                : theme.Fill.A;
            Color fillCol = theme.IsGlass
                ? Color.FromArgb(glassAlpha, theme.Fill.R, theme.Fill.G, theme.Fill.B)
                : theme.Fill;
            using (var fill = new SolidBrush(fillCol)) _renderer.G.FillPath(fill, path);

            // Subtle specular glass sheen reflecting live blur/hover
            if (theme.IsGlass || settings.Theme == SurfaceTheme.Acrylic)
            {
                var sheenState = _renderer.G.Save();
                _renderer.G.SetClip(path, CombineMode.Intersect);
                using var sheen = new LinearGradientBrush(
                    new RectangleF(hudX, hudY, hudW, Math.Max(4f, hudH * 0.5f)),
                    Color.FromArgb(Math.Clamp((int)(28 + 18 * hudHover), 0, 255), 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255), 90.0f);
                _renderer.G.FillRectangle(sheen, hudX, hudY, hudW, hudH * 0.5f);
                _renderer.G.Restore(sheenState);
            }
            using (var edge = new Pen(Mix(theme.Edge, theme.Accent, hudHover * 0.35f), 1.1f)) _renderer.G.DrawPath(edge, path);

            Color activeAccent = settings.AccentColorArgb != 0 ? Color.FromArgb(settings.AccentColorArgb) : theme.Accent;
            bool isPlayingNow = _state.Media.HasSession ? _state.Media.IsPlaying : _previewPlaying;

            if (openT < 0.45f)
            {
                // Resting pill face — clicking opens the preview smoothly!
                _renderer.FillRoundedRect(new RectangleF(hudX + 10, hudY + 6, 16, 16), 4.0f, Color.FromArgb(255, 232, 92, 96));
                for (int b = 0; b < 4; ++b)
                {
                    float bh = isPlayingNow ? (4.0f + 6.0f * MathF.Abs(MathF.Sin(_previewTimeSec * 4.4f + b * 1.1f))) : 4.0f;
                    _renderer.FillRoundedRect(new RectangleF(hudX + hudW - 28 + b * 4.5f, hudY + hudH * 0.5f - bh * 0.5f, 3.0f, bh), 1.0f, activeAccent);
                }
                _renderer.AddHitRegion("preview-pill-click", hudRect, () => { _previewResting = false; RequestRender(); });
            }
            else
            {
                // Expanded interactive island card
                string[] icons = { "music", "globe", "bell", "message-circle", "folder", "clipboard", "layout-grid", "sliders-horizontal", "headphones", "settings" };
                float iconY = hudY + 14.0f;
                float iconLeft = hudX + 24.0f;
                float iconRight = hudX + hudW - 40.0f;
                float gap = (iconRight - iconLeft) / (icons.Length - 1);
                for (int i = 0; i < icons.Length; ++i)
                {
                    Color iconColor = i == 0 ? theme.TextPrimary : theme.TextFaint;
                    _renderer.DrawLucideIcon(icons[i], iconLeft + i * gap, iconY, 11.0f, iconColor, 1.4f);
                }
                _renderer.FillRoundedRect(new RectangleF(iconLeft - 2.0f, hudY + 24.0f, 4.0f, 2.5f), 1.2f, activeAccent);

                var art = new RectangleF(hudX + 18.0f, hudY + 34.0f, 46.0f, 46.0f);
                if (_state.Media.HasSession && _state.Media.AlbumArt is Bitmap albumArt)
                {
                    try { _renderer.G.DrawImage(albumArt, art); }
                    catch { _renderer.FillRoundedRect(art, 8.0f, Color.FromArgb(255, 75, 73, 102)); }
                }
                else
                {
                    using (var artGrad = new LinearGradientBrush(art, Color.FromArgb(255, 255, 106, 61), Color.FromArgb(255, 58, 15, 92), 90.0f))
                        _renderer.G.FillRectangle(artGrad, art);
                    _renderer.FillCircle(art.X + 23.0f, art.Y + 21.0f, 10.5f, Color.FromArgb(255, 255, 209, 102));
                    _renderer.FillRoundedRect(new RectangleF(art.X + 8, art.Y + 30, 30, 3), 1.5f, Color.FromArgb(255, 58, 15, 92));
                    _renderer.FillRoundedRect(new RectangleF(art.X + 11, art.Y + 36, 24, 2), 1.0f, Color.FromArgb(255, 58, 15, 92));
                }

                string title = _state.Media.HasSession && !string.IsNullOrWhiteSpace(_state.Media.Title)
                    ? _state.Media.Title : _previewTracks[_previewTrackIdx].Title;
                string artist = _state.Media.HasSession && !string.IsNullOrWhiteSpace(_state.Media.Artist)
                    ? _state.Media.Artist : _previewTracks[_previewTrackIdx].Artist;
                _renderer.DrawTextStr(title, new RectangleF(hudX + 74, hudY + 38, Math.Max(80, hudW * 0.42f), 20), 13.0f, true, theme.TextPrimary);
                _renderer.DrawTextStr(artist, new RectangleF(hudX + 74, hudY + 58, Math.Max(80, hudW * 0.42f), 17), 10.8f, false, Color.FromArgb(255, 240, 156, 174));

                float controlsX = hudX + hudW - 90.0f;
                float controlsY = hudY + 56.0f;
                var prevR = new RectangleF(controlsX - 11, controlsY - 11, 22, 22);
                var playR = new RectangleF(controlsX + 15, controlsY - 13, 26, 26);
                var nextR = new RectangleF(controlsX + 43, controlsY - 11, 22, 22);
                float pHov = GetHover("preview-play", _renderer.IsHovered(playR, _mouseX, _mouseY));
                if (pHov > 0.02f) _renderer.FillRoundedRect(playR, 8.0f, Color.FromArgb((int)(36 * pHov), 255, 255, 255));
                _renderer.DrawLucideIcon("skip-back", controlsX, controlsY, 13.5f, theme.TextMuted, 1.7f);
                _renderer.DrawLucideIcon(isPlayingNow ? "pause" : "play", controlsX + 28, controlsY, 18.0f, theme.TextPrimary, 1.9f);
                _renderer.DrawLucideIcon("skip-forward", controlsX + 54, controlsY, 13.5f, theme.TextMuted, 1.7f);
                _renderer.AddHitRegion("preview-media-previous", prevR, () =>
                {
                    if (_state.Media.HasSession) WindowsSystemHooks.MediaPreviousTrack(_state);
                    else { _previewTrackIdx = (_previewTrackIdx + _previewTracks.Length - 1) % _previewTracks.Length; _previewProgress = 0.12f; RequestRender(); }
                });
                _renderer.AddHitRegion("preview-media-toggle", playR, () =>
                {
                    if (_state.Media.HasSession) WindowsSystemHooks.MediaTogglePlayPause(_state);
                    else { _previewPlaying = !_previewPlaying; RequestRender(); }
                });
                _renderer.AddHitRegion("preview-media-next", nextR, () =>
                {
                    if (_state.Media.HasSession) WindowsSystemHooks.MediaNextTrack(_state);
                    else { _previewTrackIdx = (_previewTrackIdx + 1) % _previewTracks.Length; _previewProgress = 0.08f; RequestRender(); }
                });

                float progressX = hudX + 18.0f;
                float progressY = hudY + 90.0f;
                float progressW = hudW - 36.0f;
                _renderer.FillRoundedRect(new RectangleF(progressX, progressY, progressW, 3.0f), 1.5f, Color.FromArgb(48, 255, 255, 255));
                float progress = _state.Media.HasSession && _state.Media.DurationSec > 0.0
                    ? (float)Math.Clamp(_state.Media.PositionSec / _state.Media.DurationSec, 0.0, 1.0)
                    : _previewProgress;
                float fillW = Math.Clamp(progressW * progress, 4.0f, progressW);
                Color barCol = settings.AccentColorArgb != 0 ? activeAccent : Color.FromArgb(255, 255, 118, 128);
                if (settings.ProgressBar == OpenPixel.Core.ProgressBarStyle.Simple)
                {
                    _renderer.FillRoundedRect(new RectangleF(progressX, progressY, fillW, 3.0f), 1.5f, barCol);
                }
                else
                {
                    for (int i = 0; i < 22; ++i)
                    {
                        float px = progressX + fillW * i / 22.0f;
                        float py = progressY + 1.5f + (isPlayingNow ? MathF.Sin(_previewTimeSec * 3.8f + i * 0.72f) * 1.6f : 0.0f);
                        if (px <= progressX + fillW) _renderer.FillCircle(px, py, 1.6f, barCol);
                    }
                }
                _renderer.FillCircle(progressX + fillW, progressY + 1.5f, 3.5f, Color.White);
                _renderer.AddHitRegion("preview-media-seek", new RectangleF(progressX, progressY - 8.0f, progressW, 19.0f), null, norm =>
                {
                    if (_state.Media.HasSession && _state.Media.DurationSec > 0.1)
                        WindowsSystemHooks.SeekMediaPosition(_state, norm * _state.Media.DurationSec);
                    else
                    {
                        _previewProgress = Math.Clamp(norm, 0.0f, 1.0f);
                        RequestRender();
                    }
                });
            }

            _renderer.DrawTextStr("Live interactive preview — click pill, play, skip, scrub, or change theme.", new RectangleF(x + 12, y + 118, w - 134, 20), 9.6f, false, Color.FromArgb(215, 239, 237, 232));
            var pillBg = new RectangleF(x + w - 114, y + 115, 104, 23);
            _renderer.FillRoundedRect(pillBg, 11.5f, Color.FromArgb(190, 11, 11, 12));
            var restBtn = new RectangleF(pillBg.X + 2, pillBg.Y + 2, 50, 19);
            var openBtn = new RectangleF(pillBg.X + 52, pillBg.Y + 2, 50, 19);
            float slideX = restBtn.X + (openBtn.X - restBtn.X) * openT;
            _renderer.FillRoundedRect(new RectangleF(slideX, restBtn.Y, restBtn.Width, restBtn.Height), 9.5f, Color.White);

            _renderer.DrawTextStr("Resting", restBtn, 9.5f, _previewResting, _previewResting ? Color.FromArgb(255, 11, 11, 12) : Color.FromArgb(205, 239, 237, 232), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr("Open", openBtn, 9.5f, !_previewResting, !_previewResting ? Color.FromArgb(255, 11, 11, 12) : Color.FromArgb(205, 239, 237, 232), hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("appearance-preview-resting", restBtn, () => { _previewResting = true; RequestRender(); });
            _renderer.AddHitRegion("appearance-preview-open", openBtn, () => { _previewResting = false; RequestRender(); });
        }

        private void AccentPalette(float x, ref float y, float w, ThemeSpec theme, int selectedArgb, Action<int> onSelect)
        {
            _renderer.DrawTextStr("Accent", new RectangleF(x, y + 2, 160, 20), 11.5f, true, theme.TextPrimary);
            _renderer.DrawTextStr("Highlight color across the island", new RectangleF(x, y + 20, 180, 14), 9.0f, false, theme.TextFaint);

            float left = x + 190.0f;
            var themeChip = new RectangleF(left, y + 4, 38, 24);
            bool themeSelected = selectedArgb == 0;
            _renderer.FillRoundedRect(themeChip, 12.0f, themeSelected ? theme.TextPrimary : Color.FromArgb(18, 255, 255, 255));
            _renderer.DrawTextStr("Theme", themeChip, 8.3f, true,
                themeSelected ? ThemeSpec.AdaptiveInkForBackground(theme.TextPrimary) : theme.TextMuted,
                hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("accent-theme", themeChip, () => onSelect(0));

            for (int i = 0; i < AccentChoices.Length; ++i)
            {
                float cx = left + 54.0f + i * 27.0f;
                var swatch = new RectangleF(cx, y + 5.0f, 20.0f, 20.0f);
                bool selected = selectedArgb == AccentChoices[i].ToArgb();
                if (selected) _renderer.DrawCircle(swatch.X + 10.0f, swatch.Y + 10.0f, 9.0f, theme.TextPrimary, 1.4f);
                _renderer.FillCircle(swatch.X + 10.0f, swatch.Y + 10.0f, selected ? 6.6f : 7.5f, AccentChoices[i]);
                int color = AccentChoices[i].ToArgb();
                _renderer.AddHitRegion($"accent-color-{i}", swatch, () => onSelect(color));
            }
            y += SegH;
        }

        private float _viewTop = 0.0f;
        private float _viewBottom = 0.0f;

        private bool ControlVisible(RectangleF r) => r.Bottom >= _viewTop - 2.0f && r.Top <= _viewBottom + 2.0f;

        private float CardHeight(params float[] rows)
        {
            // Russian descriptions wrap to a second line, so every row is a little taller.
            float ruExtra = Localization.IsRussian ? 12.0f : 0.0f;
            float h = 28.0f;
            foreach (float row in rows) h += row + ruExtra;
            return h;
        }

        private static string SubtitleFor(SettingsCategory cat) => cat switch
        {
            SettingsCategory.General => "Startup, performance and input",
            SettingsCategory.Accessibility => "Readability, contrast and reduced motion",
            SettingsCategory.Appearance => "Shape, size, themes and live preview",
            SettingsCategory.Island => "Placement, hover behaviour and privacy",
            SettingsCategory.Panels => "Tab behaviour and notification detail",
            SettingsCategory.Widgets => "Desktop widgets and clock format",
            SettingsCategory.Calls => "Microphone notices",
            SettingsCategory.Streaming => "Chat overlay and capture status",
            SettingsCategory.Gaming => "Fullscreen game overlay",
            SettingsCategory.AiAgents => "Local coding agent awareness",
            SettingsCategory.Tools => "PC Deck, taskbar and wallpapers",
            SettingsCategory.Keys => "Keyboard shortcuts",
            SettingsCategory.About => "Version and support",
            SettingsCategory.Configs => "Share or load a look",
            _ => ""
        };

        // --------------------------------------------------------------------
        // Controls
        // --------------------------------------------------------------------
        private bool IsRowVisible(float top, float height)
            => top + height >= _viewTop - 6.0f && top <= _viewBottom + 6.0f;

        private static bool RowMatchesSearchTarget(string label, string sub, string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;
            string hay = ((label ?? "") + " " + (sub ?? "")).Trim();
            if (hay.Length == 0) return false;
            if (hay.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            string[] words = query.Split(new[] { ' ', '(', ')', '&', '/', '-', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length == 0) return false;
            int hits = 0;
            foreach (string w in words)
            {
                if (w.Length < 2) continue;
                if (hay.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) hits++;
            }
            int needed = words.Length <= 2 ? words.Length : Math.Max(2, words.Length - 1);
            return hits >= needed;
        }

        private void TrackSearchAnchor(string label, string sub, float x, float y, float w, float h, ThemeSpec theme)
        {
            if (!string.IsNullOrEmpty(_pendingScrollQuery))
            {
                bool matched = RowMatchesSearchTarget(label, sub, _pendingScrollQuery)
                            || RowMatchesSearchTarget(label, sub, _pendingScrollFallbackTitle);
                if (matched)
                {
                    float contentY = y - _contentOriginY;
                    float targetScroll = Math.Max(0.0f, contentY - 96.0f);
                    _scrollTarget = targetScroll;
                    _scrollShown = targetScroll;
                    _highlightLabel = label ?? "";
                    _highlightUntilMs = Environment.TickCount64 + 2600;
                    _pendingScrollQuery = "";
                    _pendingScrollFallbackTitle = "";
                    if (!_animTimer.Enabled) _animTimer.Start();
                    RequestRender();
                }
            }

            if (!string.IsNullOrEmpty(_highlightLabel) &&
                string.Equals(label, _highlightLabel, StringComparison.Ordinal) &&
                _highlightUntilMs > Environment.TickCount64 &&
                IsRowVisible(y, h))
            {
                float remain = Math.Clamp((_highlightUntilMs - Environment.TickCount64) / 2600.0f, 0.0f, 1.0f);
                float alpha = MathF.Sin(remain * MathF.PI * 0.5f);
                var hlRect = new RectangleF(x - 6, y - 2, w + 12, h + 2);
                _renderer.FillRoundedRect(hlRect, 12.0f, Color.FromArgb((int)(34 * alpha), theme.Accent.R, theme.Accent.G, theme.Accent.B));
                _renderer.DrawRoundedRect(hlRect, 12.0f, Color.FromArgb((int)(190 * alpha), theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.5f);
            }
        }

        private void Section(string title, float x, ref float y, ThemeSpec theme)
        {
            TrackSearchAnchor(title, "", x, y, LogicalWidth - ContentLeft - 32.0f, 28.0f, theme);
            if (IsRowVisible(y, 28.0f))
            {
                _renderer.DrawTextStr(title, new RectangleF(x, y, 360, 14), 8.2f, false, Color.FromArgb(255, 118, 118, 124), mono: true);
                _renderer.DrawLine(x, y + 18.0f, x + (LogicalWidth - ContentLeft - 32.0f), y + 18.0f, Color.FromArgb(255, 30, 30, 32), 1.0f);
            }
            y += 28.0f;
        }

        private void FlatToggleRow(
            string title, string sub, float x, ref float y, float w,
            bool value, string key, ThemeSpec theme, float rowH, bool enabled, Action onToggle)
        {
            bool useInfoBadge = !string.IsNullOrWhiteSpace(sub) && sub.Length > 72;
            float baseH = useInfoBadge ? 44.0f : rowH;
            float scaledRowH = baseH * (1.0f + (UiScale - 1.0f) * (useInfoBadge ? 0.45f : 0.72f)) + (!useInfoBadge && Localization.IsRussian ? 12.0f : 0.0f);
            TrackSearchAnchor(title, sub, x, y, w, scaledRowH, theme);
            if (!IsRowVisible(y, scaledRowH + 8.0f))
            {
                y += scaledRowH + 8.0f;
                return;
            }
            var row = new RectangleF(x, y, w, scaledRowH);
            float hover = enabled ? GetHover($"ftog-{key}", _renderer.IsHovered(row, _mouseX, _mouseY)) : 0.0f;
            if (!enabled)
            {
                _renderer.FillRoundedRect(new RectangleF(x, y + 2, w, scaledRowH - 8), 6, Color.FromArgb(255, 19, 19, 21));
            }
            Color titleCol = enabled ? Color.FromArgb(255, 245, 245, 247) : Color.FromArgb(255, 128, 128, 134);
            Color subCol = enabled ? Color.FromArgb(255, 152, 152, 158) : Color.FromArgb(255, 92, 92, 98);

            float textX = x + (enabled ? 0 : 8);
            float textW = w - 74.0f;
            float titleH = Math.Max(20.0f, 19.0f * UiScale);
            if (useInfoBadge)
            {
                float titleY = y + (scaledRowH - titleH) * 0.5f;
                _renderer.DrawTextStr(title, new RectangleF(textX, titleY, textW - 22.0f, titleH), 11.2f, true, titleCol);
                float tw = MeasureSettingsTitleW(title, textW - 26.0f);
                DrawInfoBadge(textX + tw + 6.0f, titleY + (titleH - 14.0f) * 0.5f, sub, theme);
            }
            else
            {
                float subTop = y + 6.0f + titleH + 2.0f;
                _renderer.DrawTextStr(title, new RectangleF(textX, y + 6, textW, titleH), 11.2f, true, titleCol);
                _renderer.DrawTextStr(sub, new RectangleF(textX, subTop, textW, Math.Max(22.0f, scaledRowH - (subTop - y) - 6.0f)), 9.5f, false, subCol, noWrap: false);
            }

            const float swW = 46.0f;
            const float swH = 26.0f;
            float swX = x + w - swW - (enabled ? 0 : 6);
            float swY = y + (useInfoBadge ? (scaledRowH - swH) * 0.5f : Math.Min(20.0f, (scaledRowH - swH) * 0.42f));
            DrawSwitch(swX, swY, swW, swH, GetToggle(key, value), hover, theme, enabled);

            if (enabled && ControlVisible(row))
            {
                _renderer.AddHitRegion($"ftog-{key}", row, () =>
                {
                    onToggle();
                    _toggleTarget[key] = !value ? 1.0f : 0.0f;
                });
            }

            y += scaledRowH;
            _renderer.DrawLine(x, y, x + w, y, Color.FromArgb(255, 30, 30, 32), 1.0f);
            y += 8.0f;
        }

        private void FlatSliderRow(
            string title, string sub, string valueText, float x, ref float y, float w,
            float norm01, string key, ThemeSpec theme, Action<float> onSlide)
        {
            bool hasSub = !string.IsNullOrEmpty(sub);
            bool useInfoBadge = hasSub && sub.Length > 68;
            float rowH = ((hasSub && !useInfoBadge) ? 66.0f : 44.0f) * (1.0f + (UiScale - 1.0f) * 0.55f) + (Localization.IsRussian ? 10.0f : 0.0f);
            TrackSearchAnchor(title, sub, x, y, w, rowH, theme);
            if (!IsRowVisible(y, rowH + 8.0f))
            {
                y += rowH + 8.0f;
                return;
            }
            float leftW = Localization.IsRussian
                ? ((hasSub && !useInfoBadge) ? w * 0.55f : Math.Min(280.0f, 200.0f * UiScale))
                : ((hasSub && !useInfoBadge) ? w * 0.48f : Math.Min(220.0f, 165.0f * UiScale));
            float titleH = Math.Max(20.0f, 19.0f * UiScale);
            float titleY = y + ((hasSub && !useInfoBadge) ? 6 : (rowH - titleH) * 0.5f);

            _renderer.DrawTextStr(title, new RectangleF(x, titleY, leftW - (useInfoBadge ? 20.0f : 0.0f), titleH), 11.2f, true, Color.FromArgb(255, 245, 245, 247));
            if (useInfoBadge)
            {
                float tw = MeasureSettingsTitleW(title, leftW - 24.0f);
                DrawInfoBadge(x + tw + 6.0f, titleY + (titleH - 14.0f) * 0.5f, sub, theme);
            }
            else if (hasSub)
            {
                float subTop = y + 6.0f + titleH + 2.0f;
                _renderer.DrawTextStr(sub, new RectangleF(x, subTop, leftW, Math.Max(24.0f, rowH - (subTop - y) - 4.0f)), 9.4f, false, Color.FromArgb(255, 152, 152, 158), noWrap: false);
            }

            float valW = Math.Max(58.0f, 54.0f * UiScale);
            float trackX = x + leftW + 18.0f;
            float trackW = Math.Max(80.0f, w - leftW - valW - 28.0f);
            float trackY = y + rowH * 0.45f;

            var track = new RectangleF(trackX, trackY, trackW, 4.0f);
            _renderer.FillRoundedRect(track, 2.0f, Color.FromArgb(255, 44, 44, 48));
            float fill = Math.Clamp(norm01, 0.0f, 1.0f);
            if (fill > 0.001f)
            {
                _renderer.FillRoundedRect(new RectangleF(track.X, track.Y, Math.Max(4.0f, track.Width * fill), 4.0f), 2.0f, Color.FromArgb(255, 237, 237, 237));
            }

            float thumbCx = track.X + track.Width * fill;
            float thumbCy = track.Y + 2.0f;
            _renderer.FillCircle(thumbCx, thumbCy, 7.0f, Color.FromArgb(255, 245, 245, 247));
            float valH = Math.Max(20.0f, 18.0f * UiScale);
            _renderer.DrawTextStr(valueText, new RectangleF(x + w - valW, trackY - valH * 0.42f, valW, valH), 10.0f, false, Color.FromArgb(255, 205, 205, 210), mono: true, hAlign: StringAlignment.Far);

            var slideArea = new RectangleF(track.X - 8, trackY - 14, track.Width + 16, 30);
            if (ControlVisible(slideArea)) _renderer.AddHitRegion($"fsld-{key}", slideArea, null, onSlide);

            y += rowH;
            _renderer.DrawLine(x, y, x + w, y, Color.FromArgb(255, 30, 30, 32), 1.0f);
            y += 8.0f;
        }

        private void RenderDayClockColorWheelRow(float x, ref float y, float w, AppSettings s, ThemeSpec theme)
        {
            if (_wheelSyncArgb != s.DayClockAccentColorArgb)
            {
                Color c = Color.FromArgb(s.DayClockAccentColorArgb);
                RgbToHsv(c, out _wheelHue, out _wheelSat, out _wheelVal);
                _wheelSyncArgb = s.DayClockAccentColorArgb;
            }

            float wheelSize = 148.0f;
            float wheelX = x + w - wheelSize - 8.0f;
            float wheelY = y + 8.0f;
            _wheelRect = new RectangleF(wheelX, wheelY, wheelSize, wheelSize);

            float leftW = Math.Max(140.0f, wheelX - x - 24.0f);
            _renderer.DrawTextStr("Widget color", new RectangleF(x, wheelY + 46.0f, leftW, 20), 11.2f, true, Color.FromArgb(255, 245, 245, 247));
            _renderer.DrawTextStr("Applies to all widgets", new RectangleF(x, wheelY + 66.0f, leftW, 16), 8.6f, false, Color.FromArgb(255, 142, 142, 148));
            _renderer.DrawTextStr(
                "Pick anywhere on the wheel. The middle is white; the bar under it goes from black to full brightness.",
                new RectangleF(x, wheelY + 74.0f, leftW, 50), 9.5f, false, Color.FromArgb(255, 152, 152, 158), noWrap: false);

            EnsureWheelBitmap();
            if (_wheelBitmap != null)
            {
                _renderer.G.DrawImage(_wheelBitmap, _wheelRect);
            }
            _renderer.DrawRoundedRect(_wheelRect, wheelSize * 0.5f, Color.FromArgb(60, 255, 255, 255), 1.0f);

            // Draggable double-ring selector reticle
            float rad = _wheelSat * (wheelSize * 0.5f - 2.0f);
            float angleRad = _wheelHue * MathF.PI / 180.0f;
            float selX = _wheelRect.X + wheelSize * 0.5f + MathF.Cos(angleRad) * rad;
            float selY = _wheelRect.Y + wheelSize * 0.5f + MathF.Sin(angleRad) * rad;
            using (var darkPen = new Pen(Color.FromArgb(180, 0, 0, 0), 2.5f))
                _renderer.G.DrawEllipse(darkPen, selX - 6.5f, selY - 6.5f, 13.0f, 13.0f);
            using (var whitePen = new Pen(Color.White, 1.8f))
                _renderer.G.DrawEllipse(whitePen, selX - 6.5f, selY - 6.5f, 13.0f, 13.0f);

            // Brightness gradient bar below wheel
            float barY = _wheelRect.Bottom + 14.0f;
            _valBarRect = new RectangleF(wheelX, barY, wheelSize, 12.0f);
            Color fullBright = HsvToRgb(_wheelHue, _wheelSat, 1.0f);
            using (var path = CreateRoundedPath(_valBarRect, 6.0f))
            using (var brush = new LinearGradientBrush(_valBarRect, Color.Black, fullBright, LinearGradientMode.Horizontal))
            {
                _renderer.G.FillPath(brush, path);
            }
            _renderer.DrawRoundedRect(_valBarRect, 6.0f, Color.FromArgb(255, 52, 52, 58), 1.0f);

            float thumbX = _valBarRect.X + Math.Clamp(_wheelVal, 0.0f, 1.0f) * _valBarRect.Width;
            float thumbY = _valBarRect.Y + _valBarRect.Height * 0.5f;
            _renderer.FillCircle(thumbX, thumbY, 7.0f, Color.FromArgb(255, 18, 18, 20));
            using (var whitePen = new Pen(Color.White, 2.0f))
                _renderer.G.DrawEllipse(whitePen, thumbX - 6.5f, thumbY - 6.5f, 13.0f, 13.0f);

            // Live hex readout underneath
            Color cur = Color.FromArgb(s.DayClockAccentColorArgb);
            string hex = $"#{cur.R:X2}{cur.G:X2}{cur.B:X2}";
            _renderer.DrawTextStr(hex, new RectangleF(wheelX, _valBarRect.Bottom + 8.0f, wheelSize, 18), 9.6f, false, Color.FromArgb(255, 220, 220, 226), mono: true, hAlign: StringAlignment.Center);

            y = _valBarRect.Bottom + 36.0f;
        }

        private void RenderIslandWidgetCardsGrid(float x, ref float y, float w, AppSettings s, ThemeSpec theme)
        {
            s.IslandWidgets ??= new List<string> { "calendar", "focus", "weather", "stats" };
            (string Id, string Title, string Desc, WidgetType? DesktopType)[] cards =
            {
                ("dayclock",     "Custom date",    "Spaced weekday, date and time on desktop or island.", WidgetType.DayClock),
                ("minimalclock", "Minimal clock",  "Pure frameless floating clock on your wallpaper — zero buttons or box.", WidgetType.MinimalClock),
                ("vinylplayer",  "Vinyl player",   "Spinning vinyl disc with album label and glass playback controls.", WidgetType.VinylPlayer),
                ("albumcard",    "Album cover",    "Square full-bleed album artwork card with bottom playback scrim.", WidgetType.AlbumCard),
                ("lyricscard",   "Live lyrics",    "Translucent floating synced lyrics card with track header & progress bar.", WidgetType.LyricsCard),
                ("nowplaying",   "Now Playing",    "Album art, song name, artist and play/pause matching your theme or song gradient.", WidgetType.NowPlaying),
                ("analogclock", "Analog clock",  "Smooth sweeping analog clock with live moving hands.", WidgetType.AnalogClock),
                ("flipclock",   "Flip clock",    "Retro split-flap digital clock cards with live seconds.", WidgetType.FlipClock),
                ("countdown",   "Countdown",     "Live countdown to your next reminder or milestone.", WidgetType.Countdown),
                ("quote",       "Daily quote",   "Minimal aesthetic quote card — click to cycle.", WidgetType.DailyQuote),
                ("friends",     "Online friends","Live online friends across Discord, Xbox, and Steam.", WidgetType.OnlineFriends),
                ("stocks",      "Stocks",       "Price, day change and a trend line, with high and low alerts.", WidgetType.StockPrices),
                ("calendar",   "Today",        "The date and current week.",                       WidgetType.Calendar),
                ("focus",      "Focus timer",  "A Pomodoro timer you start on the island.",        WidgetType.FocusTimer),
                ("weather",    "Weather",      "Now, and today's high and low.",                   WidgetType.MinimalWeather),
                ("stats",      "System stats", "CPU, GPU and memory as they move.",                WidgetType.PcStats),
                ("clock",      "Clock",        "Your time, and the time in a city you pick.",      WidgetType.WorldClock),
                ("todo",       "To do",        "A short list you tick off.",                       WidgetType.TodoList),
                ("photos",     "Photos",       "Your pictures, a new one every half minute.",      WidgetType.Photos),
                ("batteries",  "Batteries",    "Laptop, wireless mice, controllers & headsets.", WidgetType.Batteries)
            };

            const float gap = 12.0f;
            float cardW = (w - gap) * 0.5f;
            float cardH = 166.0f + (UiScale - 1.0f) * 64.0f;

            for (int i = 0; i < cards.Length; ++i)
            {
                int col = i % 2;
                int row = i / 2;
                float cx = x + col * (cardW + gap);
                float cy = y + row * (cardH + gap);
                var rect = new RectangleF(cx, cy, cardW, cardH);

                var c = cards[i];
                int orderIdx = s.IslandWidgets.IndexOf(c.Id);
                bool selected = orderIdx >= 0;
                float hov = GetHover($"wcard-{c.Id}", _renderer.IsHovered(rect, _mouseX, _mouseY));

                Color wCardBg = theme.IsLight
                    ? Color.FromArgb(255, 250, 250, 252)
                    : (s.Theme == SurfaceTheme.PureBlack
                        ? Color.FromArgb(255, 10, 10, 12)
                        : (theme.IsGlass ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(22, 255, 255, 255)));
                Color wInnerBg = theme.IsLight
                    ? Color.FromArgb(255, 236, 236, 240)
                    : Color.FromArgb(theme.IsGlass ? 32 : 20, 255, 255, 255);
                Color wInnerEdge = theme.IsLight ? Color.FromArgb(28, 12, 12, 18) : Color.FromArgb(32, 255, 255, 255);
                _renderer.FillRoundedRect(rect, 12, wCardBg);
                Color borderCol = selected
                    ? theme.TextPrimary
                    : Mix(theme.IsLight ? Color.FromArgb(36, 12, 12, 18) : Color.FromArgb(38, 255, 255, 255),
                          theme.IsLight ? Color.FromArgb(90, 12, 12, 18) : Color.FromArgb(110, 255, 255, 255), hov);
                _renderer.DrawRoundedRect(rect, 12, borderCol, selected ? 1.5f : 1.0f);

                // Inner widget preview surface (follows active theme!)
                var inner = new RectangleF(rect.X + 12, rect.Y + 10, rect.Width - 24, 104);
                _renderer.FillRoundedRect(inner, 10, wInnerBg);
                _renderer.DrawRoundedRect(inner, 10, wInnerEdge, 1.0f);

                // Custom date already shows its real design. The other cards draw the
                // actual pinned desktop-widget layout instead of the island mini tile.
                string fallbackId = c.Id == "clock" ? "worldclock" : c.Id;
                bool desktopDrawn = c.DesktopType is { } desktopType && c.Id != "dayclock" &&
                                    DrawDesktopWidgetPreview(desktopType, inner);
                if (!desktopDrawn)
                {
                    // Clear a partial desktop card before falling back to the live tile.
                    _renderer.FillRoundedRect(inner, 10, wInnerBg);
                    _renderer.DrawRoundedRect(inner, 10, wInnerEdge, 1.0f);
                    DrawWidgetPreviewMockup(fallbackId, inner, s);
                }

                // Show a subtle "TOP" pill if this widget is pinnable AND pinned to the notch top bar
                bool pinnedTop = GlobalAppState.IsWidgetPinnableToNotch(c.Id) &&
                                 s.PinnedNotchWidgets != null &&
                                 s.PinnedNotchWidgets.Exists(w => string.Equals(w, c.Id, StringComparison.OrdinalIgnoreCase));
                if (pinnedTop)
                {
                    var topBadge = new RectangleF(inner.Right - 36, inner.Top + 6, 30, 15);
                    _renderer.FillRoundedRect(topBadge, 6, theme.Accent);
                    _renderer.DrawTextStr("TOP", topBadge, 7.2f, true, ThemeSpec.AdaptiveInkForBackground(theme.Accent), hAlign: StringAlignment.Center);
                }

                // Title + description + desktop pin icon + order badge (1..4 or +)
                float footY = inner.Bottom + 8.0f;
                float titleH = Math.Max(18.0f, 18.0f * UiScale);
                float descY = footY + titleH + 2.0f;
                float descH = Math.Max(20.0f, rect.Bottom - descY - 5.0f);
                _renderer.DrawTextStr(c.Title, new RectangleF(rect.X + 12, footY, rect.Width - 78, titleH), 10.2f, true, Color.FromArgb(255, 245, 245, 247));
                _renderer.DrawTextStr(c.Desc, new RectangleF(rect.X + 12, descY, rect.Width - 24, descH), 8.6f, false, Color.FromArgb(255, 142, 142, 148), noWrap: false);

                // Register whole-card island toggle FIRST so the desktop pin button wins on click
                if (ControlVisible(rect))
                {
                    string capturedId = c.Id;
                    _renderer.AddHitRegion($"wcard-{c.Id}", rect, () =>
                    {
                        if (s.IslandWidgets.Contains(capturedId))
                        {
                            s.IslandWidgets.Remove(capturedId);
                        }
                        else
                        {
                            if (s.IslandWidgets.Count >= 4) s.IslandWidgets.RemoveAt(s.IslandWidgets.Count - 1);
                            s.IslandWidgets.Add(capturedId);
                        }
                        NotifyChanged();
                    });
                }

                // Desktop pin monitor button (registered AFTER card so it always receives clicks)
                var pinBtn = new RectangleF(rect.Right - 60, footY - 1, 22, 22);
                bool pinned = c.DesktopType.HasValue && AuxiliaryWindows.IsDesktopWidgetPinned(_state, c.DesktopType.Value);
                _renderer.DrawCircle(pinBtn.X + 11, pinBtn.Y + 11, 10.0f, pinned ? Color.FromArgb(255, 237, 237, 237) : Color.FromArgb(255, 76, 76, 82), 1.0f);
                _renderer.DrawRoundedRect(new RectangleF(pinBtn.X + 6, pinBtn.Y + 6.5f, 10, 7), 1.2f, pinned ? Color.White : Color.FromArgb(255, 168, 168, 174), 1.1f);
                if (c.DesktopType.HasValue && ControlVisible(pinBtn))
                {
                    WidgetType dt = c.DesktopType.Value;
                    _renderer.AddHitRegion($"wpin-{c.Id}", pinBtn, () =>
                    {
                        AuxiliaryWindows.ToggleDesktopWidget(_state, dt);
                        NotifyChanged();
                    });
                }

                // Order badge circle (1-4 white fill or + outline)
                var badge = new RectangleF(rect.Right - 34, footY - 1, 22, 22);
                if (selected)
                {
                    _renderer.FillCircle(badge.X + 11, badge.Y + 11, 10.5f, Color.FromArgb(255, 237, 237, 237));
                    _renderer.DrawTextStr((orderIdx + 1).ToString(), badge, 9.6f, true, Color.FromArgb(255, 16, 16, 18), hAlign: StringAlignment.Center);
                }
                else
                {
                    _renderer.DrawCircle(badge.X + 11, badge.Y + 11, 10.0f, Color.FromArgb(255, 76, 76, 82), 1.0f);
                    _renderer.DrawTextStr("+", badge, 11.0f, false, Color.FromArgb(255, 168, 168, 174), hAlign: StringAlignment.Center);
                }
            }

            int totalRows = (cards.Length + 1) / 2;
            y += totalRows * (cardH + gap) + 10.0f;

            // Stocks: where the prices come from, how fresh they are, and the targets.
            y += 4.0f;
            _renderer.DrawTextStr(StockQuotes.SourceNote, new RectangleF(x + 2, y, w, 30), 9.0f, false, theme.TextFaint, noWrap: false);
            y += 32.0f;
            _renderer.DrawTextStr(StockQuotes.StatusLine(StockQuotes.LastUpdateMs, Environment.TickCount64,
                (s.StockSymbols?.Count ?? 0) > 0, StockQuotes.LastError),
                new RectangleF(x + 2, y, w, 30), 9.0f, false, theme.TextMuted, noWrap: false);
            y += 32.0f;
            ActionPill("Symbols and alerts",
                "One symbol per line: AAPL 250 180. The two numbers are your high and low target. Use 0 for no target.",
                "Edit", x, ref y, w, "stocks", theme, () =>
                {
                    FeatureActions.ManageStocks(_state);
                    NotifyChanged();
                });
            y += 8.0f;
        }

        private void DrawThemePillRow((string Label, SurfaceTheme Theme)[] items, float x, float y, float w, SurfaceTheme active, ThemeSpec theme, Action<SurfaceTheme> onPick)
        {
            if (items == null || items.Length == 0) return;
            const float gap = 4.0f;
            float[] widths = new float[items.Length];
            float totalRaw = 0.0f;
            for (int i = 0; i < items.Length; ++i)
            {
                widths[i] = Math.Max(46.0f, items[i].Label.Length * 7.2f + 18.0f);
                totalRaw += widths[i];
            }
            float availForPills = Math.Max(60.0f, w - gap * (items.Length - 1));
            float scale = totalRaw > availForPills ? (availForPills / totalRaw) : 1.0f;

            float cx = x;
            for (int i = 0; i < items.Length; ++i)
            {
                var item = items[i];
                float pw = widths[i] * scale;
                var pill = new RectangleF(cx, y, pw, 26.0f);
                bool isAct = item.Theme == active;
                float hov = GetHover($"thm-{item.Theme}", _renderer.IsHovered(pill, _mouseX, _mouseY) && !isAct);
                if (isAct)
                {
                    _renderer.FillRoundedRect(pill, 13.0f, Color.FromArgb(255, 237, 237, 237));
                }
                else if (hov > 0.01f)
                {
                    _renderer.FillRoundedRect(pill, 13.0f, Color.FromArgb((int)(24 * hov), 255, 255, 255));
                }
                _renderer.DrawTextStr(item.Label, pill, scale < 0.92f ? 8.8f : 9.5f, isAct, isAct ? Color.FromArgb(255, 16, 16, 18) : theme.TextPrimary, hAlign: StringAlignment.Center);
                if (ControlVisible(pill))
                {
                    SurfaceTheme cap = item.Theme;
                    _renderer.AddHitRegion($"thm-{item.Theme}", pill, () => onPick(cap));
                }
                cx += pw + gap;
            }
        }

        private void DrawFontPillRow((int Index, string Label)[] items, float x, float y, int activeIdx, ThemeSpec theme, Action<int> onPick)
        {
            float cx = x;
            for (int i = 0; i < items.Length; ++i)
            {
                var item = items[i];
                float pw = Math.Max(58.0f, item.Label.Length * 8.0f + 24.0f);
                var pill = new RectangleF(cx, y, pw, 26.0f);
                bool isAct = item.Index == activeIdx;
                float hov = GetHover($"fnt-{item.Index}", _renderer.IsHovered(pill, _mouseX, _mouseY) && !isAct);
                if (isAct)
                {
                    _renderer.FillRoundedRect(pill, 13.0f, Color.FromArgb(255, 237, 237, 237));
                }
                else if (hov > 0.01f)
                {
                    _renderer.FillRoundedRect(pill, 13.0f, Color.FromArgb((int)(24 * hov), 255, 255, 255));
                }
                _renderer.DrawTextStr(item.Label, pill, 9.8f, isAct, isAct ? Color.FromArgb(255, 16, 16, 18) : theme.TextPrimary, hAlign: StringAlignment.Center);
                if (ControlVisible(pill))
                {
                    int cap = item.Index;
                    _renderer.AddHitRegion($"fnt-{item.Index}", pill, () => onPick(cap));
                }
                cx += pw + 4.0f;
            }
        }

        // One preview renderer draws every card. A drawing failure is caught here,
        // remembered for the session, and reported so the card can fall back to the
        // live island tile instead of aborting the whole Settings frame.
        private bool DrawDesktopWidgetPreview(WidgetType type, RectangleF r)
        {
            if (_failedDesktopPreviews.Contains(type)) return false;

            bool prevSuppress = _renderer.SuppressHitRegions;
            GraphicsState prevState = null;
            bool drawn = false;
            try
            {
                if (_widgetPreviewForm == null || _widgetPreviewForm.IsDisposed)
                    _widgetPreviewForm = new DesktopWidgetForm(_state, type, 0, 0, previewOnly: true, previewTarget: _renderer);

                prevState = _renderer.G.Save();
                _renderer.SuppressHitRegions = true;
                using var clipPath = CreateRoundedPath(r, 14.0f);
                _renderer.G.SetClip(clipPath, CombineMode.Intersect);
                drawn = _widgetPreviewForm.DrawPreviewTo(type, r);
            }
            catch
            {
                drawn = false;
            }
            finally
            {
                // Restore the full graphics state, not just the clip: even a failure
                // halfway through a widget cannot leave a scaled/translated Settings frame.
                try { if (prevState != null) _renderer.G.Restore(prevState); } catch { }
                _renderer.SuppressHitRegions = prevSuppress;
            }

            if (!drawn) _failedDesktopPreviews.Add(type);
            return drawn;
        }

        private void DrawWidgetPreviewMockup(string id, RectangleF r, AppSettings s)
        {
            // Render the EXACT live Island widget directly using IslandTabsRenderer.RenderIslandWidgetSlot
            string slotId = id == "worldclock" ? "clock" : id;
            ThemeSpec theme = ThemeSpec.Get(s.Theme);
            // The selection cards are always dark, so a light app theme would put
            // dark ink on a dark card. Preview against the dark widget palette.
            if (theme.IsLight) theme = ThemeSpec.Get(SurfaceTheme.Black);
            bool prevSuppress = _renderer.SuppressHitRegions;
            var widgetClipState = _renderer.G.Save();
            try
            {
                _renderer.SuppressHitRegions = true;
                using var clipPath = CreateRoundedPath(r, 14.0f);
                _renderer.G.SetClip(clipPath, CombineMode.Intersect);
                IslandTabsRenderer.RenderIslandWidgetSlot(_renderer, _state, s, theme, slotId, r, onToggleDesktopWidget: null);
            }
            finally
            {
                _renderer.G.Restore(widgetClipState);
                _renderer.SuppressHitRegions = prevSuppress;
            }
        }

        private void EnsureWheelBitmap()
        {
            if (_wheelBitmap != null) return;
            const int size = 160;
            var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            float center = (size - 1) * 0.5f;
            float radius = center - 1.0f;
            for (int y = 0; y < size; ++y)
            {
                for (int x = 0; x < size; ++x)
                {
                    float dx = x - center;
                    float dy = y - center;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist > radius + 1.0f)
                    {
                        bmp.SetPixel(x, y, Color.Transparent);
                        continue;
                    }
                    float alpha = dist > radius ? Math.Clamp(1.0f - (dist - radius), 0.0f, 1.0f) : 1.0f;
                    float sat = Math.Clamp(dist / radius, 0.0f, 1.0f);
                    float hue = MathF.Atan2(dy, dx) * 180.0f / MathF.PI;
                    if (hue < 0.0f) hue += 360.0f;
                    Color c = HsvToRgb(hue, sat, 1.0f);
                    bmp.SetPixel(x, y, Color.FromArgb((int)(alpha * 255.0f), c.R, c.G, c.B));
                }
            }
            _wheelBitmap = bmp;
        }

        private static Color HsvToRgb(float h, float s, float v)
        {
            h = ((h % 360.0f) + 360.0f) % 360.0f;
            s = Math.Clamp(s, 0.0f, 1.0f);
            v = Math.Clamp(v, 0.0f, 1.0f);
            float c = v * s;
            float x = c * (1.0f - MathF.Abs((h / 60.0f) % 2.0f - 1.0f));
            float m = v - c;
            float r = 0, g = 0, b = 0;
            if (h < 60) { r = c; g = x; }
            else if (h < 120) { r = x; g = c; }
            else if (h < 180) { g = c; b = x; }
            else if (h < 240) { g = x; b = c; }
            else if (h < 300) { r = x; b = c; }
            else { r = c; b = x; }
            return Color.FromArgb(255,
                Math.Clamp((int)MathF.Round((r + m) * 255.0f), 0, 255),
                Math.Clamp((int)MathF.Round((g + m) * 255.0f), 0, 255),
                Math.Clamp((int)MathF.Round((b + m) * 255.0f), 0, 255));
        }

        private static void RgbToHsv(Color c, out float h, out float s, out float v)
        {
            float r = c.R / 255.0f, g = c.G / 255.0f, b = c.B / 255.0f;
            float max = MathF.Max(r, MathF.Max(g, b));
            float min = MathF.Min(r, MathF.Min(g, b));
            float delta = max - min;
            v = max;
            s = max <= 0.0001f ? 0.0f : delta / max;
            if (delta <= 0.0001f) { h = 0.0f; return; }
            if (max == r) h = 60.0f * (((g - b) / delta) % 6.0f);
            else if (max == g) h = 60.0f * (((b - r) / delta) + 2.0f);
            else h = 60.0f * (((r - g) / delta) + 4.0f);
            if (h < 0.0f) h += 360.0f;
        }

        private void UpdateWheelFromPoint(float lx, float ly)
        {
            float cx = _wheelRect.X + _wheelRect.Width * 0.5f;
            float cy = _wheelRect.Y + _wheelRect.Height * 0.5f;
            float r = _wheelRect.Width * 0.5f;
            float dx = lx - cx;
            float dy = ly - cy;
            _wheelSat = Math.Clamp(MathF.Sqrt(dx * dx + dy * dy) / r, 0.0f, 1.0f);
            float deg = MathF.Atan2(dy, dx) * 180.0f / MathF.PI;
            if (deg < 0.0f) deg += 360.0f;
            _wheelHue = deg;
            ApplyWheelColor();
        }

        private void UpdateValBarFromPoint(float lx)
        {
            _wheelVal = Math.Clamp((lx - _valBarRect.X) / Math.Max(1.0f, _valBarRect.Width), 0.0f, 1.0f);
            ApplyWheelColor();
        }

        private void ApplyWheelColor()
        {
            Color col = HsvToRgb(_wheelHue, _wheelSat, _wheelVal);
            int argb = col.ToArgb();
            _wheelSyncArgb = argb;
            _state.Settings.DayClockAccentColorArgb = argb;
            AuxiliaryWindows.ClearPerWidgetColorOverrides();
            AuxiliaryWindows.ApplyDayClockSettings(_state);
            NotifyChanged();
        }

        private static string GetLanguageDisplayLabel(string code)
        {
            string normalized = Localization.Normalize(code);
            foreach (var opt in LanguageOptions)
                if (string.Equals(opt.Code, normalized, StringComparison.OrdinalIgnoreCase)) return opt.Label;
            return "English";
        }

        private void RenderLanguageDropdownPopup(RectangleF anchor)
        {
            const float itemH = 28.0f;
            float popupH = LanguageOptions.Length * itemH + 8.0f;
            float maxBottom = LogicalHeight - 16.0f;
            float popupY = anchor.Bottom + 4.0f;
            if (popupY + popupH > maxBottom) popupY = Math.Max(52.0f, maxBottom - popupH);

            var popup = new RectangleF(anchor.X, popupY, anchor.Width, popupH);
            _renderer.FillRoundedRect(new RectangleF(popup.X + 2, popup.Y + 4, popup.Width, popup.Height), 9, Color.FromArgb(140, 0, 0, 0));
            _renderer.FillRoundedRect(popup, 8, Color.FromArgb(255, 20, 20, 23));
            _renderer.DrawRoundedRect(popup, 8, Color.FromArgb(255, 52, 52, 58), 1.0f);

            string activeCode = Localization.Normalize(_state.Settings.Language);
            for (int i = 0; i < LanguageOptions.Length; ++i)
            {
                var opt = LanguageOptions[i];
                var item = new RectangleF(popup.X + 4, popup.Y + 4 + i * itemH, popup.Width - 8, itemH);
                bool sel = string.Equals(activeCode, opt.Code, StringComparison.OrdinalIgnoreCase);
                bool hov = _renderer.IsHovered(item, _mouseX, _mouseY);
                if (hov || sel)
                    _renderer.FillRoundedRect(item, 6, hov ? Color.FromArgb(255, 38, 38, 43) : Color.FromArgb(255, 28, 28, 32));
                _renderer.DrawTextStr(opt.Label, new RectangleF(item.X + 10, item.Y, item.Width - 26, item.Height), 10.0f, sel, Color.FromArgb(255, 242, 242, 245));
                if (sel) _renderer.FillCircle(item.Right - 12, item.Y + item.Height * 0.5f, 2.5f, Color.FromArgb(255, 237, 237, 237));
                string capCode = opt.Code;
                _renderer.AddHitRegion($"set-lang-{i}", item, () =>
                {
                    _state.Settings.Language = capCode;
                    _langDropdownOpen = false;
                    Localization.NotifyLanguageChanged();
                    NotifyChanged();
                });
            }
        }

        private void RenderVersionDropdownPopup(RectangleF anchor)
        {
            var releases = AutoUpdater.Releases;
            if (releases.Count == 0)
            {
                _versionDropdownOpen = false;
                return;
            }

            const float itemH = 30.0f;
            const int maxRows = 8;
            int rows = Math.Min(releases.Count, maxRows);
            bool scrollable = releases.Count > rows;
            float popupH = rows * itemH + 8.0f + (scrollable ? 16.0f : 0.0f);
            float w = Math.Max(anchor.Width, 260.0f);
            float maxBottom = LogicalHeight - 16.0f;
            float popupY = anchor.Bottom + 4.0f;
            if (popupY + popupH > maxBottom) popupY = Math.Max(52.0f, anchor.Top - popupH - 4.0f);
            var popup = new RectangleF(anchor.Right - w, popupY, w, popupH);

            _renderer.FillRoundedRect(new RectangleF(popup.X + 2, popup.Y + 4, popup.Width, popup.Height), 9, Color.FromArgb(140, 0, 0, 0));
            _renderer.FillRoundedRect(popup, 8, Color.FromArgb(255, 20, 20, 23));
            _renderer.DrawRoundedRect(popup, 8, Color.FromArgb(255, 52, 52, 58), 1.0f);

            int start = Math.Clamp(_versionDropdownStart, 0, Math.Max(0, releases.Count - rows));
            _versionDropdownStart = start;

            for (int i = 0; i < rows; ++i)
            {
                var release = releases[start + i];
                var item = new RectangleF(popup.X + 4, popup.Y + 4 + i * itemH, popup.Width - 8, itemH);
                bool installed = string.Equals(release.Tag, AutoUpdater.CurrentVersion, StringComparison.OrdinalIgnoreCase);
                bool hov = _renderer.IsHovered(item, _mouseX, _mouseY);
                if (hov || installed)
                    _renderer.FillRoundedRect(item, 6, hov ? Color.FromArgb(255, 38, 38, 43) : Color.FromArgb(255, 28, 28, 32));

                _renderer.DrawTextStr(release.Tag, new RectangleF(item.X + 10, item.Y, 90, item.Height), 10.0f, installed, Color.FromArgb(255, 242, 242, 245), mono: true);
                string right = installed
                    ? "installed"
                    : release.PublishedAt > DateTimeOffset.MinValue
                        ? release.PublishedAt.ToLocalTime().ToString("d MMM yyyy")
                        : "";
                if (!string.IsNullOrEmpty(right))
                    _renderer.DrawTextStr(right, new RectangleF(item.X + 100, item.Y, item.Width - 110, item.Height), 8.8f, false, Color.FromArgb(255, 150, 150, 156), hAlign: StringAlignment.Far);

                string tag = release.Tag;
                _renderer.AddHitRegion($"set-ver-{start + i}", item, () =>
                {
                    _versionDropdownOpen = false;
                    if (!string.Equals(tag, AutoUpdater.CurrentVersion, StringComparison.OrdinalIgnoreCase))
                        _ = AutoUpdater.InstallVersionAsync(tag, _state);
                    RenderNow();
                });
            }

            if (scrollable)
                _renderer.DrawTextStr("Scroll for more versions", new RectangleF(popup.X, popup.Bottom - 18, popup.Width, 16), 8.4f, false, Color.FromArgb(255, 130, 130, 136), hAlign: StringAlignment.Center);
        }

        // --------------------------------------------------------------------
        // Configs page: text fields, messages and the profile actions
        // --------------------------------------------------------------------
        private int _cfgFocus;            // 0 none, 1 name, 2 paste, 3 rename
        private string _cfgName = "";
        private string _cfgPaste = "";
        private int _cfgRenameIdx = -1;
        private string _cfgRenameText = "";
        private string _cfgMsg = "";
        private bool _cfgMsgErr = false;
        private int _cfgMsgSlot = 0;
        private long _cfgMsgMs = 0;
        private RectangleF _cfgNameRect = RectangleF.Empty;
        private RectangleF _cfgPasteRect = RectangleF.Empty;
        private readonly List<RectangleF> _cfgProfileRects = new();

        // Slot 0 is the line beside "Copy config", slot 1 the line under the add row.
        // A message shows in one place only, so a single problem never looks like two.
        private void ConfigsMessage(string text, bool error, int slot = 0)
        {
            _cfgMsg = text ?? "";
            _cfgMsgErr = error;
            _cfgMsgSlot = slot;
            _cfgMsgMs = Environment.TickCount64;
            RequestRender();
        }

        private void DrawConfigMessage(int slot, float x, float y, float w, ThemeSpec theme)
        {
            if (_cfgMsgMs == 0 || _cfgMsgSlot != slot || string.IsNullOrEmpty(_cfgMsg)) return;
            if (Environment.TickCount64 - _cfgMsgMs > 6000) return;
            _renderer.DrawTextStr(_cfgMsg, new RectangleF(x, y, Math.Max(60.0f, w), 24), 9.6f, false,
                _cfgMsgErr ? Color.FromArgb(255, 255, 112, 118) : Color.FromArgb(255, 120, 220, 150), noWrap: false);
        }

        private void DrawConfigField(RectangleF rect, string text, string placeholder, bool focused, ThemeSpec theme, bool multiLine = false)
        {
            _renderer.FillRoundedRect(rect, 9, Color.FromArgb(255, focused ? 24 : 16, focused ? 24 : 16, focused ? 27 : 18));
            _renderer.DrawRoundedRect(rect, 9, focused ? theme.Accent : Color.FromArgb(255, 42, 42, 46), focused ? 1.2f : 1.0f);
            bool empty = string.IsNullOrEmpty(text);
            var inner = new RectangleF(rect.X + 10, rect.Y + (multiLine ? 7.0f : 0.0f), rect.Width - 20, multiLine ? rect.Height - 12.0f : rect.Height);
            _renderer.DrawTextStr(empty ? placeholder : text, inner,
                multiLine ? 8.4f : 10.0f, false,
                empty ? Color.FromArgb(255, 118, 118, 126) : Color.FromArgb(255, 240, 240, 244),
                mono: multiLine, noWrap: !multiLine);
            if (focused && !multiLine)
            {
                if ((Environment.TickCount64 / 530) % 2 == 0)
                {
                    float cx = empty
                        ? inner.X + 1.0f
                        : Math.Min(inner.Right - 4.0f, _renderer.MeasureTextEndX(text, inner, 10.0f, false, false) + 1.5f);
                    _renderer.FillRoundedRect(new RectangleF(cx, rect.Y + 9.0f, 1.3f, 16.0f), 0.65f, Color.FromArgb(235, theme.TextPrimary));
                }
            }
        }

        private void CopyConfigToClipboard()
        {
            try
            {
                Clipboard.SetText(Configs.Export(_state.Settings));
                ConfigsMessage("Copied.", false, 0);
            }
            catch { ConfigsMessage("This text is not a config.", true, 0); }
        }

        // Copies a saved profile's own text, so it can be shared without using it.
        private void CopyProfileToClipboard(string name)
        {
            ConfigProfile profile = Configs.Find(_state.Settings, name);
            if (profile == null) { ConfigsMessage(Configs.ErrProfileGone, true, 1); return; }
            try
            {
                Clipboard.SetText(profile.Data ?? "");
                ConfigsMessage("Profile copied.", false, 1);
            }
            catch { ConfigsMessage(Configs.ErrNotAConfig, true, 1); }
        }

        private void PasteConfigFromClipboard()
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string clip = Clipboard.GetText() ?? "";
                    if (clip.Length > Configs.MaxTextLength) clip = clip.Substring(0, Configs.MaxTextLength);
                    _cfgPaste = clip;
                    _cfgFocus = 2;
                    RequestRender();
                    return;
                }
            }
            catch { }
            ConfigsMessage(Configs.ErrNotAConfig, true, 1);
        }

        private void AddProfileFromFields()
        {
            string error = Configs.AddProfile(_state, _cfgName, _cfgPaste);
            if (error.Length > 0) { ConfigsMessage(error, true, 1); return; }
            _cfgName = "";
            _cfgPaste = "";
            _cfgFocus = 0;
            ConfigsMessage("Profile added.", false, 1);
            NotifyChanged();
        }

        private void UseProfileByName(string name)
        {
            string error = Configs.UseProfile(_state, name);
            if (error.Length > 0) { ConfigsMessage(error, true, 1); return; }
            AuxiliaryWindows.UpdateBottomTaskbar(_state);
            // The profile carries the desktop widgets too: put them at their saved spot.
            AuxiliaryWindows.ApplyWidgetLayout(_state);
            ConfigsMessage("The look is in use.", false, 1);
            NotifyChanged();
        }

        private void DeleteProfileByName(string name)
        {
            bool wasActive = string.Equals(_state.Settings.ActiveProfile, name, StringComparison.OrdinalIgnoreCase);
            Configs.DeleteProfile(_state, name);
            _cfgFocus = 0;
            _cfgRenameIdx = -1;
            if (wasActive) AuxiliaryWindows.UpdateBottomTaskbar(_state);
            ConfigsMessage(wasActive ? "Your look is back to the built-in style." : "Profile deleted.", false, 1);
            NotifyChanged();
        }

        private void CommitRename()
        {
            if (_cfgRenameIdx < 0 || _cfgRenameIdx >= (_state.Settings.Profiles?.Count ?? 0))
            {
                _cfgFocus = 0;
                _cfgRenameIdx = -1;
                return;
            }
            string oldName = _state.Settings.Profiles[_cfgRenameIdx].Name;
            string error = Configs.RenameProfile(_state, oldName, _cfgRenameText);
            if (error.Length > 0) { ConfigsMessage(error, true, 1); return; }
            _cfgFocus = 0;
            _cfgRenameIdx = -1;
            NotifyChanged();
        }

        private void DrawTopBarBadge(RectangleF rect)
        {
            _renderer.FillRoundedRect(rect, 5, Color.FromArgb(255, 24, 24, 27));
            _renderer.DrawRoundedRect(rect, 5, Color.FromArgb(255, 44, 44, 49), 1.0f);
            BrandLogo.Draw(_renderer.G, RectangleF.Inflate(rect, -2.5f, -2.5f));
        }

        private void DrawCloseGlyph(RectangleF rect, Color color)
        {
            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            using var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            _renderer.G.DrawLine(pen, cx - 4.5f, cy - 4.5f, cx + 4.5f, cy + 4.5f);
            _renderer.G.DrawLine(pen, cx + 4.5f, cy - 4.5f, cx - 4.5f, cy + 4.5f);
        }

        private void DrawChevronDown(float cx, float cy, Color color)
        {
            using var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            _renderer.G.DrawLines(pen, new[] { new PointF(cx - 3.8f, cy - 1.8f), new PointF(cx, cy + 2.0f), new PointF(cx + 3.8f, cy - 1.8f) });
        }

        private void DrawSidebarIcon(string icon, float cx, float cy, float size, Color color)
        {
            using var pen = new Pen(color, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            float r = size * 0.45f;
            switch (icon)
            {
                case "island":
                    _renderer.DrawRoundedRect(new RectangleF(cx - r, cy - r * 0.72f, r * 2, r * 1.44f), 2.5f, color, 1.3f);
                    _renderer.G.DrawLine(pen, cx - r * 0.45f, cy - r * 0.3f, cx + r * 0.45f, cy - r * 0.3f);
                    return;
                case "taskbar":
                    _renderer.DrawRoundedRect(new RectangleF(cx - r, cy - r * 0.72f, r * 2, r * 1.44f), 2.5f, color, 1.3f);
                    _renderer.G.DrawLine(pen, cx - r + 1.5f, cy + r * 0.25f, cx + r - 1.5f, cy + r * 0.25f);
                    return;
                case "gauge":
                    _renderer.G.DrawArc(pen, cx - r, cy - r * 0.7f, r * 2, r * 2, 180, 180);
                    _renderer.G.DrawLine(pen, cx, cy + r * 0.3f, cx + r * 0.55f, cy - r * 0.25f);
                    return;
                case "radio":
                    _renderer.FillCircle(cx, cy, 1.6f, color);
                    _renderer.G.DrawArc(pen, cx - r * 0.65f, cy - r * 0.65f, r * 1.3f, r * 1.3f, -45, 90);
                    _renderer.G.DrawArc(pen, cx - r * 0.65f, cy - r * 0.65f, r * 1.3f, r * 1.3f, 135, 90);
                    _renderer.G.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, -45, 90);
                    _renderer.G.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, 135, 90);
                    return;
                case "terminal":
                    _renderer.G.DrawLines(pen, new[] { new PointF(cx - r * 0.75f, cy - r * 0.5f), new PointF(cx - r * 0.1f, cy), new PointF(cx - r * 0.75f, cy + r * 0.5f) });
                    _renderer.G.DrawLine(pen, cx + r * 0.1f, cy + r * 0.5f, cx + r * 0.8f, cy + r * 0.5f);
                    return;
                case "zap":
                    _renderer.G.DrawPolygon(pen, new[] { new PointF(cx + 1.0f, cy - r), new PointF(cx - r * 0.75f, cy + 0.5f), new PointF(cx, cy + 0.5f), new PointF(cx - 1.0f, cy + r), new PointF(cx + r * 0.75f, cy - 0.5f), new PointF(cx, cy - 0.5f) });
                    return;
                case "keyboard":
                    _renderer.DrawRoundedRect(new RectangleF(cx - r, cy - r * 0.65f, r * 2, r * 1.3f), 2.2f, color, 1.3f);
                    _renderer.G.DrawLine(pen, cx - r * 0.45f, cy + r * 0.25f, cx + r * 0.45f, cy + r * 0.25f);
                    return;
                default:
                    _renderer.DrawLucideIcon(icon, cx, cy, size, color, 1.45f);
                    return;
            }
        }

        private static GraphicsPath CreateRoundedPath(RectangleF rect, float radius)
        {
            float r = Math.Min(radius, Math.Min(rect.Width, rect.Height) * 0.5f);
            float d = Math.Max(0.5f, r * 2.0f);
            var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void Card(float y, float h, float x, float w, Color bg, Color border)
        {
            // Flat borderless section layout matching OpenPixel Settings (step_160_shot_1)
            if (h <= 2.0f || !IsRowVisible(y + h, 2.0f)) return;
            _renderer.DrawLine(x, y + h, x + w, y + h, Color.FromArgb(24, 255, 255, 255), 1.0f);
        }

        private void Hairline(float x, float y, float w, Color color, ThemeSpec theme)
        {
            if (!IsRowVisible(y, 2.0f)) return;
            _renderer.DrawLine(x, y, x + w, y, color, 1.0f);
        }

        private static int EstimateWrappedLines(string text, float availW, float fontSize)
        {
            if (string.IsNullOrWhiteSpace(text) || availW <= 20.0f) return 1;
            float avgCharW = fontSize * 0.56f;
            int charsPerLine = Math.Max(12, (int)(availW / avgCharW));
            return Math.Clamp((int)Math.Ceiling((double)text.Length / charsPerLine), 1, 4);
        }

        private void ToggleCard(string title, string sub, float x, ref float y, float w, bool value, string key,
            Color bg, Color border, ThemeSpec theme, Action onToggle)
        {
            float titleH = Math.Max(20.0f, 19.0f * UiScale);
            int subLines = EstimateWrappedLines(sub, w - 86.0f, 9.6f * UiScale);
            float subLineH = Math.Max(15.0f, 14.5f * UiScale);
            float cardH = Math.Max(54.0f, 14.0f + titleH + subLines * subLineH + 8.0f);
            float stepH = cardH + 6.0f;
            TrackSearchAnchor(title, sub, x, y, w, cardH, theme);
            if (!IsRowVisible(y, stepH)) { y += stepH; return; }
            var card = new RectangleF(x, y, w, cardH);
            float hover = GetHover($"tcard-{key}", _renderer.IsHovered(card, _mouseX, _mouseY));
            if (hover > 0.01f)
                _renderer.FillRoundedRect(card, 10, Color.FromArgb((int)(10 * hover), 255, 255, 255));
            _renderer.DrawLine(x, y + cardH, x + w, y + cardH, Color.FromArgb(20, 255, 255, 255), 1.0f);
            float subTop = y + 8.0f + titleH + 2.0f;
            _renderer.DrawTextStr(title, new RectangleF(x + 4, y + 8, w - 82, titleH), 11.4f, true, theme.TextPrimary);
            _renderer.DrawTextStr(sub, new RectangleF(x + 4, subTop, w - 82, Math.Max(18.0f, cardH - (subTop - y) - 6.0f)), 9.5f, false, theme.TextMuted, noWrap: false);
            DrawSwitch(x + w - 58, y + (cardH - 24.0f) * 0.5f, 52, 24, GetToggle(key, value), hover, theme);
            if (ControlVisible(card))
            {
                _renderer.AddHitRegion($"tcard-{key}", card, () =>
                {
                    onToggle();
                    _toggleTarget[key] = !value ? 1.0f : 0.0f;
                });
            }
            y += stepH;
        }

        // A row with a small pill button on the right, for one action.
        private void ActionPill(string title, string sub, string buttonLabel, float x, ref float y, float w, string key,
            ThemeSpec theme, Action onAction)
        {
            float titleH = Math.Max(20.0f, 19.0f * UiScale);
            int subLines = EstimateWrappedLines(sub, w - 122.0f, 9.6f * UiScale);
            float subLineH = Math.Max(15.0f, 14.5f * UiScale);
            float cardH = Math.Max(54.0f, 14.0f + titleH + subLines * subLineH + 8.0f);
            float stepH = cardH + 6.0f;
            TrackSearchAnchor(title, sub, x, y, w, cardH, theme);
            if (!IsRowVisible(y, stepH)) { y += stepH; return; }
            var card = new RectangleF(x, y, w, cardH);
            float hover = GetHover($"apill-{key}", _renderer.IsHovered(card, _mouseX, _mouseY));
            if (hover > 0.01f)
                _renderer.FillRoundedRect(card, 10, Color.FromArgb((int)(10 * hover), 255, 255, 255));
            _renderer.DrawLine(x, y + cardH, x + w, y + cardH, Color.FromArgb(20, 255, 255, 255), 1.0f);
            float subTop = y + 8.0f + titleH + 2.0f;
            _renderer.DrawTextStr(title, new RectangleF(x + 4, y + 8, w - 118, titleH), 11.4f, true, theme.TextPrimary);
            _renderer.DrawTextStr(sub, new RectangleF(x + 4, subTop, w - 118, Math.Max(18.0f, cardH - (subTop - y) - 6.0f)), 9.5f, false, theme.TextMuted, noWrap: false);
            var pill = new RectangleF(x + w - 96, y + (cardH - 28.0f) * 0.5f, 88, 28);
            _renderer.FillRoundedRect(pill, 14, Color.FromArgb(28, 255, 255, 255));
            _renderer.DrawRoundedRect(pill, 14, Color.FromArgb(60, 255, 255, 255), 1.0f);
            _renderer.DrawTextStr(buttonLabel, pill, 10.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
            if (ControlVisible(card)) _renderer.AddHitRegion($"apill-{key}", card, onAction);
            y += stepH;
        }

        private void ToggleRow(string title, string sub, float x, ref float y, float w, bool value, string key,
            ThemeSpec theme, Action onToggle)
        {
            float titleH = Math.Max(20.0f, 19.0f * UiScale);
            int subLines = EstimateWrappedLines(sub, w - 74.0f, 9.6f * UiScale);
            float subLineH = Math.Max(15.0f, 14.5f * UiScale);
            float rowH = Math.Max(ToggleRowH, 10.0f + titleH + subLines * subLineH + 6.0f);
            TrackSearchAnchor(title, sub, x, y, w, rowH, theme);
            if (!IsRowVisible(y, rowH)) { y += rowH; return; }
            var row = new RectangleF(x, y, w, rowH);
            float hover = GetHover($"trow-{key}", _renderer.IsHovered(row, _mouseX, _mouseY));
            if (hover > 0.01f)
                _renderer.FillRoundedRect(new RectangleF(row.X - 6, row.Y - 2, row.Width + 12, row.Height), 9, Color.FromArgb((int)(10 * hover), 255, 255, 255));
            float subTop = y + 4.0f + titleH;
            _renderer.DrawTextStr(title, new RectangleF(x, y + 3, w - 70, titleH), 11.4f, true, theme.TextPrimary);
            _renderer.DrawTextStr(sub, new RectangleF(x, subTop, w - 70, Math.Max(16.0f, rowH - (subTop - y) - 2.0f)), 9.5f, false, theme.TextMuted, noWrap: false);
            DrawSwitch(x + w - 52, y + (rowH - 24.0f) * 0.5f, 52, 24, GetToggle(key, value), hover, theme);
            if (ControlVisible(row))
            {
                _renderer.AddHitRegion($"trow-{key}", row, () =>
                {
                    onToggle();
                    _toggleTarget[key] = !value ? 1.0f : 0.0f;
                });
            }
            y += rowH;
        }

        private void DrawSwitch(float x, float y, float w, float h, float t, float hover, ThemeSpec theme, bool enabled = true)
        {
            var track = new RectangleF(x, y, w, h);
            if (!enabled)
            {
                Color disTrack = Mix(Color.FromArgb(255, 34, 34, 38), Color.FromArgb(255, 118, 118, 124), t);
                _renderer.FillRoundedRect(track, h * 0.5f, disTrack);
                float dPad = 4.0f;
                float dKnob = h - dPad * 2.0f;
                float dKx = x + dPad + (w - dPad * 2.0f - dKnob) * t;
                _renderer.FillCircle(dKx + dKnob * 0.5f, y + h * 0.5f, dKnob * 0.5f, Color.FromArgb(255, 22, 22, 24));
                return;
            }

            Color offTrack = Mix(Color.FromArgb(255, 20, 20, 22), Color.FromArgb(255, 30, 30, 34), hover);
            Color onTrack = Mix(Color.FromArgb(255, 237, 237, 237), Color.White, hover);
            _renderer.FillRoundedRect(track, h * 0.5f, Mix(offTrack, onTrack, t));
            if (t < 0.98f)
            {
                _renderer.DrawRoundedRect(track, h * 0.5f, Color.FromArgb((int)(255 * (1.0f - t)), 54, 54, 60), 1.0f);
            }

            float pad = 4.0f;
            float knobD = h - pad * 2.0f;
            float knobX = x + pad + (w - pad * 2.0f - knobD) * t;
            Color knobCol = Mix(Color.FromArgb(255, 118, 118, 124), Color.FromArgb(255, 16, 16, 18), t);
            _renderer.FillCircle(knobX + knobD * 0.5f, y + h * 0.5f, knobD * 0.5f, knobCol);
        }

        // Liquid Glass Slider (OpenPixel white track + Kyant0/AndroidLiquidGlass capsule glass thumb & pressed halo)
        private void Slider(string label, string value, float x, ref float y, float w, float norm01, string key,
            ThemeSpec theme, Action<float> onSlide)
        {
            float sH = SliderH;
            TrackSearchAnchor(label, "", x, y, w, sH, theme);
            if (!IsRowVisible(y, sH)) { y += sH; return; }
            var row = new RectangleF(x, y, w, sH);
            float hover = GetHover($"sld-{key}", _renderer.IsHovered(row, _mouseX, _mouseY));
            float valW = Math.Max(58.0f, 54.0f * UiScale);
            // Russian slider labels need a wider text column; the track gives up the space.
            float lblW = Localization.IsRussian
                ? Math.Min(290.0f, w * 0.58f)
                : Math.Min(182.0f, Math.Max(155.0f, 155.0f * UiScale));
            _renderer.DrawTextStr(label, new RectangleF(x, y + 2, lblW, sH - 4), 11.5f, true, theme.TextPrimary);
            _renderer.DrawTextStr(value, new RectangleF(x + w - valW, y + 2, valW, sH - 4), 10.5f, false, theme.TextMuted, mono: true, hAlign: StringAlignment.Far);

            float trackX = x + lblW + 10.0f;
            float trackW = Math.Max(40.0f, w - lblW - valW - 18.0f);
            var track = new RectangleF(trackX, y + sH * 0.42f, trackW, 4.5f);
            _renderer.FillRoundedRect(track, 2.25f, Color.FromArgb(52, 255, 255, 255));
            float fill = Math.Clamp(norm01, 0.0f, 1.0f);
            if (fill > 0.001f)
                _renderer.FillRoundedRect(new RectangleF(track.X, track.Y, Math.Max(4.0f, track.Width * fill), 4.5f), 2.25f, Color.White);

            float thumbCx = track.X + track.Width * fill;
            float thumbCy = track.Y + 2.25f;
            float pillW = 14.0f + 12.0f * hover;
            float pillH = 14.0f + 3.0f * hover;
            var thumbRect = new RectangleF(thumbCx - pillW * 0.5f, thumbCy - pillH * 0.5f, pillW, pillH);

            if (hover > 0.02f)
            {
                // Concentric Liquid Glass refraction halo on hover/drag (step_160_shot_1 + Kyant0 lens)
                var haloRect = new RectangleF(thumbRect.X - 3.5f, thumbRect.Y - 3.5f, thumbRect.Width + 7.0f, thumbRect.Height + 7.0f);
                _renderer.DrawRoundedRect(haloRect, haloRect.Height * 0.5f, Color.FromArgb((int)(135 * hover), 255, 255, 255), 1.4f);
            }
            int thumbAlpha = (int)(255 - 125 * hover);
            _renderer.FillRoundedRect(thumbRect, thumbRect.Height * 0.5f, Color.FromArgb(thumbAlpha, 255, 255, 255));
            if (hover > 0.02f)
            {
                _renderer.DrawRoundedRect(thumbRect, thumbRect.Height * 0.5f, Color.FromArgb((int)(170 * hover), 180, 235, 255), 1.1f);
            }

            var slideArea = new RectangleF(track.X - 8, y, track.Width + 16, SliderH);
            if (ControlVisible(slideArea)) _renderer.AddHitRegion($"sld-{key}", slideArea, null, onSlide);
            y += SliderH;
        }

        private void Segmented(string label, string sub, float x, ref float y, float w, string[] items, int activeIdx, string key,
            ThemeSpec theme, Action<int> onSelect)
        {
            // Russian labels and option names are wider than the English source. In Russian
            // the label sits above a full-width track instead of beside a narrow one, so no
            // option name is ever cut off. English keeps the original side-by-side layout.
            bool stacked = Localization.IsRussian;
            float segTitleH = Math.Max(20.0f, 19.0f * UiScale);
            int segSubLines = EstimateWrappedLines(sub, stacked ? w : 186.0f, 9.0f * UiScale);
            float segSubH = Math.Max(14.0f, segSubLines * 14.0f * UiScale);
            float segRowH = Math.Max(SegH, (stacked ? segTitleH + segSubH + 40.0f : segTitleH + segSubH + 12.0f));
            TrackSearchAnchor(label, sub, x, y, w, segRowH, theme);
            if (!IsRowVisible(y, segRowH)) { y += segRowH; return; }
            _renderer.DrawTextStr(label, new RectangleF(x, y + 2, stacked ? w : 186.0f, segTitleH), 11.4f, true, theme.TextPrimary);
            _renderer.DrawTextStr(sub, new RectangleF(x, y + 2 + segTitleH, stacked ? w : 186.0f, segSubH + 2.0f), 9.0f, false, theme.TextFaint, noWrap: false);
            float segL = stacked ? x : x + 194.0f;
            float segW = stacked ? w : Math.Max(60.0f, w - 194.0f);
            float trackY = stacked ? y + 2 + segTitleH + segSubH + 4.0f : y + Math.Max(2.0f, (segRowH - 28.0f) * 0.35f);
            float pad = 3.0f;
            float innerW = segW - pad * 2.0f;
            float gap = 3.0f;
            float btnW = (innerW - (items.Length - 1) * gap) / items.Length;

            // Encased capsule track matching the Settings segmented pills
            var trackRect = new RectangleF(segL, trackY, segW, 28);
            _renderer.FillRoundedRect(trackRect, 14, theme.IsLight ? Color.FromArgb(14, 12, 12, 14) : Color.FromArgb(255, 20, 20, 22));
            _renderer.DrawRoundedRect(trackRect, 14, theme.IsLight ? Color.FromArgb(24, 12, 12, 14) : Color.FromArgb(24, 255, 255, 255), 1.0f);

            float anim = activeIdx >= 0 ? GetSeg(key, activeIdx) : -1.0f;
            if (activeIdx >= 0)
            {
                float pillX = segL + pad + Math.Clamp(anim, 0.0f, items.Length - 1) * (btnW + gap);
                _renderer.FillRoundedRect(new RectangleF(pillX, trackY + 3, btnW, 22), 11, theme.TextPrimary);
            }

            for (int i = 0; i < items.Length; ++i)
            {
                float bx = segL + pad + i * (btnW + gap);
                var rect = new RectangleF(bx, trackY + 3, btnW, 22);
                bool act = i == activeIdx;
                float hov = GetHover($"seg-{key}-{i}", _renderer.IsHovered(rect, _mouseX, _mouseY) && !act);
                if (!act && hov > 0.01f)
                    _renderer.FillRoundedRect(rect, 11, Color.FromArgb((int)(18 * hov), 255, 255, 255));
                Color fg = act ? ThemeSpec.AdaptiveInkForBackground(theme.TextPrimary) : Mix(theme.TextMuted, theme.TextPrimary, hov);
                _renderer.DrawTextStr(items[i], rect, 9.8f, act, fg, hAlign: StringAlignment.Center);
                int cap = i;
                if (ControlVisible(rect))
                {
                    _renderer.AddHitRegion($"seg-{key}-{i}", rect, () =>
                    {
                        _segTarget[key] = cap;
                        onSelect(cap);
                    });
                }
            }
            y += segRowH;
        }

        private void AccentButton(string label, float x, float y, float w, ThemeSpec theme, Action onClick, bool enabled = true)
        {
            if (!IsRowVisible(y, 32.0f)) return;
            var rect = new RectangleF(x, y, w, 32);
            float hover = enabled ? GetHover($"btn-{label}", _renderer.IsHovered(rect, _mouseX, _mouseY)) : 0.0f;
            if (enabled)
            {
                _renderer.FillRoundedRect(rect, 9, Mix(theme.Accent, Color.White, hover * 0.35f));
                _renderer.DrawTextStr(label, rect, 10.5f, true, ThemeSpec.AdaptiveInkForBackground(theme.Accent), hAlign: StringAlignment.Center);
            }
            else
            {
                _renderer.FillRoundedRect(rect, 9, Color.FromArgb(255, 30, 30, 34));
                _renderer.DrawTextStr(label, rect, 10.5f, false, Color.FromArgb(255, 110, 110, 116), hAlign: StringAlignment.Center);
            }
            if (enabled && ControlVisible(rect)) _renderer.AddHitRegion($"btn-{label}", rect, onClick);
        }

        private void SmallButton(string label, float x, float y, float w, ThemeSpec theme, Action onClick, bool enabled = true)
        {
            if (!IsRowVisible(y, 30.0f)) return;
            var rect = new RectangleF(x, y, w, 30);
            float hover = enabled ? GetHover($"btn-{label}", _renderer.IsHovered(rect, _mouseX, _mouseY)) : 0.0f;
            _renderer.FillRoundedRect(rect, 8, Color.FromArgb(enabled ? (int)(22 + 14 * hover) : 14, 255, 255, 255));
            _renderer.DrawTextStr(label, rect, 10.0f, true, enabled ? theme.TextPrimary : Color.FromArgb(255, 110, 110, 116), hAlign: StringAlignment.Center);
            if (enabled && ControlVisible(rect)) _renderer.AddHitRegion($"btn-{label}", rect, onClick);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            float lx = e.X / _uiScale;
            float ly = e.Y / _uiScale;
            _mouseX = lx;
            _mouseY = ly;
            // Immediately show/dismiss hover info tooltips without requiring a click outside
            string nowTip = "";
            for (int i = 0; i < _infoBadges.Count; ++i)
            {
                if (_infoBadges[i].Rect.Contains(lx, ly)) { nowTip = _infoBadges[i].Text; break; }
            }
            if (nowTip != _lastInfoTipText)
            {
                _lastInfoTipText = nowTip;
                RequestRender();
            }
            // A click outside a Configs field lets the field go.
            if (_cfgFocus != 0)
            {
                bool inField = _cfgNameRect.Contains(lx, ly) || _cfgPasteRect.Contains(lx, ly);
                if (!inField)
                {
                    foreach (var rowRect in _cfgProfileRects)
                        if (rowRect.Contains(lx, ly)) { inField = _cfgFocus == 3; break; }
                }
                if (!inField)
                {
                    _cfgFocus = 0;
                    _cfgRenameIdx = -1;
                    RequestRender();
                }
            }
            if (e.Button == MouseButtons.Left && _searchFocused &&
                !SearchFieldRect.Contains(lx, ly))
            {
                _searchFocused = false;
                _lastAnimMs = Environment.TickCount64;
                if (!_animTimer.Enabled) _animTimer.Start();
                RequestRender();
            }
            bool handled = false;
            if (e.Button == MouseButtons.Right && _state.ActiveSettingsCat == SettingsCategory.Widgets)
            {
                string hId = _renderer.HoverId(lx, ly);
                if (!string.IsNullOrEmpty(hId) && hId.StartsWith("wcard-", StringComparison.Ordinal))
                {
                    string wid = hId.Substring(6);
                    _state.TogglePinnedNotchWidget(wid);
                    NotifyChanged();
                    RenderNow();
                    return;
                }
            }
            if (e.Button == MouseButtons.Left && _state.ActiveSettingsCat == SettingsCategory.Widgets)
            {
                if (!_wheelRect.IsEmpty)
                {
                    float cx = _wheelRect.X + _wheelRect.Width * 0.5f;
                    float cy = _wheelRect.Y + _wheelRect.Height * 0.5f;
                    float r = _wheelRect.Width * 0.5f + 4.0f;
                    if ((lx - cx) * (lx - cx) + (ly - cy) * (ly - cy) <= r * r)
                    {
                        _draggingWheel = true;
                        Capture = true;
                        UpdateWheelFromPoint(lx, ly);
                        RenderNow();
                        return;
                    }
                }
                if (!_valBarRect.IsEmpty && lx >= _valBarRect.X - 6 && lx <= _valBarRect.Right + 6 && ly >= _valBarRect.Y - 8 && ly <= _valBarRect.Bottom + 8)
                {
                    _draggingValBar = true;
                    Capture = true;
                    UpdateValBarFromPoint(lx);
                    RenderNow();
                    return;
                }
            }
            if (e.Button == MouseButtons.Left && _state.ActiveSettingsCat == SettingsCategory.Island)
            {
                // Pick up an enabled Notch Module by its 6-dot grip handle (or row body outside buttons)
                foreach (var slot in _moduleDragSlots)
                {
                    var dragZone = new RectangleF(slot.RowRect.X, slot.RowRect.Y, slot.RowRect.Width - 124.0f, slot.RowRect.Height);
                    if (dragZone.Contains(lx, ly))
                    {
                        _dragModulePid = slot.Pid;
                        _dragModuleOffsetY = ly - slot.RowRect.Y;
                        _dragModuleCurY = slot.RowRect.Y;
                        _dragModuleTargetY = slot.RowRect.Y;
                        _dragModuleName = slot.Name;
                        _dragModuleSub = slot.Sub;
                        Capture = true;
                        Cursor = Cursors.SizeNS;
                        _lastAnimMs = Environment.TickCount64;
                        if (!_animTimer.Enabled) _animTimer.Start();
                        RenderNow();
                        return;
                    }
                }
            }
            if (e.Button == MouseButtons.Left && _state.ActiveSettingsCat == SettingsCategory.LockScreen && _lockCanvasCards.Count > 0)
            {
                for (int i = _lockCanvasCards.Count - 1; i >= 0; i--)
                {
                    var card = _lockCanvasCards[i];
                    if (card.Rect.Contains(lx, ly))
                    {
                        _draggingLockWidgetId = card.Id;
                        _dragLockOffX = lx - card.Rect.X;
                        _dragLockOffY = ly - card.Rect.Y;
                        Capture = true;
                        Cursor = Cursors.SizeAll;
                        RenderNow();
                        return;
                    }
                }
            }
            try { handled = _renderer.DispatchClick(lx, ly); }
            catch { /* never let a control action crash the window */ }
            if (handled)
            {
                _lastAnimMs = Environment.TickCount64;
                _animTimer.Start();
                if (Visible) RenderNow();
                return;
            }
            if (_versionDropdownOpen)
            {
                _versionDropdownOpen = false;
                RenderNow();
                return;
            }
            if (_langDropdownOpen)
            {
                _langDropdownOpen = false;
                RenderNow();
                return;
            }
            if (e.Button == MouseButtons.Left && ly < TopBarHeight && lx < LogicalWidth - 44)
            {
                Point pt = Cursor.Position;
                _dragOffX = pt.X - Left;
                _dragOffY = pt.Y - Top;
                _draggingTitlebar = true;
                Capture = true;
            }
        }

        private long _lastHoverPaintMs = 0;

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float lx = e.X / _uiScale;
            float ly = e.Y / _uiScale;
            _mouseX = lx;
            _mouseY = ly;
            // Immediately show/dismiss hover info tooltips without requiring a click outside
            string nowTip = "";
            for (int i = 0; i < _infoBadges.Count; ++i)
            {
                if (_infoBadges[i].Rect.Contains(lx, ly)) { nowTip = _infoBadges[i].Text; break; }
            }
            if (nowTip != _lastInfoTipText)
            {
                _lastInfoTipText = nowTip;
                RequestRender();
            }
            if (_draggingTitlebar)
            {
                if ((e.Button & MouseButtons.Left) == 0 || (Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _draggingTitlebar = false;
                    if (Capture) Capture = false;
                    _bgCacheBounds = Rectangle.Empty;
                    RequestRender();
                    return;
                }
                Point pt = Cursor.Position;
                Location = new Point(pt.X - _dragOffX, pt.Y - _dragOffY);
                OnTitleDragMoved();
                return;
            }
            long now = Environment.TickCount64;
            if (_draggingWheel)
            {
                if ((e.Button & MouseButtons.Left) == 0 || (Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _draggingWheel = false;
                    if (Capture) Capture = false;
                    return;
                }
                UpdateWheelFromPoint(lx, ly);
                if (now - _lastHoverPaintMs >= 16) { _lastHoverPaintMs = now; RenderNow(); }
                return;
            }
            if (_draggingValBar)
            {
                if ((e.Button & MouseButtons.Left) == 0 || (Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _draggingValBar = false;
                    if (Capture) Capture = false;
                    return;
                }
                UpdateValBarFromPoint(lx);
                if (now - _lastHoverPaintMs >= 16) { _lastHoverPaintMs = now; RenderNow(); }
                return;
            }
            if (_dragModulePid.HasValue)
            {
                if ((e.Button & MouseButtons.Left) == 0 || (Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _dragModulePid = null;
                    Cursor = Cursors.Default;
                    if (Capture) Capture = false;
                    NotifyChanged();
                    RenderNow();
                    return;
                }
                _dragModuleTargetY = ly - _dragModuleOffsetY;
                float dragMidY = _dragModuleTargetY + 26.0f;
                var order = _state.Settings.PanelOrder;
                int curPos = order.IndexOf(_dragModulePid.Value);
                if (curPos >= 0)
                {
                    int targetPos = curPos;
                    foreach (var slot in _moduleDragSlots)
                    {
                        float slotMid = slot.RowRect.Y + slot.RowRect.Height * 0.5f;
                        if (dragMidY < slotMid && slot.OrderPos < targetPos)
                            targetPos = slot.OrderPos;
                        else if (dragMidY > slotMid && slot.OrderPos > targetPos)
                            targetPos = slot.OrderPos;
                    }
                    if (targetPos != curPos && targetPos >= 0 && targetPos < order.Count)
                    {
                        PanelId movedPid = order[curPos];
                        order.RemoveAt(curPos);
                        order.Insert(targetPos, movedPid);
                        _onSettingsChanged?.Invoke();
                    }
                }
                if (now - _lastHoverPaintMs >= 16)
                {
                    _lastHoverPaintMs = now;
                    if (!_animTimer.Enabled) { _lastAnimMs = now; _animTimer.Start(); }
                    RenderNow();
                }
                return;
            }
            if (!string.IsNullOrEmpty(_draggingLockWidgetId))
            {
                if ((e.Button & MouseButtons.Left) == 0 || (Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _draggingLockWidgetId = null;
                    Cursor = Cursors.Default;
                    if (Capture) Capture = false;
                    ConfigManager.SaveAtomic(_state);
                    WallpaperService.SyncCurrentWallpaperToLockScreen(_state);
                    RenderNow();
                    return;
                }
                var cardEntry = _lockCanvasCards.Find(c => c.Id == _draggingLockWidgetId);
                float cw = cardEntry.Rect.Width > 1 ? cardEntry.Rect.Width : 110.0f;
                float ch = cardEntry.Rect.Height > 1 ? cardEntry.Rect.Height : 38.0f;
                float maxX = Math.Max(1.0f, _lockCanvasRect.Width - cw);
                float maxY = Math.Max(1.0f, _lockCanvasRect.Height - ch);
                float nx = Math.Clamp((lx - _dragLockOffX - _lockCanvasRect.X) / maxX, 0.0f, 1.0f);
                float ny = Math.Clamp((ly - _dragLockOffY - _lockCanvasRect.Y) / maxY, 0.0f, 1.0f);
                _state.Settings.LockScreenWidgetCoords ??= new Dictionary<string, float[]>();
                _state.Settings.LockScreenWidgetCoords[_draggingLockWidgetId] = new[] { nx, ny };
                if (now - _lastHoverPaintMs >= 16) { _lastHoverPaintMs = now; RenderNow(); }
                return;
            }
            bool draggingControl = (e.Button & MouseButtons.Left) != 0;
            if (draggingControl)
            {
                try { _renderer.DispatchDrag(lx, ly); }
                catch { }
                if (now - _lastHoverPaintMs >= 16)
                {
                    _lastHoverPaintMs = now;
                    _lastAnimMs = now;
                    if (!_animTimer.Enabled) _animTimer.Start();
                    RenderNow();
                }
                return;
            }
            // Hover only: let the 60fps animation timer drive smooth hover easing
            // instead of double-rendering synchronously on every mouse move event.
            if (now - _lastHoverPaintMs >= 32)
            {
                _lastHoverPaintMs = now;
                if (!_animTimer.Enabled)
                {
                    _lastAnimMs = now;
                    _animTimer.Start();
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _renderer.ClearActiveDrag();
            bool wasDraggingTitle = _draggingTitlebar;
            bool wasDraggingMod = _dragModulePid.HasValue;
            bool wasDraggingLock = !string.IsNullOrEmpty(_draggingLockWidgetId);
            _draggingTitlebar = false;
            _draggingWheel = false;
            _draggingValBar = false;
            _dragModulePid = null;
            _draggingLockWidgetId = null;
            Cursor = Cursors.Default;
            Capture = false;
            if (wasDraggingLock)
            {
                _state.Settings.SyncWallpaperToLockScreen = true;
                ConfigManager.SaveAtomic(_state);
                WallpaperService.SyncCurrentWallpaperToLockScreen(_state);
                NotifyChanged();
                RenderNow();
            }
            if (wasDraggingMod)
            {
                NotifyChanged();
                RenderNow();
            }
            if (wasDraggingTitle)
            {
                if (Width >= 600 && Height >= 400) _normalBounds = Bounds;
                _bgCacheBounds = Rectangle.Empty;
                RequestRender();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                FlushPendingSave();
                _saveTimer.Dispose();
                _animTimer.Dispose();
                _wheelBitmap?.Dispose();
                _bgCacheBitmap?.Dispose();
                try { _widgetPreviewForm?.Dispose(); } catch { }
                _widgetPreviewForm = null;
                _wheelBitmap = null;
                _bgCacheBitmap = null;
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
