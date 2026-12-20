using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // Desktop widget surface.
    //
    // One window per widget, parented to the desktop layer (WorkerW) so it
    // stays under normal windows and survives Show Desktop. Each WidgetType has
    // its own renderer - no shared "PC stats" fallback - and the interactive
    // ones register hit regions instead of guessing from mouse coordinates.
    // ========================================================================
    public sealed class DesktopWidgetForm : Form
    {
        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer;
        private readonly bool _ownsRenderer = true;
        private readonly System.Windows.Forms.Timer _analogSweepTimer;
        private readonly float[] _netHist = new float[24];
        private int _quoteIndex = Math.Abs(DateTime.Today.DayOfYear);
        internal static readonly string[] CuratedQuotes =
        {
            "Simplicity is the ultimate sophistication.",
            "Focus on the signal, ignore the noise.",
            "Small daily progress builds extraordinary results.",
            "Make it work, make it right, make it fast.",
            "Stay hungry. Stay foolish.",
            "Design is not just what it looks like — it is how it works.",
            "Your attention is your most valuable currency.",
            "Ship clean, iterate fast, keep raising the bar."
        };
        private readonly bool _previewOnly;
        public WidgetType WidgetType { get; }
        public int StyleMode { get; set; } = 0; // 0 glass, 1 dark, 2 light, 3 text only
        public Color CustomAccent { get; set; } = Color.FromArgb(255, 239, 237, 232);
        // 0 = follow Settings global widget color; non-zero = per-widget color set via right-click "Choose colour..."
        public int CustomColorArgb { get; set; } = 0;
        public int ScalePercent { get; private set; } = 100;

        private bool _isDragging;
        private bool _isResizing;
        private bool _pointerInside;
        private Point _resizeStartCursor;
        private int _resizeStartScale;
        private float _hoverX = -9999.0f;
        private float _hoverY = -9999.0f;
        private int _dragOffsetX;
        private int _dragOffsetY;
        private int _screenX;
        private int _screenY;
        private bool _layerAttached;
        private int _layerOriginX;
        private int _layerOriginY;

        private Bitmap _photo;
        private string _photoPath = "";
        private long _photoScanMs;
        private List<string> _photoFiles = new();
        private int _photoIndex;

        private static readonly object BatterySync = new();
        private static List<BatteryReading> _batteries = new();
        private static long _batteryScanMs;
        private static bool _batteryScanInFlight;

        private readonly float[] _sparkCpu = new float[TelemetryHistory.Capacity];
        private readonly float[] _sparkGpu = new float[TelemetryHistory.Capacity];
        private readonly float[] _sparkRam = new float[TelemetryHistory.Capacity];
        private readonly float[] _sparkDown = new float[TelemetryHistory.Capacity];
        private readonly float[] _sparkUp = new float[TelemetryHistory.Capacity];

        private sealed class BatteryReading
        {
            public string Name = "Battery";
            public int Percent;
            public bool Charging;
            public bool HasPercent;
        }

        public DesktopWidgetForm(GlobalAppState state, WidgetType type, int x, int y,
            bool previewOnly = false, LiquidGlassRenderer previewTarget = null)
        {
            _state = state;
            _previewOnly = previewOnly;
            WidgetType = type;
            // Settings previews share the Settings surface directly: no hidden
            // renderer and no per-frame swap. The host owns that renderer.
            if (previewOnly && previewTarget != null)
            {
                _renderer = previewTarget;
                _ownsRenderer = false;
            }
            else
            {
                _renderer = new LiquidGlassRenderer();
            }
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            _screenX = x;
            _screenY = y;
            Bounds = new Rectangle(x, y, BaseWidth(type), BaseHeight(type));
            if (type == WidgetType.DayClock || type == WidgetType.AnalogClock || type == WidgetType.PlainWeather || type == WidgetType.MinimalClock)
                StyleMode = 3; // Float directly on wallpaper with zero box/clutter
            CustomAccent = Color.FromArgb(_state.Settings.DayClockAccentColorArgb);
            if (!previewOnly) UpdateStockWidget();
            if (!previewOnly && (type == WidgetType.AnalogClock || type == WidgetType.VinylPlayer || type == WidgetType.LyricsCard))
            {
                // Smooth 20fps sweeping second hand / spinning vinyl / animated lyrics (media widgets idle at 0% CPU when paused)
                _analogSweepTimer = new System.Windows.Forms.Timer { Interval = 50 };
                _analogSweepTimer.Tick += (_, _) =>
                {
                    if (IsDisposed || !Visible) return;
                    if ((type == WidgetType.VinylPlayer || type == WidgetType.LyricsCard) && !_state.Media.IsPlaying) return;
                    RenderNow();
                };
                _analogSweepTimer.Start();
            }
        }

        private static int BaseWidth(WidgetType t) => t switch
        {
            WidgetType.DayClock => 560,
            WidgetType.AnalogClock => 200,
            WidgetType.Calendar => 282,
            WidgetType.TodoList => 248,
            WidgetType.Photos => 264,
            WidgetType.PcStats => 282,
            WidgetType.StockPrices => 250,
            WidgetType.NowPlaying => 324,
            WidgetType.FlipClock => 264,
            WidgetType.NetSpeed => 246,
            WidgetType.Countdown => 236,
            WidgetType.DailyQuote => 286,
            WidgetType.OnlineFriends => 296,
            WidgetType.MinimalClock => 260,
            WidgetType.VinylPlayer => 292,
            WidgetType.AlbumCard => 196,
            WidgetType.LyricsCard => 272,
            WidgetType.Batteries => 244,
            WidgetType.FocusTimer => 282,
            WidgetType.CustomTile => 228,
            WidgetType.Clock => 214,
            WidgetType.WorldClock => 224,
            _ => 214
        };

        private static int BaseHeight(WidgetType t) => t switch
        {
            WidgetType.DayClock => 240,
            WidgetType.AnalogClock => 200,
            WidgetType.Calendar => 113,
            WidgetType.TodoList => 178,
            WidgetType.Photos => 178,
            WidgetType.PcStats => 148,
            WidgetType.StockPrices => 152,
            WidgetType.NowPlaying => 112,
            WidgetType.FlipClock => 118,
            WidgetType.NetSpeed => 116,
            WidgetType.Countdown => 112,
            WidgetType.DailyQuote => 114,
            WidgetType.OnlineFriends => 196,
            WidgetType.MinimalClock => 116,
            WidgetType.VinylPlayer => 116,
            WidgetType.AlbumCard => 196,
            WidgetType.LyricsCard => 312,
            WidgetType.Batteries => 148,
            WidgetType.FocusTimer => 113,
            WidgetType.CustomTile => 122,
            WidgetType.Clock => 116,
            WidgetType.WorldClock => 122,
            _ => 122
        };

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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_previewOnly) return;
            WindowsSystemHooks.RegisterOwnedWindow(Handle);
            TryAttachToDesktopLayer();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (!_previewOnly) WindowsSystemHooks.UnregisterOwnedWindow(Handle);
            base.OnHandleDestroyed(e);
        }

        // WinForms re-applies its own window style after OnHandleCreated, which
        // resets the child parenting. Re-attach once the form is fully shown and
        // schedule an automatic glass settle repaint so blur/glass loads immediately
        // without requiring the user to hover over the widget.
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            AttachAndRender();
            var settle = new System.Windows.Forms.Timer { Interval = 95 };
            int passes = 0;
            settle.Tick += (_, _) =>
            {
                if (IsDisposed || !IsHandleCreated) { settle.Stop(); settle.Dispose(); return; }
                RenderNow();
                if (++passes >= 2) { settle.Stop(); settle.Dispose(); }
            };
            settle.Start();
        }

        private string _lastRefreshKey = "";

        public void ForceRenderNow()
        {
            _lastRefreshKey = "";
            RenderNow();
        }

        public int ScreenX => _screenX;
        public int ScreenY => _screenY;

        public void MoveAndScale(int x, int y, int scalePercent)
        {
            _screenX = x;
            _screenY = y;
            if (scalePercent >= 50 && scalePercent <= 200 && scalePercent != ScalePercent)
                ApplyScale(scalePercent, keepTopLeft: true);
            else
                PositionWindow();
            ForceRenderNow();
        }

        // The 1 Hz tick used to repaint every widget (and re-capture the glass)
        // even when nothing visible changed. Widgets that only show minutes are
        // repainted once a minute; live gauges and media widgets update every second.
        public void RefreshIfStale()
        {
            string minute = DateTime.Now.ToString("yyyyMMddHHmm");
            var st = _state.Settings;
            string look = $"{(int)st.Theme}:{(int)st.CardBackground}:{(int)st.GlassBlurRadius}:{st.FontIndex}:{st.AccentColorArgb}:{st.DayClockAccentColorArgb}:{st.DayClockStyle}:{st.TextScale:0.00}:{st.WeatherTempC}:{st.WeatherCondition}:{st.WeatherCity}";
            string mediaKey = $"{_state.Media.HasSession}:{_state.Media.IsPlaying}:{_state.Media.Title}:{(int)_state.Media.PositionSec}";
            string key = WidgetType switch
            {
                WidgetType.FocusTimer or WidgetType.PcStats or WidgetType.Batteries
                    => minute + ":" + DateTime.Now.Second + ":" + look,
                WidgetType.DayClock when string.Equals(st.DayClockStyle, "cyber", StringComparison.OrdinalIgnoreCase)
                    => minute + ":" + DateTime.Now.Second + ":" + look + ":" + mediaKey,
                WidgetType.NowPlaying or WidgetType.DayClock or WidgetType.LyricsCard or WidgetType.VinylPlayer or WidgetType.AlbumCard
                    => minute + ":" + look + ":" + mediaKey + ":" + _state.Media.ActiveLyricIndex + ":" + (_state.Media.Lyrics?.Count ?? 0) + ":" + _state.Media.LyricsFetching,
                _ => minute + ":" + look
            };
            if (key == _lastRefreshKey) return;
            _lastRefreshKey = key;
            RenderNow();
        }

        public void AttachAndRender()
        {
            if (IsDisposed || !IsHandleCreated) return;
            TryAttachToDesktopLayer();
            PositionWindow();
            RenderNow();
        }

        // WorkerW can move to (0,0) on every shell build we target; if it does
        // not, staying top-level at HWND_BOTTOM is safer than mis-parenting and
        // jumping the widget across the screen.
        private void TryAttachToDesktopLayer()
        {
            if (IsDisposed || !IsHandleCreated) return;
            _layerOriginX = 0;
            _layerOriginY = 0;
            _layerAttached = DesktopLayer.Attach(Handle, asWallpaper: false);
            PositionWindow();
        }

        // _screenX/_screenY are authoritative. WinForms raises LocationChanged while
        // it re-parents/resets styles during Show, and copying those transient values
        // poisoned the position (widgets ended up off-screen). Dragging updates the
        // screen coordinates explicitly instead.

        public void MoveToDisplay(int displayIndex)
        {
            Screen[] screens = Screen.AllScreens;
            if (screens.Length == 0) return;
            int idx = Math.Clamp(displayIndex, 0, screens.Length - 1);
            Rectangle work = screens[idx].WorkingArea;
            _screenX = work.Left + Math.Max(16, (work.Width - Width) / 2);
            _screenY = work.Top + Math.Max(24, (work.Height - Height) / 3);
            PositionWindow();
            RenderNow();
            AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, this);
            ConfigManager.SaveAtomic(_state);
        }

        public void ApplyScale(int percent, bool keepTopLeft = false)
        {
            ScalePercent = Math.Clamp(percent, 60, 200);
            float k = ScalePercent / 100.0f;
            int cx = _screenX + Width / 2;
            int cy = _screenY + Height / 2;
            int w = Math.Max(120, (int)MathF.Round(BaseWidth(WidgetType) * k));
            int h = Math.Max(80, (int)MathF.Round(BaseHeight(WidgetType) * k));
            Width = w;
            Height = h;
            if (!keepTopLeft)
            {
                _screenX = cx - w / 2;
                _screenY = cy - h / 2;
            }
            PositionWindow();
            RenderNow();
            AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, this);
        }

        private void PositionWindow()
        {
            if (_previewOnly || IsDisposed || !IsHandleCreated) return;
            Point at = PresentPoint();
            Win32Layered.SetWindowPos(Handle, new IntPtr(1), at.X, at.Y, Width, Height, 0x0010 | 0x0001);
        }

        // A layered child of WorkerW positions itself in the parent's client area,
        // not in screen coordinates. Using screen coordinates here drew every
        // attached widget off its intended spot (or off-screen entirely).
        private Point PresentPoint()
        {
            return new Point(_screenX, _screenY);
        }

        public bool SavePreview(string path) => _renderer.SaveSurfacePng(path);

        // Draws the real desktop-widget content (the same routines RenderNow uses)
        // into another renderer, scaled into a selection-card preview rectangle.
        // One instance can draw every widget type, so Settings keeps a single
        // guarded preview renderer instead of one hidden form per card.
        //
        // Any exception is contained here and reported as false: a broken widget
        // preview must never abort the Settings frame.
        public bool DrawPreviewTo(WidgetType type, RectangleF dest)
        {
            if (IsDisposed || _renderer?.G == null || dest.Width <= 4 || dest.Height <= 4) return false;

            int baseW = BaseWidth(type), baseH = BaseHeight(type);
            if (Width != baseW || Height != baseH)
            {
                Width = baseW;
                Height = baseH;
            }

            Graphics g = null;
            GraphicsState saved = null;
            try
            {
                g = _renderer.G;
                saved = g.Save();

                float k = Math.Min(dest.Width / baseW, dest.Height / baseH);
                float drawW = baseW * k, drawH = baseH * k;
                float dx = dest.X + (dest.Width - drawW) * 0.5f;
                float dy = dest.Y + (dest.Height - drawH) * 0.5f;

                // The selection cards are always dark, so a light app theme would draw
                // dark ink on a dark card. Preview against the shared dark widget palette.
                ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
                if (theme.IsLight) theme = ThemeSpec.Get(SurfaceTheme.Black);

                Color pickerCol = Color.FromArgb(_state.Settings.DayClockAccentColorArgb);
                bool hasCustomWidgetColor = pickerCol.A >= 30 && pickerCol.ToArgb() != Color.White.ToArgb();
                Color ink = hasCustomWidgetColor || type == WidgetType.DayClock ? pickerCol : theme.TextPrimary;
                Color muted = theme.TextMuted;
                Color faint = theme.TextFaint;
                Color accent = hasCustomWidgetColor
                    ? pickerCol
                    : (_state.Settings.AccentColorArgb != 0 ? Color.FromArgb(_state.Settings.AccentColorArgb) : theme.Accent);

                g.TranslateTransform(dx, dy);
                g.ScaleTransform(k, k);

                var card = new RectangleF(1, 1, baseW - 2, baseH - 2);
                using GraphicsPath clip = RoundedPath(card, 18.0f);
                // Intersect, never replace: the Settings scroll viewport clip must
                // survive so a scrolled card cannot paint above the widget pane.
                g.SetClip(clip, CombineMode.Intersect);

                // The pinned widget's dark glass card, at the same proportions as the
                // window the user sees on the desktop.
                _renderer.FillRoundedRect(card, 18.0f, Color.FromArgb(246, 17, 17, 20));
                using (var sheen = new LinearGradientBrush(
                    new RectangleF(card.X, card.Y, card.Width, card.Height * 0.55f),
                    Color.FromArgb(24, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90.0f))
                {
                    g.FillRectangle(sheen, card);
                }
                using (var rim = new Pen(Color.FromArgb(60, 255, 255, 255), 1.3f))
                    g.DrawPath(rim, clip);

                DateTime now = DateTime.Now;
                switch (type)
                {
                    case WidgetType.DayClock: DrawDayClock(now, ink, muted, faint); break;
                    case WidgetType.AnalogClock: DrawAnalogClock(now, ink, muted, accent); break;
                    case WidgetType.Clock: DrawClock(now, ink, muted); break;
                    case WidgetType.WorldClock: DrawWorldClock(now, ink, muted); break;
                    case WidgetType.MinimalWeather:
                    case WidgetType.PlainWeather: DrawWeather(now, ink, muted); break;
                    case WidgetType.Calendar: DrawCalendar(now, ink, muted, faint, accent); break;
                    case WidgetType.TodoList: DrawTodo(ink, muted, faint, accent); break;
                    case WidgetType.Photos: DrawPhotos(ink, muted, accent); break;
                    case WidgetType.Batteries: DrawBatteries(ink, muted, faint, accent); break;
                    case WidgetType.FocusTimer: DrawFocusTimer(ink, muted, accent); break;
                    case WidgetType.PcStats: DrawPcStats(ink, muted, faint); break;
                    case WidgetType.NowPlaying: DrawNowPlaying(ink, muted, accent); break;
                    case WidgetType.MinimalClock: DrawMinimalClock(now, ink, muted); break;
                    case WidgetType.VinylPlayer: DrawVinylPlayer(ink, muted, accent); break;
                    case WidgetType.AlbumCard: DrawAlbumCard(ink, muted, accent); break;
                    case WidgetType.LyricsCard: DrawLyricsCard(ink, muted, accent); break;
                    case WidgetType.FlipClock: DrawFlipClock(now, ink, muted, accent); break;
                    case WidgetType.NetSpeed: DrawNetSpeed(ink, muted, accent); break;
                    case WidgetType.Countdown: DrawCountdown(now, ink, muted, accent); break;
                    case WidgetType.DailyQuote: DrawDailyQuote(ink, muted, accent); break;
                    case WidgetType.OnlineFriends: DrawOnlineFriends(ink, muted, faint, accent); break;
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (saved != null && g != null)
                {
                    try { g.Restore(saved); } catch { }
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_WINDOWPOSCHANGING = 0x0046;
            const int WM_DISPLAYCHANGE = 0x007E;
            const int WM_SETTINGCHANGE = 0x001A;
            if (m.Msg == WM_WINDOWPOSCHANGING && !_isDragging)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
                wp.hwndInsertAfter = new IntPtr(1); // HWND_BOTTOM: stay under active windows
                wp.flags &= ~0x0004u; // Clear SWP_NOZORDER so bottom placement holds
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            if (m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_SETTINGCHANGE)
            {
                // A monitor change, wallpaper change, or Explorer restart invalidates the layer
                // host and cached wallpaper glass; invalidate cache, re-host, and repaint.
                DesktopLayer.Reset();
                _layerAttached = false;
                SkiaLiquidGlass.InvalidateWallpaperCache();
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    TryAttachToDesktopLayer();
                    PositionWindow();
                    AuxiliaryWindows.SyncWallpaperChangeIfNeeded(_state, force: true);
                    ForceRenderNow();

                    // Second pass 350ms later in case Windows finishes writing TranscodedWallpaper asynchronously
                    var settle = new System.Windows.Forms.Timer { Interval = 350 };
                    settle.Tick += (_, _) =>
                    {
                        settle.Stop();
                        settle.Dispose();
                        if (IsDisposed || !IsHandleCreated) return;
                        SkiaLiquidGlass.InvalidateWallpaperCache();
                        ForceRenderNow();
                    };
                    settle.Start();
                }));
            }
            base.WndProc(ref m);
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            // Desktop widgets sample the wallpaper directly via RenderWidgetGlass, so they never need
            // WDA_EXCLUDEFROMCAPTURE and stay visible in Snipping Tool (unless HideFromScreenshots is on).
            Win32Layered.SetWindowDisplayAffinity(
                Handle,
                _state.Settings.HideFromScreenshots ? Win32Layered.WDA_EXCLUDEFROMCAPTURE : Win32Layered.WDA_NONE);
            PositionWindow();

            try
            {
                if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
                _renderer.ClearHitRegions();

                ThemeSpec globalTheme = ThemeSpec.Get(_state.Settings.Theme);
                var box = new RectangleF(2, 2, Width - 4, Height - 4);
                bool noBackground = StyleMode == 3;
                bool isLightSurface = StyleMode == 2 || (StyleMode == 0 && globalTheme.IsLight);
                bool useGlass = StyleMode == 0 && !isLightSurface;
                bool drewGlass = false;
                if (noBackground)
                {
                    // Tighten the invisible 1/255 alpha hit-box on DayClock to match only visible rows
                    // so empty space below it doesn't block clicks on overlapping widgets underneath!
                    RectangleF hitBox = box;
                    if (WidgetType == WidgetType.DayClock && string.Equals(_state.Settings.DayClockStyle ?? "mond", "mond", StringComparison.OrdinalIgnoreCase))
                    {
                        var ds = _state.Settings;
                        float dk = ScalePercent / 100.0f;
                        float usedH = 26.0f * dk;
                        if (ds.DayClockShowWeekday) usedH += 68.0f * dk;
                        if (ds.DayClockShowDate) usedH += 30.0f * dk;
                        if (ds.DayClockShowTime) usedH += 28.0f * dk;
                        if (ds.DayClockShowNowPlaying && _state.Media.HasSession) usedH += 94.0f * dk;
                        if (ds.DayClockShowWeather || ds.DayClockShowRecycleBin) usedH = box.Height;
                        hitBox = new RectangleF(box.X, box.Y, box.Width, Math.Clamp(usedH, 48.0f * dk, box.Height));
                    }
                    _renderer.FillRoundedRect(hitBox, 18.0f, Color.FromArgb(1, 0, 0, 0));
                    if (_pointerInside && !_state.Settings.LockDesktopWidgets)
                    {
                        _renderer.FillRoundedRect(hitBox, 18.0f, Color.FromArgb(14, 255, 255, 255));
                        _renderer.DrawRoundedRect(hitBox, 18.0f, Color.FromArgb(150, globalTheme.Accent.R, globalTheme.Accent.G, globalTheme.Accent.B), 1.5f);
                    }
                }
                else if (WidgetType == WidgetType.NetSpeed && StyleMode == 1)
                {
                    float cardR = 22.0f;
                    using GraphicsPath clipPath = RoundedPath(box, cardR);
                    using (var netGrad = new LinearGradientBrush(box,
                        Color.FromArgb(228, 22, 28, 40), Color.FromArgb(236, 12, 16, 26), LinearGradientMode.ForwardDiagonal))
                        _renderer.G.FillPath(netGrad, clipPath);
                    using (var rimPen = new Pen(Color.FromArgb(68, 255, 255, 255), 1.15f))
                        _renderer.G.DrawPath(rimPen, clipPath);
                    drewGlass = true;
                }
                else
                {
                    float cardR = 22.0f;
                    using GraphicsPath clipPath = RoundedPath(box, cardR);
                    Region prevClip = _renderer.G.Clip;
                    _renderer.G.SetClip(clipPath, CombineMode.Replace);
                    if (WidgetType == WidgetType.NowPlaying && StyleMode == 0 &&
                        _state.Settings.CardBackground == CardBackgroundMode.AlbumColours && _state.Media.HasSession)
                    {
                        float tSec = (float)(Environment.TickCount64 / 1000.0);
                        _renderer.RenderAlbumBackdrop(_state.Media, 2, 2, Width - 4, Height - 4, 0.96f, tSec, expandedRibbed: true);
                        drewGlass = true;
                    }
                    else if (useGlass)
                    {
                        drewGlass = _renderer.RenderWidgetGlassBackdrop(
                            new Rectangle(_screenX, _screenY, Width, Height),
                            2, 2, Width - 4, Height - 4, _state.Settings.GlassBlurRadius,
                            cornerSheen: 0.85f);
                        if (drewGlass && !isLightSurface)
                        {
                            _renderer.ApplyAdaptiveGlassLegibilityScrim(box, cardR, _state.Settings.Theme, minAlpha: 28, maxAlpha: 168);
                        }
                    }
                    if (!drewGlass)
                    {
                        Color bg = StyleMode == 2 ? Color.FromArgb(245, 247, 247, 245)
                                 : StyleMode == 1 ? Color.FromArgb(242, 11, 11, 12)
                                 : globalTheme.Fill;
                        _renderer.FillRoundedRect(box, cardR, bg);
                    }
                    _renderer.G.Clip = prevClip;
                    // Crisp diagonal glass rim shine matching OpenPixel widgets
                    Color rimTop = isLightSurface ? Color.FromArgb(56, 12, 12, 14) : Color.FromArgb(useGlass ? 92 : 64, 255, 255, 255);
                    Color rimBot = isLightSurface ? Color.FromArgb(20, 12, 12, 14) : Color.FromArgb(useGlass ? 32 : 20, 255, 255, 255);
                    using var rimGrad = new LinearGradientBrush(box, rimTop, rimBot, 45.0f);
                    using var rimPen = new Pen(rimGrad, 1.15f);
                    _renderer.G.DrawPath(rimPen, clipPath);
                }

                bool hasPerWidgetColor = CustomColorArgb != 0;
                Color pickerCol = hasPerWidgetColor
                    ? Color.FromArgb(CustomColorArgb)
                    : Color.FromArgb(_state.Settings.DayClockAccentColorArgb);
                bool hasCustomWidgetColor = hasPerWidgetColor || (pickerCol.A >= 30 && pickerCol.ToArgb() != Color.White.ToArgb());
                Color ink = isLightSurface
                    ? Color.FromArgb(255, 12, 12, 14)
                    : (hasCustomWidgetColor || WidgetType == WidgetType.DayClock ? pickerCol : globalTheme.TextPrimary);

                // Contrast guard: on dark/glass card widgets (like Calendar, Stats, Todo), never let
                // a global black DayClock color make text invisible against a black/dark background!
                if (!isLightSurface && !noBackground && !hasPerWidgetColor)
                {
                    float inkLum = (0.2126f * ink.R + 0.7152f * ink.G + 0.0722f * ink.B) / 255.0f;
                    if (inkLum < 0.22f)
                        ink = globalTheme.TextPrimary;
                }

                Color muted = isLightSurface ? Color.FromArgb(255, 82, 82, 88) : globalTheme.TextMuted;
                Color faint = isLightSurface ? Color.FromArgb(255, 128, 128, 134) : globalTheme.TextFaint;
                Color accent = hasCustomWidgetColor
                    ? pickerCol
                    : (_state.Settings.AccentColorArgb != 0 ? Color.FromArgb(_state.Settings.AccentColorArgb) : globalTheme.Accent);
                if (!isLightSurface && !noBackground && !hasPerWidgetColor)
                {
                    float accLum = (0.2126f * accent.R + 0.7152f * accent.G + 0.0722f * accent.B) / 255.0f;
                    if (accLum < 0.22f)
                        accent = globalTheme.Accent;
                }
                if (StyleMode == 2 && !hasCustomWidgetColor) accent = ThemeSpec.AdaptiveInkForBackground(ink);

                DateTime now = DateTime.Now;
                switch (WidgetType)
                {
                    case WidgetType.DayClock: DrawDayClock(now, ink, muted, faint); break;
                    case WidgetType.AnalogClock: DrawAnalogClock(now, ink, muted, accent); break;
                    case WidgetType.Clock: DrawClock(now, ink, muted); break;
                    case WidgetType.WorldClock: DrawWorldClock(now, ink, muted); break;
                    case WidgetType.MinimalWeather:
                    case WidgetType.PlainWeather: DrawWeather(now, ink, muted); break;
                    case WidgetType.Calendar: DrawCalendar(now, ink, muted, faint, accent); break;
                    case WidgetType.TodoList: DrawTodo(ink, muted, faint, accent); break;
                    case WidgetType.Photos: DrawPhotos(ink, muted, accent); break;
                    case WidgetType.Batteries: DrawBatteries(ink, muted, faint, accent); break;
                    case WidgetType.FocusTimer: DrawFocusTimer(ink, muted, accent); break;
                    case WidgetType.PcStats: DrawPcStats(ink, muted, faint); break;
                    case WidgetType.StockPrices: DrawStocks(ink, muted, faint, accent); break;
                    case WidgetType.NowPlaying: DrawNowPlaying(ink, muted, accent); break;
                    case WidgetType.MinimalClock: DrawMinimalClock(now, ink, muted); break;
                    case WidgetType.VinylPlayer: DrawVinylPlayer(ink, muted, accent); break;
                    case WidgetType.AlbumCard: DrawAlbumCard(ink, muted, accent); break;
                    case WidgetType.LyricsCard: DrawLyricsCard(ink, muted, accent); break;
                    case WidgetType.FlipClock: DrawFlipClock(now, ink, muted, accent); break;
                    case WidgetType.NetSpeed: DrawNetSpeed(ink, muted, accent); break;
                    case WidgetType.Countdown: DrawCountdown(now, ink, muted, accent); break;
                    case WidgetType.DailyQuote: DrawDailyQuote(ink, muted, accent); break;
                    case WidgetType.OnlineFriends: DrawOnlineFriends(ink, muted, faint, accent); break;
                    case WidgetType.CustomTile: DrawCustomTile(ink, muted, faint, accent); break;
                    default: DrawPcStats(ink, muted, faint); break;
                }

                // Subtle interactive resize & drag affordances when hovered (unlocked widgets only; MinimalClock stays pure & buttonless)
                if (_pointerInside && !_state.Settings.LockDesktopWidgets && WidgetType != WidgetType.MinimalClock)
                {
                    // Crisp accent focus ring + mini widget name pill so overlapping widgets are never ambiguous
                    if (!noBackground)
                    {
                        _renderer.DrawRoundedRect(box, 22.0f, Color.FromArgb(160, accent.R, accent.G, accent.B), 1.6f);
                    }
                    string tag = WidgetType switch
                    {
                        WidgetType.DayClock => "Custom Day",
                        WidgetType.NowPlaying => "Now Playing",
                        WidgetType.AnalogClock => "Analog Clock",
                        WidgetType.FlipClock => "Flip Clock",
                        WidgetType.NetSpeed => "Net Speed",
                        WidgetType.DailyQuote => "Daily Quote",
                        WidgetType.OnlineFriends => "Online Friends",
                        WidgetType.MinimalClock => "Minimal Clock",
                        WidgetType.VinylPlayer => "Vinyl Player",
                        WidgetType.AlbumCard => "Album Cover",
                        WidgetType.LyricsCard => "Live Lyrics",
                        _ => WidgetType.ToString()
                    };
                    var tagR = new RectangleF(8.0f, 6.0f, Math.Clamp(tag.Length * 6.0f + 14.0f, 54.0f, 108.0f), 17.0f);
                    _renderer.FillRoundedRect(tagR, 8.5f, Color.FromArgb(175, 16, 16, 22));
                    _renderer.DrawTextStr(tag, tagR, 8.2f, true, Color.White, hAlign: StringAlignment.Center);

                    // Top center grab pill
                    var grabPill = new RectangleF((Width - 36.0f) * 0.5f, 5.0f, 36.0f, 3.5f);
                    _renderer.FillRoundedRect(grabPill, 2.0f, Color.FromArgb(135, ink.R, ink.G, ink.B));

                    // Top-right quick resize (-) / (+) pills
                    var minusR = new RectangleF(Width - 52.0f, 6.0f, 20.0f, 20.0f);
                    var plusR = new RectangleF(Width - 28.0f, 6.0f, 20.0f, 20.0f);
                    _renderer.FillRoundedRect(minusR, 10.0f, Color.FromArgb(150, 18, 18, 22));
                    _renderer.FillRoundedRect(plusR, 10.0f, Color.FromArgb(150, 18, 18, 22));
                    _renderer.DrawTextStr("\u2212", minusR, 11.0f, true, Color.White, hAlign: StringAlignment.Center);
                    _renderer.DrawTextStr("+", plusR, 11.0f, true, Color.White, hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion("dw-sz-minus", minusR, () =>
                    {
                        ApplyScale(Math.Clamp(ScalePercent - 15, 60, 200));
                        if (WidgetType == WidgetType.DayClock) _state.Settings.DayClockScalePercent = ScalePercent;
                        AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, this);
                        ConfigManager.SaveAtomic(_state);
                    });
                    _renderer.AddHitRegion("dw-sz-plus", plusR, () =>
                    {
                        ApplyScale(Math.Clamp(ScalePercent + 15, 60, 200));
                        if (WidgetType == WidgetType.DayClock) _state.Settings.DayClockScalePercent = ScalePercent;
                        AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, this);
                        ConfigManager.SaveAtomic(_state);
                    });

                    // Bottom-right corner resize grip (32x32 drag hit area)
                    float rx = Width - 20.0f;
                    float ry = Height - 20.0f;
                    Color gripCol = _isResizing ? accent : Color.FromArgb(190, ink.R, ink.G, ink.B);
                    _renderer.DrawLine(rx + 4, ry + 14, rx + 14, ry + 4, gripCol, 1.8f);
                    _renderer.DrawLine(rx + 9, ry + 14, rx + 14, ry + 9, gripCol, 1.8f);
                }

                _renderer.EndLayeredFrame(Handle, PresentPoint(), noBackground ? (byte)255 : (byte)246);
            }
            catch
            {
                // A bad frame must never take down the desktop: black pill, not a crash.
                try
                {
                    if (_renderer.BeginLayeredFrame(Width, Height, 1.0f))
                    {
                        _renderer.FillRoundedRect(new RectangleF(2, 2, Width - 4, Height - 4), 18, Color.FromArgb(255, 11, 11, 12));
                        _renderer.EndLayeredFrame(Handle, PresentPoint(), 246);
                    }
                }
                catch { }
            }
        }

        // ------------------------------------------------------------------
        // Day Clock
        // ------------------------------------------------------------------
        // Native C# port of Mond Desktop Clock v5.1 (zero Windhawk dependency):
        // Crisp geometric weekday stencil with drop shadow, formatted date & time
        // rows with tabular digits and drop shadows, plus optional media/weather/recycle bin.
        private void DrawDayClock(DateTime now, Color ink, Color muted, Color faint)
        {
            float k = ScalePercent / 100.0f;
            float pad = 26.0f * k;
            float innerW = Math.Max(120.0f, Width - pad * 2.0f);
            float y = 12.0f * k;
            float shadowOff = 2.0f * k;
            Color shadowCol = Color.FromArgb(145, 0, 0, 0);
            var s = _state.Settings;

            if (s.DayClockShowWeekday)
            {
                string weekday = now.ToString("dddd", System.Globalization.CultureInfo.InvariantCulture).ToUpperInvariant();
                float tracking = Math.Clamp(s.DayClockLetterSpacing, 4, 28) * k * 1.10f;
                float cap = 54.0f * k;
                // Measure exact SkiaSharp Anurati width and shrink proportionally so wide days like WEDNESDAY never clip
                float measured = UiFonts.MeasureSkiaTrackedTextWidth(useAnurati: true, cap, weekday, tracking);
                if (measured > innerW && measured > 1.0f)
                {
                    float fit = innerW / measured;
                    cap = Math.Max(14.0f * k, cap * fit);
                    tracking = Math.Max(1.0f * k, tracking * fit);
                }
                // Render weekday in the real uploaded Anurati-Regular.otf font via SkiaSharp
                UiFonts.DrawSkiaTrackedText(_renderer.G, useAnurati: true, cap, weekday, Width * 0.5f + shadowOff, y + shadowOff, tracking, shadowCol);
                UiFonts.DrawSkiaTrackedText(_renderer.G, useAnurati: true, cap, weekday, Width * 0.5f, y, tracking, ink);
                y += cap + 14.0f * k;
            }

            float smallShadow = 1.2f * k;
            if (s.DayClockShowDate)
            {
                string dateStr = now.ToString("dd MMMM, yyyy.", System.Globalization.CultureInfo.InvariantCulture).ToUpperInvariant();
                float datePx = 19.0f * k;
                float dateTrack = 2.2f * k;
                float measuredDate = UiFonts.MeasureSkiaTrackedTextWidth(useAnurati: false, datePx, dateStr, dateTrack);
                if (measuredDate > innerW && measuredDate > 1.0f)
                {
                    float fit = innerW / measuredDate;
                    datePx = Math.Max(10.0f * k, datePx * fit);
                    dateTrack = Math.Max(0.5f * k, dateTrack * fit);
                }
                UiFonts.DrawSkiaTrackedText(_renderer.G, useAnurati: false, datePx, dateStr, Width * 0.5f + smallShadow, y + smallShadow, dateTrack, shadowCol);
                UiFonts.DrawSkiaTrackedText(_renderer.G, useAnurati: false, datePx, dateStr, Width * 0.5f, y, dateTrack, ink);
                y += 28.0f * k;
            }

            if (s.DayClockShowTime)
            {
                string timeText = s.Use24HourClock
                    ? now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                    : now.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
                string dashTime = s.DayClockShowDashes ? $"- {timeText} -" : timeText;
                float timePx = 18.0f * k;
                UiFonts.DrawSkiaTrackedText(_renderer.G, useAnurati: false, timePx, dashTime, Width * 0.5f + smallShadow, y + smallShadow, 1.8f * k, shadowCol);
                UiFonts.DrawSkiaTrackedText(_renderer.G, useAnurati: false, timePx, dashTime, Width * 0.5f, y, 1.8f * k, ink);
                y += 26.0f * k;
            }

            if (s.DayClockShowNowPlaying)
            {
                Color accentCol = Color.FromArgb(s.DayClockAccentColorArgb);
                if (accentCol.A < 30) accentCol = Color.FromArgb(255, 232, 138, 42); // warm Mond amber default
                var m = _state.Media;
                if (m.HasSession)
                {
                    y += 8.0f * k;
                    float barY = y + 8.0f * k;
                    float timeW = 46.0f * k;
                    float trackL = pad + timeW + 6.0f * k;
                    float trackR = Width - pad - timeW - 6.0f * k;
                    float trackW = Math.Max(40.0f * k, trackR - trackL);
                    float prog = m.DurationSec > 0.1 ? Math.Clamp((float)(m.PositionSec / m.DurationSec), 0.0f, 1.0f) : 0.0f;

                    _renderer.DrawTextStr(IslandTabsRenderer.FormatTimeSec(m.PositionSec),
                        new RectangleF(pad, barY - 8.0f * k, timeW, 16.0f * k), 8.5f * k, true, ink, mono: true, hAlign: StringAlignment.Far);
                    _renderer.DrawTextStr("-" + IslandTabsRenderer.FormatTimeSec(Math.Max(0.0, m.DurationSec - m.PositionSec)),
                        new RectangleF(trackR + 6.0f * k, barY - 8.0f * k, timeW, 16.0f * k), 8.5f * k, true, muted, mono: true, hAlign: StringAlignment.Near);

                    _renderer.DrawLine(trackL, barY, trackR, barY, Color.FromArgb(75, ink.R, ink.G, ink.B), 1.4f * k);
                    float knobX = trackL + trackW * prog;
                    _renderer.DrawLine(trackL, barY, knobX, barY, ink, 1.8f * k);
                    _renderer.FillCircle(knobX, barY, 5.5f * k, Color.FromArgb(65, ink.R, ink.G, ink.B));
                    _renderer.FillCircle(knobX, barY, 2.8f * k, ink);
                    if (m.DurationSec > 0.1)
                    {
                        _renderer.AddHitRegion("dc-seek", new RectangleF(trackL, barY - 10.0f * k, trackW, 20.0f * k), null, normX =>
                        {
                            WindowsSystemHooks.SeekMediaPosition(_state, normX * m.DurationSec);
                            ForceRenderNow();
                        });
                    }
                    y += 22.0f * k;

                    // Crisp, high-legibility song title & artist with subtle dark drop-shadow over any wallpaper
                    string titleLine = string.IsNullOrWhiteSpace(m.Title) ? "Now Playing" : m.Title;
                    string artistLine = m.Artist ?? "";
                    Color songShadowCol = Color.FromArgb(165, 0, 0, 0);
                    var titleBox = new RectangleF(pad, y, innerW, 20.0f * k);
                    _renderer.DrawTextStr(titleLine, new RectangleF(titleBox.X + 1, titleBox.Y + 1, titleBox.Width, titleBox.Height), 13.5f * k, true, songShadowCol, hAlign: StringAlignment.Center);
                    _renderer.DrawTextStr(titleLine, titleBox, 13.5f * k, true, ink, hAlign: StringAlignment.Center);
                    y += 19.0f * k;
                    if (!string.IsNullOrWhiteSpace(artistLine))
                    {
                        var artistBox = new RectangleF(pad, y, innerW, 18.0f * k);
                        _renderer.DrawTextStr(artistLine, new RectangleF(artistBox.X + 1, artistBox.Y + 1, artistBox.Width, artistBox.Height), 11.5f * k, false, songShadowCol, hAlign: StringAlignment.Center);
                        _renderer.DrawTextStr(artistLine, artistBox, 11.5f * k, false, Color.FromArgb(230, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
                        y += 19.0f * k;
                    }
                    else
                    {
                        y += 10.0f * k;
                    }

                    // Outlined Mond-style transport controls in customizable DayClock accent color
                    float midX = Width * 0.5f;
                    float btnY = y + 4.0f * k;
                    _renderer.DrawLucideIcon("skip-back", midX - 28.0f * k, btnY, 13.0f * k, accentCol, 1.4f * k);
                    _renderer.DrawLucideIcon(m.IsPlaying ? "pause" : "play", midX, btnY, 14.0f * k, accentCol, 1.5f * k);
                    _renderer.DrawLucideIcon("skip-forward", midX + 28.0f * k, btnY, 13.0f * k, accentCol, 1.4f * k);
                    _renderer.AddHitRegion("dc-prev", new RectangleF(midX - 40.0f * k, btnY - 12.0f * k, 24.0f * k, 24.0f * k),
                        () => { WindowsSystemHooks.MediaPreviousTrack(_state); ForceRenderNow(); });
                    _renderer.AddHitRegion("dc-play", new RectangleF(midX - 13.0f * k, btnY - 12.0f * k, 26.0f * k, 24.0f * k),
                        () => { WindowsSystemHooks.MediaTogglePlayPause(_state); ForceRenderNow(); });
                    _renderer.AddHitRegion("dc-next", new RectangleF(midX + 16.0f * k, btnY - 12.0f * k, 24.0f * k, 24.0f * k),
                        () => { WindowsSystemHooks.MediaNextTrack(_state); ForceRenderNow(); });
                    y += 28.0f * k;
                }
            }

            // Bottom Mond row: Weather (left) + Recycle Bin (right), both individually toggleable
            if (s.DayClockShowWeather || s.DayClockShowRecycleBin)
            {
                Color accentCol = Color.FromArgb(s.DayClockAccentColorArgb);
                if (accentCol.A < 30) accentCol = Color.FromArgb(255, 232, 138, 42);
                float botY = Math.Max(y + 10.0f * k, Height - 58.0f * k);

                if (s.DayClockShowWeather)
                {
                    float sunCx = pad + 26.0f * k;
                    float sunCy = botY + 22.0f * k;
                    _renderer.FillCircle(sunCx, sunCy, 17.5f * k, Color.FromArgb(255, 255, 210, 20));
                    // Crisp soft white cloud overlapping bottom-left of sun
                    _renderer.FillCircle(sunCx - 11.0f * k, sunCy + 11.0f * k, 7.5f * k, Color.FromArgb(245, 250, 250, 252));
                    _renderer.FillCircle(sunCx - 4.0f * k, sunCy + 9.0f * k, 8.5f * k, Color.FromArgb(245, 250, 250, 252));
                    _renderer.FillCircle(sunCx + 3.0f * k, sunCy + 12.0f * k, 6.5f * k, Color.FromArgb(245, 250, 250, 252));

                    string city = string.IsNullOrWhiteSpace(s.WeatherCity) ? "LOCAL" : s.WeatherCity.ToUpperInvariant();
                    string cond = string.IsNullOrWhiteSpace(s.WeatherCondition) ? "FAIR" : s.WeatherCondition.ToUpperInvariant();
                    int tempF = (int)Math.Round(s.WeatherTempC * 9.0 / 5.0 + 32.0);
                    _renderer.DrawTextStr(city, new RectangleF(sunCx + 24.0f * k, botY + 8.0f * k, 150.0f * k, 18.0f * k),
                        11.5f * k, true, ink, hAlign: StringAlignment.Near);
                    _renderer.DrawTextStr($"{cond} {tempF}°F", new RectangleF(sunCx + 24.0f * k, botY + 25.0f * k, 150.0f * k, 16.0f * k),
                        9.0f * k, false, muted, hAlign: StringAlignment.Near);
                }

                if (s.DayClockShowRecycleBin)
                {
                    var (binItems, binBytes) = QueryRecycleBinStats();
                    string filesStr = binItems >= 1000 ? $"FILES {binItems / 1000.0:0.#}K" : $"FILES {binItems}";
                    string sizeStr = binBytes >= 1024L * 1024L * 1024L
                        ? $"SIZE {binBytes / (1024.0 * 1024.0 * 1024.0):0.#} GB"
                        : $"SIZE {Math.Max(0, binBytes / (1024.0 * 1024.0)):0.#} MB";
                    float binIconX = Width - pad - 18.0f * k;
                    float binTextR = binIconX - 18.0f * k;
                    _renderer.DrawTextStr("RECYCLE BIN", new RectangleF(binTextR - 140.0f * k, botY + 2.0f * k, 140.0f * k, 15.0f * k),
                        10.0f * k, true, ink, hAlign: StringAlignment.Far);
                    _renderer.DrawTextStr(filesStr, new RectangleF(binTextR - 140.0f * k, botY + 17.0f * k, 140.0f * k, 13.0f * k),
                        8.5f * k, false, muted, hAlign: StringAlignment.Far);
                    _renderer.DrawTextStr(sizeStr, new RectangleF(binTextR - 140.0f * k, botY + 30.0f * k, 140.0f * k, 13.0f * k),
                        8.5f * k, false, muted, hAlign: StringAlignment.Far);
                    _renderer.DrawLucideIcon("trash", binIconX, botY + 22.0f * k, 22.0f * k, accentCol, 1.8f * k);
                    _renderer.AddHitRegion("dc-bin", new RectangleF(binTextR - 120.0f * k, botY, 156.0f * k, 46.0f * k), () =>
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true }); }
                        catch { }
                    });
                }
            }
        }

        // ------------------------------------------------------------------
        // OpenPixel original desktop clock styles (Sonoma, Flip, Dot Matrix,
        // Vertical Stack, Cyber HUD) — cleanly rendered in C# with zero external deps.
        private void DrawSonomaClock(DateTime now, Color ink, Color muted, float k, Color shadowCol)
        {
            var s = _state.Settings;
            string dateStr = now.ToString("dddd, MMMM d", System.Globalization.CultureInfo.CurrentCulture);
            string timeStr = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
            string ampm = s.Use24HourClock ? "" : now.ToString("tt");
            float cy = Height * 0.5f;

            // Soft date line above the main time
            var dateRect = new RectangleF(16 * k, cy - 82 * k, Width - 32 * k, 26 * k);
            _renderer.DrawTextStr(dateStr, new RectangleF(dateRect.X + 1.5f * k, dateRect.Y + 1.5f * k, dateRect.Width, dateRect.Height),
                15.0f * k, true, shadowCol, hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(dateStr, dateRect, 15.0f * k, true, Color.FromArgb(230, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);

            // Large translucent Sonoma-inspired bold display clock
            var timeRect = new RectangleF(12 * k, cy - 58 * k, Width - 24 * k, 118 * k);
            _renderer.DrawTextStr(timeStr, new RectangleF(timeRect.X + 3 * k, timeRect.Y + 4 * k, timeRect.Width, timeRect.Height),
                82.0f * k, true, Color.FromArgb(115, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(timeStr, timeRect, 82.0f * k, true, Color.FromArgb(238, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);

            if (!string.IsNullOrEmpty(ampm))
            {
                var apRect = new RectangleF(16 * k, cy + 56 * k, Width - 32 * k, 22 * k);
                _renderer.DrawTextStr(ampm, apRect, 12.0f * k, true, Color.FromArgb(185, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
            }
        }

        private void DrawFlipClock(DateTime now, Color ink, Color muted, float k, Color shadowCol)
        {
            var s = _state.Settings;
            string hh = s.Use24HourClock ? now.ToString("HH") : now.ToString("hh");
            string mm = now.ToString("mm");
            float cardW = 148.0f * k;
            float cardH = 136.0f * k;
            float gap = 18.0f * k;
            float totalW = cardW * 2 + gap;
            float startX = (Width - totalW) * 0.5f;
            float topY = (Height - cardH) * 0.5f - 10.0f * k;
            float rad = 18.0f * k;

            void DrawTile(float x, string digits, string cornerTag)
            {
                var tile = new RectangleF(x, topY, cardW, cardH);
                _renderer.FillRoundedRect(new RectangleF(tile.X, tile.Y + 5 * k, tile.Width, tile.Height), rad, Color.FromArgb(95, 0, 0, 0));
                _renderer.FillRoundedRect(tile, rad, Color.FromArgb(215, 22, 24, 30));
                _renderer.DrawRoundedRect(tile, rad, Color.FromArgb(65, 255, 255, 255), 1.2f * k);
                _renderer.DrawTextStr(digits, tile, 70.0f * k, true, ink, mono: true, hAlign: StringAlignment.Center);
                // Center split-flap hinge line
                float midY = tile.Y + tile.Height * 0.5f;
                _renderer.DrawLine(tile.X + 4 * k, midY, tile.Right - 4 * k, midY, Color.FromArgb(190, 8, 9, 12), 2.4f * k);
                _renderer.DrawLine(tile.X + 4 * k, midY + 1.5f * k, tile.Right - 4 * k, midY + 1.5f * k, Color.FromArgb(30, 255, 255, 255), 1.0f * k);
                if (!string.IsNullOrEmpty(cornerTag))
                {
                    _renderer.DrawTextStr(cornerTag, new RectangleF(tile.X + 10 * k, tile.Bottom - 24 * k, 46 * k, 18 * k),
                        9.5f * k, true, Color.FromArgb(170, ink.R, ink.G, ink.B), hAlign: StringAlignment.Near);
                }
            }

            DrawTile(startX, hh, s.Use24HourClock ? "" : now.ToString("tt"));
            DrawTile(startX + cardW + gap, mm, "");

            // Compact frosted date capsule underneath
            string dateStr = now.ToString("ddd, MMM d").ToUpperInvariant();
            float capW = 166.0f * k;
            float capH = 26.0f * k;
            var cap = new RectangleF((Width - capW) * 0.5f, topY + cardH + 14.0f * k, capW, capH);
            _renderer.FillRoundedRect(cap, capH * 0.5f, Color.FromArgb(150, 18, 20, 26));
            _renderer.DrawRoundedRect(cap, capH * 0.5f, Color.FromArgb(45, 255, 255, 255), 1.0f * k);
            _renderer.DrawTextStr(dateStr, cap, 10.5f * k, true, Color.FromArgb(225, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
        }

        // Original compact 5x7 dot-matrix glyphs for 0-9
        private static readonly byte[,] OpenPixelDot5x7 =
        {
            { 0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110 }, // 0
            { 0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110 }, // 1
            { 0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111 }, // 2
            { 0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110 }, // 3
            { 0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010 }, // 4
            { 0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110 }, // 5
            { 0b01110, 0b10000, 0b11110, 0b10001, 0b10001, 0b10001, 0b01110 }, // 6
            { 0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000 }, // 7
            { 0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110 }, // 8
            { 0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00001, 0b01110 }  // 9
        };

        private void DrawDotMatrixClock(DateTime now, Color ink, Color muted, float k)
        {
            var s = _state.Settings;
            string t = s.Use24HourClock ? now.ToString("HHmm") : now.ToString("hhmm");
            float step = 12.5f * k;
            float r = 4.3f * k;
            float digitW = 5 * step;
            float digitGap = 14.0f * k;
            float colonW = 16.0f * k;
            float totalW = digitW * 4 + digitGap * 2 + colonW + digitGap * 2;
            float totalH = 7 * step;
            float startX = (Width - totalW) * 0.5f;
            float startY = (Height - totalH) * 0.5f - 10.0f * k;

            Color dimDot = Color.FromArgb(32, ink.R, ink.G, ink.B);
            Color glowDot = Color.FromArgb(55, ink.R, ink.G, ink.B);

            void DrawDigit(int d, float ox)
            {
                if (d < 0 || d > 9) return;
                for (int row = 0; row < 7; row++)
                {
                    byte bits = OpenPixelDot5x7[d, row];
                    for (int col = 0; col < 5; col++)
                    {
                        bool on = ((bits >> (4 - col)) & 1) != 0;
                        float cx = ox + col * step + step * 0.5f;
                        float cy = startY + row * step + step * 0.5f;
                        if (on)
                        {
                            _renderer.FillCircle(cx, cy, r * 1.45f, glowDot);
                            _renderer.FillCircle(cx, cy, r, ink);
                        }
                        else
                        {
                            _renderer.FillCircle(cx, cy, r * 0.85f, dimDot);
                        }
                    }
                }
            }

            float x = startX;
            DrawDigit(t[0] - '0', x); x += digitW + digitGap;
            DrawDigit(t[1] - '0', x); x += digitW + digitGap;
            // Colon dots
            float colonCx = x + colonW * 0.5f;
            _renderer.FillCircle(colonCx, startY + 2 * step + step * 0.5f, r, ink);
            _renderer.FillCircle(colonCx, startY + 4 * step + step * 0.5f, r, ink);
            x += colonW + digitGap;
            DrawDigit(t[2] - '0', x); x += digitW + digitGap;
            DrawDigit(t[3] - '0', x);

            string dateStr = now.ToString("ddd · MMM dd").ToUpperInvariant();
            _renderer.DrawTextStr(dateStr, new RectangleF(16 * k, startY + totalH + 14 * k, Width - 32 * k, 22 * k),
                11.0f * k, true, Color.FromArgb(200, ink.R, ink.G, ink.B), mono: true, hAlign: StringAlignment.Center);
        }

        private void DrawVerticalStackClock(DateTime now, Color ink, Color muted, float k, Color shadowCol)
        {
            var s = _state.Settings;
            string hh = s.Use24HourClock ? now.ToString("HH") : now.ToString("hh");
            string mm = now.ToString("mm");
            float cy = Height * 0.5f;

            var hrRect = new RectangleF(12 * k, cy - 110 * k, Width - 24 * k, 108 * k);
            var minRect = new RectangleF(12 * k, cy - 22 * k, Width - 24 * k, 108 * k);

            _renderer.DrawTextStr(hh, new RectangleF(hrRect.X + 3 * k, hrRect.Y + 4 * k, hrRect.Width, hrRect.Height),
                82.0f * k, true, Color.FromArgb(115, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(hh, hrRect, 82.0f * k, true, ink, hAlign: StringAlignment.Center);

            _renderer.DrawTextStr(mm, new RectangleF(minRect.X + 3 * k, minRect.Y + 4 * k, minRect.Width, minRect.Height),
                82.0f * k, true, Color.FromArgb(95, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(mm, minRect, 82.0f * k, true, Color.FromArgb(175, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);

            string dateStr = now.ToString("ddd, MMM d").ToUpperInvariant();
            _renderer.DrawTextStr(dateStr, new RectangleF(16 * k, cy + 84 * k, Width - 32 * k, 22 * k),
                11.0f * k, true, Color.FromArgb(215, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
        }

        private void DrawCyberHudClock(DateTime now, Color ink, Color muted, float k)
        {
            var s = _state.Settings;
            string timeStr = s.Use24HourClock ? now.ToString("HH:mm:ss") : now.ToString("hh:mm:ss");
            float boxW = Math.Min(Width - 28 * k, 390.0f * k);
            float boxH = 128.0f * k;
            var frame = new RectangleF((Width - boxW) * 0.5f, (Height - boxH) * 0.5f, boxW, boxH);
            Color hudAccent = ink.R > 240 && ink.G > 240 && ink.B > 240 ? Color.FromArgb(255, 0, 232, 255) : ink;

            _renderer.FillRoundedRect(frame, 10 * k, Color.FromArgb(175, 10, 14, 20));
            _renderer.DrawRoundedRect(frame, 10 * k, Color.FromArgb(85, hudAccent.R, hudAccent.G, hudAccent.B), 1.2f * k);

            // Corner HUD brackets
            float t = 14.0f * k;
            float stroke = 2.2f * k;
            _renderer.DrawLine(frame.Left, frame.Top + t, frame.Left, frame.Top, hudAccent, stroke);
            _renderer.DrawLine(frame.Left, frame.Top, frame.Left + t, frame.Top, hudAccent, stroke);
            _renderer.DrawLine(frame.Right - t, frame.Top, frame.Right, frame.Top, hudAccent, stroke);
            _renderer.DrawLine(frame.Right, frame.Top, frame.Right, frame.Top + t, hudAccent, stroke);
            _renderer.DrawLine(frame.Left, frame.Bottom - t, frame.Left, frame.Bottom, hudAccent, stroke);
            _renderer.DrawLine(frame.Left, frame.Bottom, frame.Left + t, frame.Bottom, hudAccent, stroke);
            _renderer.DrawLine(frame.Right - t, frame.Bottom, frame.Right, frame.Bottom, hudAccent, stroke);
            _renderer.DrawLine(frame.Right, frame.Bottom, frame.Right, frame.Bottom - t, hudAccent, stroke);

            // Header micro-bar
            string hdr = $"OPENPIXEL // {now:ddd dd MMM yyyy}".ToUpperInvariant();
            _renderer.DrawTextStr(hdr, new RectangleF(frame.X + 14 * k, frame.Y + 10 * k, frame.Width - 28 * k, 18 * k),
                9.5f * k, true, Color.FromArgb(185, hudAccent.R, hudAccent.G, hudAccent.B), mono: true, hAlign: StringAlignment.Near);

            // Crisp monospace digital readout
            _renderer.DrawTextStr(timeStr, new RectangleF(frame.X + 10 * k, frame.Y + 34 * k, frame.Width - 20 * k, 74 * k),
                48.0f * k, true, hudAccent, mono: true, hAlign: StringAlignment.Center);
        }

        private void DrawGlassTallClock(DateTime now, Color ink, Color muted, float k, Color shadowCol)
        {
            var s = _state.Settings;
            string timeStr = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
            string dateStr = now.ToString("dddd, MMMM d").ToUpperInvariant();
            float cy = Height * 0.5f;
            _renderer.DrawTextStr(dateStr, new RectangleF(16 * k, cy - 96 * k, Width - 32 * k, 22 * k),
                12.0f * k, true, Color.FromArgb(210, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
            var st = _renderer.G.Save();
            _renderer.G.TranslateTransform(Width * 0.5f, cy + 8 * k);
            _renderer.G.ScaleTransform(0.74f, 1.48f);
            var r = new RectangleF(-Width * 0.5f, -52 * k, Width, 104 * k);
            _renderer.DrawTextStr(timeStr, new RectangleF(r.X + 2 * k, r.Y + 3 * k, r.Width, r.Height), 76.0f * k, true, Color.FromArgb(100, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(timeStr, r, 76.0f * k, true, Color.FromArgb(175, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
            _renderer.G.Restore(st);
        }

        private void DrawGlassThinClock(DateTime now, Color ink, Color muted, float k, Color shadowCol)
        {
            var s = _state.Settings;
            string timeStr = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
            string dateStr = now.ToString("dddd, MMMM d");
            float cy = Height * 0.5f;
            _renderer.DrawTextStr(dateStr, new RectangleF(16 * k, cy - 78 * k, Width - 32 * k, 24 * k),
                13.5f * k, false, Color.FromArgb(205, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
            var timeRect = new RectangleF(12 * k, cy - 54 * k, Width - 24 * k, 114 * k);
            _renderer.DrawTextStr(timeStr, new RectangleF(timeRect.X + 2 * k, timeRect.Y + 3 * k, timeRect.Width, timeRect.Height),
                86.0f * k, false, Color.FromArgb(95, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(timeStr, timeRect, 86.0f * k, false, Color.FromArgb(205, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
        }

        private void DrawGlassStencilClock(DateTime now, Color ink, Color muted, float k, Color shadowCol)
        {
            var s = _state.Settings;
            string timeStr = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
            string dateStr = now.ToString("ddd · MMM dd").ToUpperInvariant();
            float cy = Height * 0.5f;
            var pill = new RectangleF(Width * 0.5f - 172 * k, cy - 64 * k, 344 * k, 128 * k);
            _renderer.FillRoundedRect(pill, 28 * k, Color.FromArgb(62, 255, 255, 255));
            _renderer.DrawRoundedRect(pill, 28 * k, Color.FromArgb(145, 255, 255, 255), 1.6f * k);
            _renderer.DrawTextStr(dateStr, new RectangleF(pill.X, pill.Y + 12 * k, pill.Width, 18 * k),
                10.5f * k, true, Color.FromArgb(215, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(timeStr, new RectangleF(pill.X, pill.Y + 28 * k, pill.Width, 88 * k),
                66.0f * k, true, Color.FromArgb(225, ink.R, ink.G, ink.B), hAlign: StringAlignment.Center);
        }

        private void DrawTerminalAnsiClock(DateTime now, Color ink, Color muted, float k)
        {
            var s = _state.Settings;
            string timeStr = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("hh:mm");
            float boxW = Math.Min(Width - 28 * k, 390.0f * k);
            float boxH = 128.0f * k;
            var frame = new RectangleF((Width - boxW) * 0.5f, (Height - boxH) * 0.5f, boxW, boxH);
            Color termCol = ink.R > 240 && ink.G > 240 && ink.B > 240 ? Color.FromArgb(255, 255, 184, 48) : ink;
            _renderer.FillRoundedRect(frame, 12 * k, Color.FromArgb(195, 12, 13, 16));
            _renderer.DrawRoundedRect(frame, 12 * k, Color.FromArgb(105, termCol.R, termCol.G, termCol.B), 1.4f * k);
            _renderer.DrawTextStr($"openpixel@win:~$ {now:ddd MMM dd}", new RectangleF(frame.X + 14 * k, frame.Y + 10 * k, frame.Width - 28 * k, 18 * k),
                9.5f * k, true, Color.FromArgb(185, termCol.R, termCol.G, termCol.B), mono: true, hAlign: StringAlignment.Near);
            _renderer.DrawTextStr($"[{timeStr}]_", new RectangleF(frame.X + 10 * k, frame.Y + 34 * k, frame.Width - 20 * k, 74 * k),
                48.0f * k, true, termCol, mono: true, hAlign: StringAlignment.Center);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        private static (long Items, long Bytes) QueryRecycleBinStats()
        {
            try
            {
                var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
                if (SHQueryRecycleBinW(null, ref info) == 0)
                    return (Math.Max(0, info.i64NumItems), Math.Max(0, info.i64Size));
            }
            catch { }
            return (0, 0);
        }

        // ------------------------------------------------------------------
        // Clocks
        // ------------------------------------------------------------------
        private void DrawAnalogClock(DateTime now, Color ink, Color muted, Color accent)
        {
            float cx = Width * 0.5f;
            float cy = Height * 0.5f;
            float r = Math.Min(Width, Height) * 0.40f;
            float k = ScalePercent / 100.0f;

            _renderer.DrawCircle(cx, cy, r, Color.FromArgb(70, ink.R, ink.G, ink.B), 1.4f * k);
            for (int i = 0; i < 12; ++i)
            {
                double a = i * Math.PI / 6.0 - Math.PI / 2.0;
                float inner = i % 3 == 0 ? r * 0.80f : r * 0.87f;
                _renderer.DrawLine(
                    cx + (float)Math.Cos(a) * inner, cy + (float)Math.Sin(a) * inner,
                    cx + (float)Math.Cos(a) * r * 0.94f, cy + (float)Math.Sin(a) * r * 0.94f,
                    i % 3 == 0 ? ink : muted, i % 3 == 0 ? 2.0f * k : 1.0f * k);
            }

            double hourAngle = ((now.Hour % 12) + now.Minute / 60.0) * Math.PI / 6.0 - Math.PI / 2.0;
            double minuteAngle = (now.Minute + (now.Second + now.Millisecond / 1000.0) / 60.0) * Math.PI / 30.0 - Math.PI / 2.0;
            double secondAngle = (now.Second + now.Millisecond / 1000.0) * Math.PI / 30.0 - Math.PI / 2.0;

            _renderer.DrawLine(cx, cy,
                cx + (float)Math.Cos(hourAngle) * r * 0.50f,
                cy + (float)Math.Sin(hourAngle) * r * 0.50f, ink, 4.0f * k);
            _renderer.DrawLine(cx, cy,
                cx + (float)Math.Cos(minuteAngle) * r * 0.72f,
                cy + (float)Math.Sin(minuteAngle) * r * 0.72f, ink, 2.6f * k);
            // Smooth sweeping second hand with counterweight tail
            Color secCol = Color.FromArgb(255, 255, 69, 58);
            _renderer.DrawLine(
                cx - (float)Math.Cos(secondAngle) * r * 0.18f,
                cy - (float)Math.Sin(secondAngle) * r * 0.18f,
                cx + (float)Math.Cos(secondAngle) * r * 0.82f,
                cy + (float)Math.Sin(secondAngle) * r * 0.82f, secCol, 1.4f * k);
            _renderer.FillCircle(cx, cy, 3.6f * k, secCol);
            _renderer.FillCircle(cx, cy, 1.6f * k, ink);

            _renderer.DrawTextStr(now.ToString("tt"), new RectangleF(cx - r, cy + r * 0.22f, r * 2, 18), 9.0f * k, true, muted, hAlign: StringAlignment.Center);
        }

        private void DrawClock(DateTime now, Color ink, Color muted)
        {
            float k = ScalePercent / 100.0f;
            string t = _state.Settings.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
            _renderer.DrawTextStr(t, new RectangleF(18, 14, Width - 36, 46), 30.0f * k, true, ink, mono: true);
            _renderer.DrawTextStr(now.ToString("dddd, d MMMM"), new RectangleF(18, 62, Width - 36, 24), 11.0f * k, false, muted);
        }

        private void DrawWorldClock(DateTime now, Color ink, Color muted)
        {
            // Exact match to OpenPixel glass Clock widget: "2:54 PM | SAT" over "🌐 London   10:54 PM +8h"
            float k = ScalePercent / 100.0f;
            float pad = 18.0f * k;
            Color roseAccent = Color.FromArgb(255, 232, 120, 152);
            string localTime = _state.Settings.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
            _renderer.DrawTextStr(localTime, new RectangleF(pad, 14.0f * k, 118.0f * k, 40.0f * k), 28.0f * k, true, ink);
            if (!_state.Settings.Use24HourClock)
                _renderer.DrawTextStr(now.ToString("tt").ToUpperInvariant(), new RectangleF(pad + 96.0f * k, 26.0f * k, 36.0f * k, 20.0f * k), 11.5f * k, false, muted);
            _renderer.DrawTextStr(now.ToString("ddd").ToUpperInvariant(), new RectangleF(Width - pad - 56.0f * k, 16.0f * k, 56.0f * k, 20.0f * k), 12.0f * k, true, roseAccent, hAlign: StringAlignment.Far);

            float botY = Height - 34.0f * k;
            _renderer.DrawLucideIcon("globe", pad + 8.0f * k, botY + 9.0f * k, 13.5f * k, muted, 1.5f);
            string city = string.IsNullOrWhiteSpace(_state.Settings.WorldClockCity) ? "London" : _state.Settings.WorldClockCity;
            DateTime world = DateTime.UtcNow.AddHours(_state.Settings.WorldClockOffsetHours);
            string remote = _state.Settings.Use24HourClock ? world.ToString("HH:mm") : world.ToString("h:mm tt");
            int diffH = (int)Math.Round((world - now).TotalHours);
            string offsetStr = diffH >= 0 ? $"+{diffH}h" : $"{diffH}h";
            _renderer.DrawTextStr(city, new RectangleF(pad + 22.0f * k, botY, 96.0f * k, 20.0f * k), 12.0f * k, false, ink);
            _renderer.DrawTextStr(remote, new RectangleF(Width - pad - 108.0f * k, botY, 72.0f * k, 20.0f * k), 11.8f * k, true, ink, hAlign: StringAlignment.Far);
            _renderer.DrawTextStr(offsetStr, new RectangleF(Width - pad - 34.0f * k, botY, 34.0f * k, 20.0f * k), 11.2f * k, false, muted, hAlign: StringAlignment.Far);
        }

        private void DrawWeather(DateTime now, Color ink, Color muted)
        {
            // Real live weather from WeatherService (auto-located + Open-Meteo)
            WeatherService.EnsureFresh(_state);
            float k = ScalePercent / 100.0f;
            float pad = 18.0f * k;
            string cond = string.IsNullOrWhiteSpace(_state.Settings.WeatherCondition) ? "Fair" : _state.Settings.WeatherCondition;
            string wIcon = WeatherService.IconForCondition(cond);
            _renderer.DrawTextStr($"{_state.Settings.WeatherTempC}\u00B0", new RectangleF(pad, 10.0f * k, 120.0f * k, 46.0f * k), 30.0f * k, true, ink);
            _renderer.DrawLucideIcon(wIcon, Width - pad - 20.0f * k, 32.0f * k, 24.0f * k, ink, 1.7f);
            float divY = Height - 40.0f * k;
            _renderer.DrawLine(pad, divY, Width - pad, divY, Color.FromArgb(36, 255, 255, 255), 1.0f);
            _renderer.DrawTextStr(cond, new RectangleF(pad, divY + 8.0f * k, 118.0f * k, 20.0f * k), 12.0f * k, false, muted);
            _renderer.DrawTextStr($"H {_state.Settings.WeatherHighC}\u00B0  L {_state.Settings.WeatherLowC}\u00B0", new RectangleF(Width - pad - 110.0f * k, divY + 8.0f * k, 110.0f * k, 20.0f * k), 11.8f * k, false, muted, hAlign: StringAlignment.Far);
        }

        private void DrawCalendar(DateTime now, Color ink, Color muted, Color faint, Color accent)
        {
            // Exact match to OpenPixel glass Today widget: "28 SAT/NOV" + "Week 48" + 7-day strip with vertical rose today pill
            float k = ScalePercent / 100.0f;
            float padX = 16.0f * k;
            float innerW = Width - padX * 2.0f;
            int week = System.Globalization.ISOWeek.GetWeekOfYear(now);
            Color roseAccent = Color.FromArgb(255, 232, 120, 152);
            Color rosePill = Color.FromArgb(165, 162, 74, 102);

            _renderer.DrawTextStr(now.Day.ToString(), new RectangleF(padX, 8.0f * k, 58.0f * k, 40.0f * k), 28.0f * k, true, ink);
            _renderer.DrawTextStr(now.ToString("ddd").ToUpperInvariant(), new RectangleF(padX + 54.0f * k, 12.0f * k, 56.0f * k, 18.0f * k), 11.5f * k, true, roseAccent);
            _renderer.DrawTextStr(now.ToString("MMM").ToUpperInvariant(), new RectangleF(padX + 54.0f * k, 28.0f * k, 56.0f * k, 18.0f * k), 11.5f * k, false, muted);
            _renderer.DrawTextStr($"Week {week}", new RectangleF(padX + innerW - 88.0f * k, 14.0f * k, 88.0f * k, 20.0f * k), 11.5f * k, false, muted, hAlign: StringAlignment.Far);

            string[] headers = { "S", "M", "T", "W", "T", "F", "S" };
            int todayDow = (int)now.DayOfWeek;
            DateTime sunday = now.AddDays(-todayDow);
            float cellW = innerW / 7.0f;
            float stripTop = 54.0f * k;
            float pillH = 48.0f * k;

            for (int i = 0; i < 7; ++i)
            {
                float x = padX + i * cellW;
                bool isToday = i == todayDow;
                if (isToday)
                {
                    var capRect = new RectangleF(x + 2.0f * k, stripTop, cellW - 4.0f * k, pillH);
                    _renderer.FillRoundedRect(capRect, 12.0f * k, rosePill);
                }
                _renderer.DrawTextStr(headers[i], new RectangleF(x, stripTop + 3.0f * k, cellW, 18.0f * k), 11.0f * k, isToday, isToday ? Color.White : muted, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr(sunday.AddDays(i).Day.ToString(), new RectangleF(x, stripTop + 23.0f * k, cellW, 20.0f * k), 12.0f * k, isToday, isToday ? Color.White : muted, mono: true, hAlign: StringAlignment.Center);
            }
        }

        // ------------------------------------------------------------------
        // To-Do
        // ------------------------------------------------------------------
        private void DrawTodo(Color ink, Color muted, Color faint, Color accent)
        {
            float k = ScalePercent / 100.0f;
            int total = _state.TodoList.Count;

            _renderer.DrawTextStr("To do", new RectangleF(16 * k, 12 * k, 56 * k, 20 * k), 13.0f * k, true, ink);
            _renderer.DrawTextStr(total.ToString(), new RectangleF(62 * k, 12 * k, 32 * k, 20 * k), 13.0f * k, false, muted);

            float plusCx = Width - 24.0f * k, plusCy = 22.0f * k;
            var plusHit = new RectangleF(plusCx - 12 * k, plusCy - 12 * k, 24 * k, 24 * k);
            bool plusHov = _renderer.IsHovered(plusHit, _hoverX, _hoverY);
            _renderer.FillCircle(plusCx, plusCy, 11.0f * k, Color.FromArgb(plusHov ? 46 : 24, 255, 255, 255));
            _renderer.DrawLucideIcon("plus", plusCx, plusCy, 11.0f * k, ink);
            _renderer.AddHitRegion("todo-add", plusHit, OpenTodoWindow);

            if (total == 0)
            {
                _renderer.DrawTextStr("Right-click or tap + to add tasks", new RectangleF(16 * k, 52 * k, Width - 32 * k, 24 * k), 11.0f * k, false, muted, hAlign: StringAlignment.Center);
                return;
            }

            float y = 40.0f * k;
            float rowH = 26.0f * k;
            int shown = Math.Min(5, total);
            for (int i = 0; i < shown; ++i)
            {
                TodoItem item = _state.TodoList[i];
                var row = new RectangleF(10 * k, y, Width - 20 * k, rowH - 2 * k);
                bool hover = _renderer.IsHovered(row, _hoverX, _hoverY);
                if (hover) _renderer.FillRoundedRect(row, 10 * k, Color.FromArgb(20, 255, 255, 255));

                float cx = row.X + 14.0f * k;
                float cy = row.Y + row.Height * 0.5f;
                if (item.Done)
                {
                    _renderer.FillCircle(cx, cy, 6.2f * k, accent);
                    _renderer.DrawLucideIcon("check", cx, cy, 8.5f * k, ThemeSpec.AdaptiveInkForBackground(accent), 1.9f * k);
                }
                else
                {
                    _renderer.DrawCircle(cx, cy, 5.8f * k, Color.FromArgb(135, ink.R, ink.G, ink.B), 1.4f * k);
                }

                string label = item.Text.Length > 32 ? item.Text.Substring(0, 31) + "\u2026" : item.Text;
                _renderer.DrawTextStr(label, new RectangleF(row.X + 28 * k, row.Y, row.Width - 34 * k, row.Height), 12.0f * k, false,
                    item.Done ? faint : ink);

                int index = i;
                _renderer.AddHitRegion($"todo-{i}", row, () =>
                {
                    lock (_state.SyncRoot)
                    {
                        if (index < _state.TodoList.Count) _state.TodoList[index].Done = !_state.TodoList[index].Done;
                    }
                    RenderNow();
                });
                y += rowH;
            }

            if (total > shown)
            {
                _renderer.DrawTextStr($"+{total - shown} more", new RectangleF(16 * k, Height - 20.0f * k, Width - 32 * k, 16 * k), 10.0f * k, false, faint);
            }
            // Left-click drags the To-Do widget; right-click opens menu / editor.
        }

        private static TodoListWindow _todoWindow;

        internal void OpenTodoWindowPublic() => OpenTodoWindow();

        private void OpenTodoWindow()
        {
            if (_todoWindow != null && !_todoWindow.IsDisposed)
            {
                _todoWindow.Activate();
                return;
            }
            _todoWindow = new TodoListWindow(_state, RenderNow);
            _todoWindow.Show();
        }

        // ------------------------------------------------------------------
        // Photos
        // ------------------------------------------------------------------
        private void DrawPhotos(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            if (_photo == null || Environment.TickCount64 - _photoScanMs > 20000)
            {
                LoadNextPhoto();
                _photoScanMs = Environment.TickCount64;
            }

            var area = new RectangleF(6, 6, Width - 12, Height - 12);
            if (_photo != null)
            {
                try
                {
                    Graphics g = _renderer.G;
                    using var path = RoundedPath(area, 14);
                    Region old = g.Clip;
                    // Keep the host clip (preview card + Settings scroll pane).
                    g.SetClip(path, CombineMode.Intersect);
                    // Cover-fit so portrait photos do not letterbox inside the tile.
                    float scale = Math.Max(area.Width / _photo.Width, area.Height / _photo.Height);
                    float w = _photo.Width * scale;
                    float h = _photo.Height * scale;
                    g.DrawImage(_photo, area.X + (area.Width - w) * 0.5f, area.Y + (area.Height - h) * 0.5f, w, h);
                    g.Clip = old;
                }
                catch { }
                _renderer.DrawTextStr(Path.GetFileNameWithoutExtension(_photoPath),
                    new RectangleF(16, Height - 32.0f * k, Width - 100, 20), 8.5f * k, false, Color.FromArgb(210, 255, 255, 255));
            }
            else
            {
                _renderer.DrawLucideIcon("folder", Width * 0.5f, Height * 0.42f, 30.0f * k, muted);
                _renderer.DrawTextStr("Choose a folder in Settings", new RectangleF(16, Height * 0.58f, Width - 32, 20), 9.0f * k, false, muted, hAlign: StringAlignment.Center);
            }

            _renderer.AddHitRegion("photo-next", new RectangleF(2, 2, Width - 4, Height - 4), () =>
            {
                LoadNextPhoto();
                RenderNow();
            });
        }

        private void LoadNextPhoto()
        {
            try
            {
                string folder = _state.Settings.PhotosFolder;
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                    folder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;

                if (_photoFiles.Count == 0 || _photo == null)
                {
                    _photoFiles = new List<string>();
                    foreach (string pattern in new[] { "*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp" })
                    {
                        try { _photoFiles.AddRange(Directory.GetFiles(folder, pattern)); } catch { }
                    }
                    _photoFiles.Sort(StringComparer.OrdinalIgnoreCase);
                }
                if (_photoFiles.Count == 0) return;

                if (_photoIndex >= _photoFiles.Count) _photoIndex = 0;
                string next = _photoFiles[_photoIndex++];

                Bitmap loaded = null;
                try
                {
                    // Load through a stream so the file is not locked while shown.
                    using FileStream fs = new(next, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var temp = Image.FromStream(fs);
                    loaded = new Bitmap(temp);
                }
                catch { loaded = null; }

                if (loaded != null)
                {
                    _photo?.Dispose();
                    _photo = loaded;
                    _photoPath = next;
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // Batteries
        // ------------------------------------------------------------------
        private void DrawBatteries(Color ink, Color muted, Color faint, Color accent)
        {
            float k = ScalePercent / 100.0f;
            EnsureBatteryScan();
            _renderer.DrawTextStr("BATTERIES", new RectangleF(16, 10, Width - 32, 20), 9.5f * k, true, ink, mono: true);

            List<BatteryReading> readings;
            lock (BatterySync) readings = new List<BatteryReading>(_batteries);

            if (readings.Count == 0)
            {
                bool hasBattery = WindowsSystemHooks.HasBattery;
                if (!hasBattery)
                {
                    _renderer.DrawTextStr("No wireless batteries detected", new RectangleF(16, 56, Width - 32, 20), 9.2f * k, false, muted, hAlign: StringAlignment.Center);
                    _renderer.DrawTextStr("Pair a mouse, headset or controller", new RectangleF(16, 76, Width - 32, 16), 8.0f * k, false, faint, hAlign: StringAlignment.Center);
                    return;
                }
                int pct = (int)Math.Round(SystemInformation.PowerStatus.BatteryLifePercent * 100.0f);
                readings.Add(new BatteryReading
                {
                    Name = "Laptop battery",
                    Percent = Math.Clamp(pct, 0, 100),
                    Charging = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online,
                    HasPercent = pct >= 0
                });
            }

            float y = 36.0f * k;
            int shown = Math.Min(3, readings.Count);
            for (int i = 0; i < shown; ++i)
            {
                BatteryReading bat = readings[i];
                _renderer.DrawTextStr(bat.Name.Length > 22 ? bat.Name.Substring(0, 21) + "\u2026" : bat.Name,
                    new RectangleF(16, y, Width - 80, 16), 8.8f * k, false, muted);
                _renderer.DrawTextStr(bat.HasPercent ? $"{bat.Percent}%" : "\u2014",
                    new RectangleF(Width - 68, y, 52, 16), 9.0f * k, true, ink, mono: true, hAlign: StringAlignment.Far);

                var bar = new RectangleF(16, y + 18.0f * k, Width - 32.0f, 5.0f * k);
                _renderer.FillRoundedRect(bar, 2.5f, Color.FromArgb(36, 255, 255, 255));
                if (bat.HasPercent)
                {
                    Color fill = bat.Charging ? accent : (bat.Percent <= 20 ? Color.FromArgb(255, 255, 69, 58) : ink);
                    _renderer.FillRoundedRect(new RectangleF(bar.X, bar.Y, Math.Max(3.0f, bar.Width * bat.Percent / 100.0f), bar.Height), 2.5f, fill);
                }
                if (bat.Charging) _renderer.DrawTextStr("\u26A1", new RectangleF(Width - 26, y - 1, 16, 16), 9.0f * k, false, accent);
                y += 34.0f * k;
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct XINPUT_BATTERY_INFORMATION
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        [System.Runtime.InteropServices.DllImport("setupapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr ClassGuid, string Enumerator, IntPtr hwndParent, uint Flags);

        [System.Runtime.InteropServices.DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

        [System.Runtime.InteropServices.DllImport("setupapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDevicePropertyW(
            IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData,
            ref DEVPROPKEY PropertyKey,
            out uint PropertyType,
            byte[] PropertyBuffer,
            uint PropertyBufferSize,
            out uint RequiredSize,
            uint Flags);

        [System.Runtime.InteropServices.DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XINPUT_BATTERY_INFORMATION pBatteryInformation);

        private static readonly DEVPROPKEY DEVPKEY_Device_BatteryPercentage =
            new() { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
        private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName =
            new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
        private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc =
            new() { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 2 };

        public static List<(string Name, int Percent, bool Charging, bool HasPercent)> GetCachedBatteries()
        {
            EnsureBatteryScan();
            var list = new List<(string Name, int Percent, bool Charging, bool HasPercent)>();
            lock (BatterySync)
            {
                foreach (var b in _batteries)
                    list.Add((b.Name, b.Percent, b.Charging, b.HasPercent));
            }
            return list;
        }

        private static readonly DEVPROPKEY DEVPKEY_Device_BusReportedDeviceDesc =
            new() { fmtid = new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), pid = 4 };

        private static void ScanPeripheralBatteries(List<BatteryReading> found)
        {
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Windows PnP Bluetooth / HID / wireless peripherals (mice, headsets, PS4/DualSense controllers)
            const uint DIGCF_PRESENT = 0x02;
            const uint DIGCF_ALLCLASSES = 0x04;
            IntPtr devSet = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (devSet != IntPtr.Zero && devSet != new IntPtr(-1))
            {
                try
                {
                    var keyBat = DEVPKEY_Device_BatteryPercentage;
                    var keyFriendly = DEVPKEY_Device_FriendlyName;
                    var keyDesc = DEVPKEY_Device_DeviceDesc;
                    var keyBusDesc = DEVPKEY_Device_BusReportedDeviceDesc;
                    byte[] batBuf = new byte[8];
                    byte[] nameBuf = new byte[512];

                    var data = new SP_DEVINFO_DATA { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    for (uint i = 0; SetupDiEnumDeviceInfo(devSet, i, ref data); i++)
                    {
                        if (!SetupDiGetDevicePropertyW(devSet, ref data, ref keyBat, out uint batType, batBuf, (uint)batBuf.Length, out uint reqBat, 0))
                            continue;
                        if (reqBat == 0) continue;

                        int pct = batType == 3 /* BYTE */ ? batBuf[0]
                                : batType == 7 /* UINT32 */ ? (int)BitConverter.ToUInt32(batBuf, 0)
                                : batType == 6 /* INT32 */ ? BitConverter.ToInt32(batBuf, 0)
                                : -1;
                        if (pct < 0 || pct > 100) continue;

                        string name = null;
                        if (SetupDiGetDevicePropertyW(devSet, ref data, ref keyFriendly, out _, nameBuf, (uint)nameBuf.Length, out uint nLen, 0) && nLen >= 2)
                            name = System.Text.Encoding.Unicode.GetString(nameBuf, 0, (int)nLen).TrimEnd('\0').Trim();
                        if (string.IsNullOrWhiteSpace(name) &&
                            SetupDiGetDevicePropertyW(devSet, ref data, ref keyBusDesc, out _, nameBuf, (uint)nameBuf.Length, out nLen, 0) && nLen >= 2)
                            name = System.Text.Encoding.Unicode.GetString(nameBuf, 0, (int)nLen).TrimEnd('\0').Trim();
                        if (string.IsNullOrWhiteSpace(name) &&
                            SetupDiGetDevicePropertyW(devSet, ref data, ref keyDesc, out _, nameBuf, (uint)nameBuf.Length, out nLen, 0) && nLen >= 2)
                            name = System.Text.Encoding.Unicode.GetString(nameBuf, 0, (int)nLen).TrimEnd('\0').Trim();

                        if (string.IsNullOrWhiteSpace(name)) name = "Wireless Device";
                        if (seenNames.Add(name))
                        {
                            found.Add(new BatteryReading
                            {
                                Name = name,
                                Percent = pct,
                                HasPercent = true,
                                Charging = false
                            });
                        }
                    }
                }
                catch { }
                finally { SetupDiDestroyDeviceInfoList(devSet); }
            }

            // 2. XInput controllers (Xbox Wireless / compatible pads)
            for (uint i = 0; i < 4; i++)
            {
                try
                {
                    if (XInputGetBatteryInformation(i, 0 /* BATTERY_DEVTYPE_GAMEPAD */, out var info) == 0 &&
                        (info.BatteryType == 2 /* ALKALINE */ || info.BatteryType == 3 /* NIMH */))
                    {
                        int pct = info.BatteryLevel switch { 0 => 10, 1 => 35, 2 => 70, 3 => 100, _ => -1 };
                        if (pct >= 0)
                        {
                            string padName = i == 0 ? "Controller" : $"Controller {i + 1}";
                            if (seenNames.Add(padName))
                            {
                                found.Add(new BatteryReading
                                {
                                    Name = padName,
                                    Percent = pct,
                                    HasPercent = true,
                                    Charging = false
                                });
                            }
                        }
                    }
                }
                catch { break; }
            }
        }

        private static void EnsureBatteryScan()
        {
            if (_batteryScanInFlight || Environment.TickCount64 - _batteryScanMs < 15000) return;
            _batteryScanInFlight = true;
            _batteryScanMs = Environment.TickCount64;
            _ = Task.Run(() =>
            {
                var found = new List<BatteryReading>();
                if (WindowsSystemHooks.HasBattery)
                {
                    int wmiCount = 0;
                    try
                    {
                        using var searcher = new ManagementObjectSearcher(
                            "SELECT Name, EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery");
                        foreach (ManagementBaseObject mo in searcher.Get())
                        {
                            try
                            {
                                wmiCount++;
                                var reading = new BatteryReading
                                {
                                    Name = "Laptop battery",
                                    Charging = Convert.ToInt32(mo["BatteryStatus"] ?? 0) == 2
                                };
                                if (mo["EstimatedChargeRemaining"] != null)
                                {
                                    reading.Percent = Math.Clamp(Convert.ToInt32(mo["EstimatedChargeRemaining"]), 0, 100);
                                    reading.HasPercent = true;
                                }
                                found.Add(reading);
                            }
                            catch { }
                        }
                    }
                    catch { }
                    // Desktop PCs with ACPI/UPS quirks can pass initial probe but have 0 Win32_Battery rows.
                    if (wmiCount == 0)
                        WindowsSystemHooks.MarkNoSystemBattery();
                }

                // Always scan wireless mice, headsets, Bluetooth & XInput controllers even on desktop PCs
                try { ScanPeripheralBatteries(found); } catch { }

                lock (BatterySync)
                {
                    _batteries = found;
                    _batteryScanInFlight = false;
                }
                WindowsSystemHooks.RequestUiWake();
            });
        }

        // ------------------------------------------------------------------
        // Focus timer
        // ------------------------------------------------------------------
        private void DrawFocusTimer(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            int total = Math.Max(60, _state.FocusTimerTotalMin * 60);
            int remaining = Math.Clamp(_state.FocusTimerRemainingSec, 0, total);
            float frac = Math.Clamp(remaining / (float)total, 0.0f, 1.0f);
            string timeText = IslandTabsRenderer.FormatTimeSec(remaining);

            // Left circular progress ring with glowing dot + monospace countdown (image_1 & image_2)
            float ringD = Math.Min(Height - 26.0f, 76.0f * k);
            var ring = new RectangleF(16.0f * k, (Height - ringD) * 0.5f, ringD, ringD);
            using (var trackPen = new Pen(Color.FromArgb(52, ink.R, ink.G, ink.B), 3.2f * k))
                _renderer.G.DrawEllipse(trackPen, ring);
            if (frac > 0.005f)
            {
                using var progPen = new Pen(ink, 3.2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                _renderer.G.DrawArc(progPen, ring, -90.0f, 360.0f * frac);
            }
            // Bright indicator dot at top of ring
            _renderer.FillCircle(ring.X + ring.Width * 0.5f, ring.Y, 3.2f * k, ink);
            _renderer.DrawTextStr(timeText, ring, 12.5f * k, true, ink, mono: true, hAlign: StringAlignment.Center);

            // Right column: editable Focus label, "25 + 5 min", white Pause/Play circle + Reset button
            float rx = ring.Right + 14.0f * k;
            float rw = Math.Max(60.0f, Width - rx - 12.0f * k);
            string title = string.IsNullOrWhiteSpace(_state.FocusTimerLabel) ? "Focus" : char.ToUpper(_state.FocusTimerLabel[0]) + _state.FocusTimerLabel.Substring(1);
            var titleRect = new RectangleF(rx, 16.0f * k, rw, 22.0f * k);
            _renderer.DrawTextStr(title, titleRect, 13.5f * k, true, ink);
            _renderer.AddHitRegion("focus-rename", titleRect, () =>
            {
                string next = TextPromptForm.Ask("Focus label", "What are you focusing on?", _state.FocusTimerLabel ?? "focus");
                if (!string.IsNullOrWhiteSpace(next))
                {
                    _state.FocusTimerLabel = next.Trim();
                    RenderNow();
                }
            });

            _renderer.DrawTextStr(_state.FocusTimerTotalMin + " + " + _state.FocusTimerBreakMin + " " + Localization.T("min"),
                new RectangleF(rx, 38.0f * k, rw, 18.0f * k), 10.2f * k, false, muted);

            float btnD = 30.0f * k;
            float btnY = Height - btnD - 18.0f * k;
            var playRect = new RectangleF(rx, btnY, btnD, btnD);
            _renderer.FillCircle(playRect.X + btnD * 0.5f, playRect.Y + btnD * 0.5f, btnD * 0.5f, ink);
            _renderer.DrawLucideIcon(_state.FocusTimerRunning ? "pause" : "play",
                playRect.X + btnD * 0.5f, playRect.Y + btnD * 0.5f, 11.5f * k,
                ThemeSpec.AdaptiveInkForBackground(ink));
            _renderer.AddHitRegion("focus-toggle", playRect, () =>
            {
                if (!_state.FocusTimerRunning && _state.FocusTimerRemainingSec <= 0)
                    _state.FocusTimerRemainingSec = _state.FocusTimerTotalMin * 60;
                _state.FocusTimerRunning = !_state.FocusTimerRunning;
                RenderNow();
            });

            if (!_state.FocusTimerRunning)
            {
                // Stopped state: - and + minute adjustment pills matching live OpenPixel widget
                var minusRect = new RectangleF(playRect.Right + 8.0f * k, btnY + 1.0f * k, 28.0f * k, 28.0f * k);
                _renderer.FillRoundedRect(minusRect, 9.0f * k, Color.FromArgb(30, ink.R, ink.G, ink.B));
                _renderer.DrawTextStr("\u2212", minusRect, 13.0f * k, true, muted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("focus-minus", minusRect, () =>
                {
                    _state.FocusTimerTotalMin = Math.Max(5, _state.FocusTimerTotalMin - 5);
                    _state.FocusTimerRemainingSec = _state.FocusTimerTotalMin * 60;
                    RenderNow();
                });

                var plusRect = new RectangleF(minusRect.Right + 6.0f * k, btnY + 1.0f * k, 28.0f * k, 28.0f * k);
                _renderer.FillRoundedRect(plusRect, 9.0f * k, Color.FromArgb(30, ink.R, ink.G, ink.B));
                _renderer.DrawTextStr("+", plusRect, 13.0f * k, true, muted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("focus-plus", plusRect, () =>
                {
                    _state.FocusTimerTotalMin = Math.Min(90, _state.FocusTimerTotalMin + 5);
                    _state.FocusTimerRemainingSec = _state.FocusTimerTotalMin * 60;
                    RenderNow();
                });
            }
            else
            {
                // Running state: Reset button next to Pause
                var resetRect = new RectangleF(playRect.Right + 8.0f * k, btnY + 1.0f * k, 28.0f * k, 28.0f * k);
                _renderer.FillRoundedRect(resetRect, 9.0f * k, Color.FromArgb(30, ink.R, ink.G, ink.B));
                _renderer.DrawTextStr("\u21BA", resetRect, 12.5f * k, true, muted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("focus-reset", resetRect, () =>
                {
                    _state.FocusTimerRemainingSec = _state.FocusTimerTotalMin * 60;
                    _state.FocusTimerRunning = false;
                    RenderNow();
                });
            }
        }

        // ------------------------------------------------------------------
        // PC stats
        // ------------------------------------------------------------------
        private void DrawPcStats(Color ink, Color muted, Color faint)
        {
            float k = ScalePercent / 100.0f;
            HardwareTelemetry t = _state.Telemetry;
            bool pieMode = _state.Settings.SystemStatsPieChart;

            var modePill = new RectangleF(Width - 44.0f * k, 8.0f * k, 32.0f * k, 15.0f * k);
            _renderer.FillRoundedRect(modePill, 6.0f * k, Color.FromArgb(30, ink.R, ink.G, ink.B));
            _renderer.DrawTextStr(pieMode ? "BAR" : "PIE", modePill, 6.8f * k, true, muted, hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("pcstats-mode", modePill, () =>
            {
                _state.Settings.SystemStatsPieChart = !_state.Settings.SystemStatsPieChart;
                ConfigManager.SaveAtomic(_state);
                ForceRenderNow();
            });

            if (pieMode)
            {
                float cpu = Math.Clamp(t.CpuPercent, 0, 100);
                float gpu = t.GpuPercentAvailable ? Math.Clamp(t.GpuPercent, 0, 100) : 0.0f;
                float ram = Math.Clamp(t.RamPercent, 0, 100);
                Color cpuCol = Color.FromArgb(255, 56, 189, 248);
                Color gpuCol = Color.FromArgb(255, 168, 85, 247);
                Color ramCol = Color.FromArgb(255, 52, 211, 153);

                float pieD = Math.Min(Height - 40.0f * k, 74.0f * k);
                var pieR = new RectangleF(16.0f * k, 14.0f * k, pieD, pieD);
                float sum = Math.Max(1.0f, cpu + gpu + ram);
                float cDeg = (cpu / sum) * 360.0f;
                float gDeg = (gpu / sum) * 360.0f;
                float rDeg = Math.Max(1.0f, 360.0f - cDeg - gDeg);
                using (var bc = new SolidBrush(cpuCol)) _renderer.G.FillPie(bc, pieR, -90.0f, Math.Max(2.0f, cDeg));
                using (var bg = new SolidBrush(gpuCol)) _renderer.G.FillPie(bg, pieR, -90.0f + cDeg, Math.Max(2.0f, gDeg));
                using (var br = new SolidBrush(ramCol)) _renderer.G.FillPie(br, pieR, -90.0f + cDeg + gDeg, Math.Max(2.0f, rDeg));
                float holeD = pieD * 0.48f;
                var holeR = new RectangleF(pieR.X + (pieD - holeD) * 0.5f, pieR.Y + (pieD - holeD) * 0.5f, holeD, holeD);
                using (var bh = new SolidBrush(Color.FromArgb(215, 16, 18, 24))) _renderer.G.FillEllipse(bh, holeR);
                _renderer.DrawTextStr($"{(int)MathF.Round((cpu + gpu + ram) / 3.0f)}%", holeR, 9.5f * k, true, ink, hAlign: StringAlignment.Center);

                float lx = pieR.Right + 14.0f * k;
                float lw = Math.Max(60.0f * k, Width - lx - 14.0f * k);
                float ly = 16.0f * k;
                (string N, float V, Color C)[] rows = { ("CPU", cpu, cpuCol), ("GPU", gpu, gpuCol), ("RAM", ram, ramCol) };
                foreach (var row in rows)
                {
                    _renderer.FillCircle(lx + 4.0f * k, ly + 8.0f * k, 3.6f * k, row.C);
                    _renderer.DrawTextStr(row.N, new RectangleF(lx + 12.0f * k, ly, 36.0f * k, 17.0f * k), 9.2f * k, true, muted, mono: true);
                    _renderer.DrawTextStr($"{(int)Math.Round(row.V)}%", new RectangleF(lx + lw - 42.0f * k, ly, 42.0f * k, 17.0f * k), 9.8f * k, true, ink, mono: true, hAlign: StringAlignment.Far);
                    ly += 22.0f * k;
                }

                float netYP = Height - 24.0f * k;
                _renderer.DrawTextStr($"\u2193 {FormatRate(t.NetDownKbps)}", new RectangleF(16.0f * k, netYP, Width * 0.5f - 20.0f * k, 18.0f * k), 9.6f * k, false, muted, mono: true);
                _renderer.DrawTextStr($"\u2191 {FormatRate(t.NetUpKbps)}", new RectangleF(Width * 0.5f, netYP, Width * 0.5f - 16.0f * k, 18.0f * k), 9.6f * k, false, muted, mono: true, hAlign: StringAlignment.Far);
                return;
            }

            // Exact match to OpenPixel glass Stats widget: Rose CPU, Purple GPU, Orange RAM sparklines + temps + network
            TelemetryHistory.Copy("cpu", _sparkCpu);
            TelemetryHistory.Copy("gpu", _sparkGpu);
            TelemetryHistory.Copy("ram", _sparkRam);

            float y = 14.0f * k;
            SparkRow("CPU", t.CpuPercent, t.CpuTempAvailable ? $"{t.CpuTempC:0}\u00B0" : "", _sparkCpu, Color.FromArgb(255, 232, 122, 154), ink, muted, y, 100.0f); y += 26.0f * k;
            SparkRow("GPU", t.GpuPercentAvailable ? t.GpuPercent : 0.0f, t.GpuTempAvailable ? $"{t.GpuTempC:0}\u00B0" : "", _sparkGpu, Color.FromArgb(255, 184, 92, 255), ink, muted, y, 100.0f); y += 26.0f * k;
            SparkRow("RAM", t.RamPercent, "", _sparkRam, Color.FromArgb(255, 245, 158, 11), ink, muted, y, 100.0f);

            float netY = Height - 26.0f * k;
            _renderer.DrawTextStr($"\u2193 {FormatRate(t.NetDownKbps)}", new RectangleF(16.0f * k, netY, Width * 0.5f - 20.0f * k, 18.0f * k), 10.2f * k, false, muted, mono: true);
            _renderer.DrawTextStr($"\u2191 {FormatRate(t.NetUpKbps)}", new RectangleF(Width * 0.5f, netY, Width * 0.5f - 16.0f * k, 18.0f * k), 10.2f * k, false, muted, mono: true, hAlign: StringAlignment.Far);
        }

        private void SparkRow(string label, float value, string tempStr, float[] data, Color line, Color ink, Color muted, float y, float max)
        {
            float k = ScalePercent / 100.0f;
            float pad = 16.0f * k;
            _renderer.DrawTextStr(label, new RectangleF(pad, y, 36.0f * k, 18.0f * k), 10.2f * k, false, muted, mono: true);
            float sparkX = pad + 40.0f * k;
            float sparkW = Math.Max(32.0f * k, Width - pad * 2.0f - 122.0f * k);
            DrawSparkline(new RectangleF(sparkX, y - 1.0f * k, sparkW, 17.0f * k), data, line, max);
            _renderer.DrawTextStr($"{(int)Math.Round(value)}%", new RectangleF(Width - pad - 74.0f * k, y, 40.0f * k, 18.0f * k), 10.5f * k, true, ink, mono: true, hAlign: StringAlignment.Far);
            if (!string.IsNullOrEmpty(tempStr))
                _renderer.DrawTextStr(tempStr, new RectangleF(Width - pad - 34.0f * k, y, 34.0f * k, 18.0f * k), 10.2f * k, false, muted, mono: true, hAlign: StringAlignment.Far);
        }

        private void DrawSparkline(RectangleF r, float[] data, Color color, float max)
        {
            if (r.Width < 10 || r.Height < 4) return;
            Graphics g = _renderer.G;
            int n = TelemetryHistory.Count;
            if (n < 2) return;

            using var path = new GraphicsPath();
            float stepX = r.Width / Math.Max(1, n - 1);
            for (int i = 0; i < n; ++i)
            {
                float v = Math.Clamp(data[i], 0.0f, max) / max;
                float x = r.X + i * stepX;
                float y = r.Bottom - v * r.Height;
                if (i == 0) path.AddLine(x, y, x, y);
                else path.AddLine(r.X + (i - 1) * stepX, r.Bottom - Math.Clamp(data[i - 1], 0.0f, max) / max * r.Height, x, y);
            }
            using var pen = new Pen(color, 1.3f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawPath(pen, path);
        }

        private static string FormatRate(float kbps)
        {
            // WindowsSystemHooks reports kilobits/sec (kbps) — format in Mbps / Kbps (or Gbps) accurately.
            if (kbps >= 1_000_000.0f) return $"{kbps / 1_000_000.0f:0.00} Gbps";
            if (kbps >= 1000.0f) return $"{kbps / 1000.0f:0.0} Mbps";
            if (kbps <= 0.01f) return "0 Kbps";
            return $"{kbps:0} Kbps";
        }

        // ------------------------------------------------------------------
        // Stocks
        // ------------------------------------------------------------------
        private void DrawStocks(Color ink, Color muted, Color faint, Color accent)
        {
            float k = ScalePercent / 100.0f;
            _renderer.DrawTextStr("MARKETS", new RectangleF(16, 9, Width - 32, 18), 9.0f * k, true, muted, mono: true);
            _renderer.DrawTextStr(StockQuotes.IsStale ? "..." : "LIVE",
                new RectangleF(Width - 60, 9, 44, 18), 8.0f * k, false,
                StockQuotes.IsStale ? faint : accent, mono: true, hAlign: StringAlignment.Far);

            var symbols = _state.Settings.StockSymbols;
            float y = 32.0f * k;
            int shown = Math.Min(3, symbols?.Count ?? 0);
            for (int i = 0; i < shown; ++i)
            {
                string symbol = symbols[i];
                StockQuotes.TryGet(symbol, out StockQuote quote);
                string price = quote != null ? StockQuotes.FormatPrice(quote) : "\u2014";
                string change = quote != null && quote.Valid
                    ? (quote.ChangePercent >= 0 ? "+" : "") + quote.ChangePercent.ToString("0.00") + "%"
                    : "";
                Color changeColor = quote != null && quote.Valid && quote.ChangePercent < 0
                    ? Color.FromArgb(255, 255, 105, 97)
                    : Color.FromArgb(255, 120, 220, 150);

                _renderer.DrawTextStr(symbol.ToUpperInvariant(), new RectangleF(16, y, 70, 18), 9.5f * k, true, ink, mono: true);
                _renderer.DrawTextStr(price, new RectangleF(Width - 130, y, 72, 18), 9.5f * k, true, ink, mono: true, hAlign: StringAlignment.Far);
                if (change.Length > 0)
                    _renderer.DrawTextStr(change, new RectangleF(Width - 56, y, 40, 18), 8.5f * k, false, changeColor, mono: true, hAlign: StringAlignment.Far);
                y += 30.0f * k;
            }

            if (shown == 0)
            {
                _renderer.DrawTextStr("Add symbols in Settings", new RectangleF(16, 56, Width - 32, 20), 9.0f * k, false, muted, hAlign: StringAlignment.Center);
            }

            // Plain words: the last update, or that the price is old or the source is down.
            string stockStatus = StockQuotes.StatusLine(StockQuotes.LastUpdateMs, Environment.TickCount64, shown > 0, StockQuotes.LastError);
            _renderer.DrawTextStr(stockStatus, new RectangleF(16, Height - 20.0f * k, Width - 32, 14.0f * k), 7.6f * k, false, faint);

            _renderer.AddHitRegion("stocks-refresh", new RectangleF(2, 2, Width - 4, Height - 4), () =>
            {
                StockQuotes.Refresh(_state.Settings.StockSymbols, _state);
                RenderNow();
            });
        }

        private void UpdateStockWidget()
        {
            StockQuotes.Refresh(_state.Settings.StockSymbols, _state);
        }

        // ------------------------------------------------------------------
        // Script tile
        // ------------------------------------------------------------------
        private void DrawMinimalClock(DateTime now, Color ink, Color muted)
        {
            float k = ScalePercent / 100.0f;
            string timeText = _state.Settings.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
            string ampm = _state.Settings.Use24HourClock ? "" : now.ToString("tt");
            string dateText = now.ToString("dddd, MMM d");

            // Pure frameless clock directly on wallpaper — zero boxes, zero buttons
            var timeRect = new RectangleF(6.0f * k, 10.0f * k, Width - 12.0f * k, 64.0f * k);
            // Soft drop shadow for effortless readability over any wallpaper
            _renderer.DrawTextStr(timeText, new RectangleF(timeRect.X, timeRect.Y + 2.0f * k, timeRect.Width, timeRect.Height),
                44.0f * k, true, Color.FromArgb(95, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(timeText, timeRect, 44.0f * k, true, ink, hAlign: StringAlignment.Center);

            string sub = string.IsNullOrEmpty(ampm) ? dateText : $"{dateText}  ·  {ampm}";
            var subRect = new RectangleF(6.0f * k, 74.0f * k, Width - 12.0f * k, 24.0f * k);
            _renderer.DrawTextStr(sub, new RectangleF(subRect.X, subRect.Y + 1.5f * k, subRect.Width, subRect.Height),
                12.0f * k, false, Color.FromArgb(90, 0, 0, 0), hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(sub, subRect, 12.0f * k, false, muted, hAlign: StringAlignment.Center);
        }

        private void DrawVinylPlayer(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 12.0f * k;
            var m = _state.Media;

            // Spinning vinyl record on the left
            float discSz = Math.Clamp(Height - pad * 2.0f, 64.0f * k, 92.0f * k);
            float cx = pad + discSz * 0.5f;
            float cy = Height * 0.5f;
            float rad = discSz * 0.5f;
            float angleDeg = m.IsPlaying ? (float)((Environment.TickCount64 * 0.045) % 360.0) : 0.0f;

            var g = _renderer.G;
            var prevState = g.Save();
            try
            {
                g.TranslateTransform(cx, cy);
                g.RotateTransform(angleDeg);

                // Outer matte-black vinyl body + subtle grooves
                using (var vinylBr = new SolidBrush(Color.FromArgb(245, 16, 16, 20)))
                    g.FillEllipse(vinylBr, -rad, -rad, discSz, discSz);
                using (var groovePen = new Pen(Color.FromArgb(34, 255, 255, 255), 0.9f))
                {
                    g.DrawEllipse(groovePen, -rad * 0.84f, -rad * 0.84f, discSz * 0.84f, discSz * 0.84f);
                    g.DrawEllipse(groovePen, -rad * 0.68f, -rad * 0.68f, discSz * 0.68f, discSz * 0.68f);
                }
                using (var sheenPen = new Pen(Color.FromArgb(52, 255, 255, 255), 1.4f))
                    g.DrawArc(sheenPen, -rad * 0.9f, -rad * 0.9f, discSz * 0.9f, discSz * 0.9f, -55, 50);

                // Center album art label
                float lblR = rad * 0.44f;
                var lblRect = new RectangleF(-lblR, -lblR, lblR * 2.0f, lblR * 2.0f);
                using (var clipPath = new GraphicsPath())
                {
                    clipPath.AddEllipse(lblRect);
                    g.SetClip(clipPath, CombineMode.Intersect);
                    if (m.HasSession && m.AlbumArt != null)
                    {
                        try { g.DrawImage(m.AlbumArt, lblRect); } catch { }
                    }
                    else
                    {
                        using var accBr = new SolidBrush(Color.FromArgb(220, accent.R, accent.G, accent.B));
                        g.FillEllipse(accBr, lblRect);
                    }
                }
                g.ResetClip();
                // Center spindle hole
                float holeR = 3.2f * k;
                using (var holeBr = new SolidBrush(Color.FromArgb(240, 14, 14, 18)))
                    g.FillEllipse(holeBr, -holeR, -holeR, holeR * 2.0f, holeR * 2.0f);
            }
            finally { g.Restore(prevState); }

            // Track title, artist & subtle controls on the right
            float tx = pad + discSz + 14.0f * k;
            float tw = Math.Max(80.0f, Width - tx - pad);
            string title = m.HasSession && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : "Nothing Playing";
            string artist = m.HasSession && !string.IsNullOrWhiteSpace(m.Artist) ? m.Artist : "Play music to spin";

            _renderer.DrawTextStr(title, new RectangleF(tx, pad + 6.0f * k, tw, 22.0f * k), 12.2f * k, true, ink);
            _renderer.DrawTextStr(artist, new RectangleF(tx, pad + 28.0f * k, tw, 18.0f * k), 10.0f * k, false, muted);

            float btnY = Height - pad - 28.0f * k;
            float btnSz = 26.0f * k;
            float midX = tx + tw * 0.5f;
            var prevR = new RectangleF(midX - btnSz * 1.55f, btnY, btnSz, btnSz);
            var playR = new RectangleF(midX - btnSz * 0.5f, btnY, btnSz, btnSz);
            var nextR = new RectangleF(midX + btnSz * 0.55f, btnY, btnSz, btnSz);

            if (_renderer.IsHovered(prevR, _hoverX, _hoverY)) _renderer.FillCircle(prevR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, btnSz * 0.48f, Color.FromArgb(34, ink.R, ink.G, ink.B));
            _renderer.DrawLucideIcon("skip-back", prevR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, 12.0f * k, muted, 1.7f);
            _renderer.AddHitRegion("dw-vin-prev", prevR, () => { WindowsSystemHooks.MediaPreviousTrack(_state); ForceRenderNow(); });

            if (_renderer.IsHovered(playR, _hoverX, _hoverY)) _renderer.FillCircle(playR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, btnSz * 0.5f, Color.FromArgb(42, ink.R, ink.G, ink.B));
            _renderer.DrawLucideIcon(m.IsPlaying ? "pause" : "play", playR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, 13.5f * k, ink, 1.85f);
            _renderer.AddHitRegion("dw-vin-play", playR, () => { WindowsSystemHooks.MediaTogglePlayPause(_state); ForceRenderNow(); });

            if (_renderer.IsHovered(nextR, _hoverX, _hoverY)) _renderer.FillCircle(nextR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, btnSz * 0.48f, Color.FromArgb(34, ink.R, ink.G, ink.B));
            _renderer.DrawLucideIcon("skip-forward", nextR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, 12.0f * k, muted, 1.7f);
            _renderer.AddHitRegion("dw-vin-next", nextR, () => { WindowsSystemHooks.MediaNextTrack(_state); ForceRenderNow(); });
        }

        private void DrawAlbumCard(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            var m = _state.Media;
            var fullRect = new RectangleF(1.0f, 1.0f, Width - 2.0f, Height - 2.0f);
            float rad = 22.0f * k;

            using (var clip = RoundedPath(fullRect, rad))
            {
                Region prev = _renderer.G.Clip;
                _renderer.G.SetClip(clip, CombineMode.Intersect);
                if (m.HasSession && m.AlbumArt != null)
                {
                    try { _renderer.G.DrawImage(m.AlbumArt, fullRect); } catch { }
                }
                else
                {
                    using var bgGrad = new LinearGradientBrush(fullRect,
                        Color.FromArgb(235, 34, 38, 52), Color.FromArgb(245, 16, 18, 26), LinearGradientMode.ForwardDiagonal);
                    _renderer.G.FillRectangle(bgGrad, fullRect);
                    _renderer.DrawLucideIcon("music", Width * 0.5f, Height * 0.40f, 36.0f * k, Color.FromArgb(140, 255, 255, 255), 1.8f);
                }

                // Smooth bottom dark gradient scrim for crisp white title & playback icons
                var scrimRect = new RectangleF(0, Height * 0.42f, Width, Height * 0.58f);
                using (var scrim = new LinearGradientBrush(scrimRect, Color.FromArgb(0, 0, 0, 0), Color.FromArgb(228, 8, 8, 12), 90.0f))
                    _renderer.G.FillRectangle(scrim, scrimRect);
                _renderer.G.Clip = prev;
            }
            _renderer.DrawRoundedRect(fullRect, rad, Color.FromArgb(46, 255, 255, 255), 1.0f);

            float pad = 12.0f * k;
            string title = m.HasSession && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : "Nothing Playing";
            string artist = m.HasSession && !string.IsNullOrWhiteSpace(m.Artist) ? m.Artist : "OpenPixel Music";
            _renderer.DrawTextStr(title, new RectangleF(pad, Height - 66.0f * k, Width - pad * 2.0f, 20.0f * k), 11.8f * k, true, Color.White);
            _renderer.DrawTextStr(artist, new RectangleF(pad, Height - 48.0f * k, Width - pad * 2.0f, 16.0f * k), 9.4f * k, false, Color.FromArgb(205, 232, 234, 242));

            float btnY = Height - 30.0f * k;
            float btnSz = 24.0f * k;
            float cx = Width * 0.5f;
            var prevR = new RectangleF(cx - 42.0f * k, btnY, btnSz, btnSz);
            var playR = new RectangleF(cx - btnSz * 0.5f, btnY, btnSz, btnSz);
            var nextR = new RectangleF(cx + 18.0f * k, btnY, btnSz, btnSz);

            _renderer.DrawLucideIcon("skip-back", prevR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, 11.5f * k, Color.FromArgb(225, 255, 255, 255), 1.7f);
            _renderer.AddHitRegion("dw-alb-prev", prevR, () => { WindowsSystemHooks.MediaPreviousTrack(_state); ForceRenderNow(); });

            _renderer.DrawLucideIcon(m.IsPlaying ? "pause" : "play", playR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, 13.5f * k, Color.White, 1.9f);
            _renderer.AddHitRegion("dw-alb-play", playR, () => { WindowsSystemHooks.MediaTogglePlayPause(_state); ForceRenderNow(); });

            _renderer.DrawLucideIcon("skip-forward", nextR.X + btnSz * 0.5f, btnY + btnSz * 0.5f, 11.5f * k, Color.FromArgb(225, 255, 255, 255), 1.7f);
            _renderer.AddHitRegion("dw-alb-next", nextR, () => { WindowsSystemHooks.MediaNextTrack(_state); ForceRenderNow(); });
        }

        private float _lyricsSmoothIdx = -1.0f;

        private void DrawLyricsCard(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 12.0f * k;
            var m = _state.Media;

            // Compact header: mini album cover + track title & artist (minimal top padding!)
            float miniSz = 26.0f * k;
            var artR = new RectangleF(pad, pad, miniSz, miniSz);
            using (var clip = RoundedPath(artR, 7.0f * k))
            {
                Region prev = _renderer.G.Clip;
                _renderer.G.SetClip(clip, CombineMode.Intersect);
                if (m.HasSession && m.AlbumArt != null)
                {
                    try { _renderer.G.DrawImage(m.AlbumArt, artR); } catch { }
                }
                else
                {
                    _renderer.FillRoundedRect(artR, 7.0f * k, Color.FromArgb(48, accent.R, accent.G, accent.B));
                    _renderer.DrawLucideIcon("music", artR.X + miniSz * 0.5f, artR.Y + miniSz * 0.5f, 12.0f * k, ink, 1.7f);
                }
                _renderer.G.Clip = prev;
            }
            string title = m.HasSession && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : "Live Lyrics";
            string artist = m.HasSession && !string.IsNullOrWhiteSpace(m.Artist) ? m.Artist : "Play a track to sync lyrics";
            _renderer.DrawTextStr(title, new RectangleF(artR.Right + 8.0f * k, pad - 1.0f, Width - artR.Right - pad - 10.0f * k, 15.0f * k), 10.4f * k, true, ink);
            _renderer.DrawTextStr(artist, new RectangleF(artR.Right + 8.0f * k, pad + 13.0f * k, Width - artR.Right - pad - 10.0f * k, 13.0f * k), 8.6f * k, false, muted);

            // Synced multi-line lyrics body — bigger text, tighter spacing, smooth vertical glide animation!
            float bodyTop = pad + miniSz + 6.0f * k;
            float bodyBottom = Height - 14.0f * k;
            float bodyH = Math.Max(40.0f, bodyBottom - bodyTop);
            var lines = m.Lyrics;
            if (lines == null || lines.Count == 0)
            {
                string msg = m.LyricsFetching ? "Fetching synced lyrics…" : (m.HasSession ? "No synced lyrics for this track" : "Waiting for music…");
                _renderer.DrawTextStr(msg, new RectangleF(pad, bodyTop, Width - pad * 2.0f, bodyH),
                    12.0f * k, false, muted, hAlign: StringAlignment.Center);
            }
            else
            {
                int activeIdx = 0;
                double pos = m.PositionSec;
                for (int i = 0; i < lines.Count; ++i)
                {
                    if (lines[i].TimestampSec <= pos + 0.25) activeIdx = i;
                    else break;
                }
                if (_lyricsSmoothIdx < 0.0f || MathF.Abs(activeIdx - _lyricsSmoothIdx) > 4.0f)
                    _lyricsSmoothIdx = activeIdx;
                else
                    _lyricsSmoothIdx += (activeIdx - _lyricsSmoothIdx) * 0.22f; // silky 20fps glide

                float centerLineY = bodyTop + bodyH * 0.48f;
                float lineStep = 28.0f * k;
                var bodyRect = new RectangleF(pad, bodyTop, Width - pad * 2.0f, bodyH);
                Region oldClip = _renderer.G.Clip;
                _renderer.G.SetClip(bodyRect, CombineMode.Intersect);
                for (int i = Math.Max(0, activeIdx - 3); i < Math.Min(lines.Count, activeIdx + 5); ++i)
                {
                    float offset = (i - _lyricsSmoothIdx);
                    float ly = centerLineY + offset * lineStep - 13.0f * k;
                    if (ly + 28.0f * k < bodyTop - 6.0f || ly > bodyBottom + 6.0f) continue;

                    float dist = MathF.Abs(offset);
                    float focus = Math.Clamp(1.0f - dist * 0.48f, 0.22f, 1.0f);
                    int alpha = (int)(focus * 255.0f);
                    float fontSz = (12.4f + 3.0f * Math.Clamp(1.0f - dist, 0.0f, 1.0f)) * k;
                    Color lineCol = Color.FromArgb(alpha, ink.R, ink.G, ink.B);
                    _renderer.DrawTextStr(lines[i].Text, new RectangleF(pad, ly, Width - pad * 2.0f, 28.0f * k),
                        fontSz, dist < 0.55f, lineCol);
                }
                _renderer.G.Clip = oldClip;
            }

            // Thin bottom progress bar
            float barW = Width - pad * 2.0f;
            float barY = Height - 9.0f * k;
            var trackR = new RectangleF(pad, barY, barW, 3.0f * k);
            _renderer.FillRoundedRect(trackR, 1.5f * k, Color.FromArgb(44, ink.R, ink.G, ink.B));
            float prog = m.DurationSec > 0.1 ? Math.Clamp((float)(m.PositionSec / m.DurationSec), 0.0f, 1.0f) : 0.0f;
            if (prog > 0.005f)
                _renderer.FillRoundedRect(new RectangleF(pad, barY, barW * prog, 3.0f * k), 1.5f * k, Color.FromArgb(235, ink.R, ink.G, ink.B));
        }

        private void DrawNowPlaying(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 14.0f * k;
            var m = _state.Media;
            bool albumGrad = StyleMode == 0 && _state.Settings.CardBackground == CardBackgroundMode.AlbumColours && m.HasSession;
            Color primaryInk = albumGrad ? Color.FromArgb(255, 250, 250, 252) : ink;
            Color secondaryInk = albumGrad ? Color.FromArgb(215, 236, 238, 246) : muted;

            // Album Art / Song Logo on the left
            float artSz = Math.Clamp(Height - pad * 2.0f - 10.0f * k, 46.0f * k, 74.0f * k);
            var artRect = new RectangleF(pad, (Height - artSz - 6.0f * k) * 0.5f, artSz, artSz);
            float artR = 14.0f * k;
            using (var artClip = RoundedPath(artRect, artR))
            {
                Region prev = _renderer.G.Clip;
                _renderer.G.SetClip(artClip, CombineMode.Intersect);
                if (m.HasSession && m.AlbumArt != null)
                {
                    try { _renderer.G.DrawImage(m.AlbumArt, artRect); } catch { }
                }
                else
                {
                    _renderer.FillRoundedRect(artRect, artR, Color.FromArgb(46, accent.R, accent.G, accent.B));
                    _renderer.DrawLucideIcon("music", artRect.X + artRect.Width * 0.5f, artRect.Y + artRect.Height * 0.5f, 24.0f * k, primaryInk, 1.8f);
                }
                _renderer.G.Clip = prev;
                _renderer.DrawRoundedRect(artRect, artR, Color.FromArgb(55, 255, 255, 255), 1.0f);
            }

            // Transport controls on the right: Prev | Play/Pause | Next
            float playSz = 34.0f * k;
            float skipSz = 24.0f * k;
            float ctrlGap = 4.0f * k;
            float nextX = Width - pad - skipSz;
            float playX = nextX - ctrlGap - playSz;
            float prevX = playX - ctrlGap - skipSz;
            float ctrlCy = artRect.Y + artSz * 0.5f;

            var prevRect = new RectangleF(prevX, ctrlCy - skipSz * 0.5f, skipSz, skipSz);
            var playRect = new RectangleF(playX, ctrlCy - playSz * 0.5f, playSz, playSz);
            var nextRect = new RectangleF(nextX, ctrlCy - skipSz * 0.5f, skipSz, skipSz);

            bool prevHov = _renderer.IsHovered(prevRect, _hoverX, _hoverY);
            bool playHov = _renderer.IsHovered(playRect, _hoverX, _hoverY);
            bool nextHov = _renderer.IsHovered(nextRect, _hoverX, _hoverY);

            if (prevHov) _renderer.FillCircle(prevRect.X + skipSz * 0.5f, ctrlCy, skipSz * 0.5f, Color.FromArgb(36, primaryInk.R, primaryInk.G, primaryInk.B));
            _renderer.DrawLucideIcon("skip-back", prevRect.X + skipSz * 0.5f, ctrlCy, 13.5f * k, primaryInk, 1.7f);
            _renderer.AddHitRegion("dw-np-prev", prevRect, () =>
            {
                WindowsSystemHooks.MediaPreviousTrack(_state);
                ForceRenderNow();
            });

            Color btnFill = Color.FromArgb(playHov ? 255 : 230, primaryInk.R, primaryInk.G, primaryInk.B);
            _renderer.FillCircle(playRect.X + playSz * 0.5f, ctrlCy, playSz * 0.5f, btnFill);
            Color glyphCol = ThemeSpec.AdaptiveInkForBackground(primaryInk);
            _renderer.DrawLucideIcon(m.IsPlaying ? "pause" : "play",
                playRect.X + playSz * 0.5f + (m.IsPlaying ? 0.0f : 1.0f * k),
                ctrlCy, 15.0f * k, glyphCol, 1.8f);
            _renderer.AddHitRegion("dw-np-play", playRect, () =>
            {
                WindowsSystemHooks.MediaTogglePlayPause(_state);
                ForceRenderNow();
            });

            if (nextHov) _renderer.FillCircle(nextRect.X + skipSz * 0.5f, ctrlCy, skipSz * 0.5f, Color.FromArgb(36, primaryInk.R, primaryInk.G, primaryInk.B));
            _renderer.DrawLucideIcon("skip-forward", nextRect.X + skipSz * 0.5f, ctrlCy, 13.5f * k, primaryInk, 1.7f);
            _renderer.AddHitRegion("dw-np-next", nextRect, () =>
            {
                WindowsSystemHooks.MediaNextTrack(_state);
                ForceRenderNow();
            });

            // Song Title & Author in the middle
            float textX = artRect.Right + 10.0f * k;
            float textW = Math.Max(48.0f, prevX - textX - 8.0f * k);
            string title = m.HasSession && !string.IsNullOrWhiteSpace(m.Title) ? m.Title : "Nothing playing";
            string author = m.HasSession && !string.IsNullOrWhiteSpace(m.Artist) ? m.Artist : "Play music on Spotify or web";
            _renderer.DrawTextStr(title, new RectangleF(textX, artRect.Y + 6.0f * k, textW, 22.0f * k), 12.5f * k, true, primaryInk);
            _renderer.DrawTextStr(author, new RectangleF(textX, artRect.Y + 29.0f * k, textW, 18.0f * k), 10.0f * k, false, secondaryInk);

            // Interactive progress/seek bar along the bottom
            float barY = Height - 13.0f * k;
            float barW = Width - pad * 2.0f;
            float prog = (m.HasSession && m.DurationSec > 0.1) ? Math.Clamp((float)(m.PositionSec / m.DurationSec), 0.0f, 1.0f) : 0.0f;
            Color barCol = _state.Settings.AccentColorArgb != 0
                ? Color.FromArgb(255, Color.FromArgb(_state.Settings.AccentColorArgb))
                : Color.FromArgb(255, 248, 248, 250);
            float barLum = (0.2126f * barCol.R + 0.7152f * barCol.G + 0.0722f * barCol.B) / 255.0f;
            if (barLum < 0.26f) barCol = Color.FromArgb(255, 248, 248, 250);
            _renderer.FillRoundedRect(new RectangleF(pad, barY, barW, 4.0f * k), 2.0f * k, Color.FromArgb(52, primaryInk.R, primaryInk.G, primaryInk.B));
            if (prog > 0.005f)
                _renderer.FillRoundedRect(new RectangleF(pad, barY, Math.Max(4.0f * k, barW * prog), 4.0f * k), 2.0f * k, barCol);
            if (m.HasSession && m.DurationSec > 0.1)
            {
                _renderer.AddHitRegion("dw-np-seek", new RectangleF(pad, barY - 8.0f * k, barW, 20.0f * k), null, normX =>
                {
                    WindowsSystemHooks.SeekMediaPosition(_state, normX * m.DurationSec);
                    ForceRenderNow();
                });
            }
        }

        private void DrawFlipClock(DateTime now, Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 14.0f * k;
            float gap = 10.0f * k;
            float cardW = (Width - pad * 2.0f - gap) * 0.5f;
            float cardH = Height - pad * 2.0f - 14.0f * k;
            float cardY = pad;
            bool use24 = _state.Settings.Use24HourClock;
            string hh = use24 ? now.ToString("HH") : now.ToString("hh");
            string mm = now.ToString("mm");

            void DrawFlap(float x, string val, string corner)
            {
                var r = new RectangleF(x, cardY, cardW, cardH);
                _renderer.FillRoundedRect(r, 12.0f * k, Color.FromArgb(42, 0, 0, 0));
                _renderer.DrawRoundedRect(r, 12.0f * k, Color.FromArgb(36, ink.R, ink.G, ink.B), 1.0f);
                _renderer.DrawTextStr(val, r, 36.0f * k, true, ink, mono: true, hAlign: StringAlignment.Center);
                // Split-flap horizontal hinge line
                float midY = r.Y + r.Height * 0.5f;
                _renderer.DrawLine(r.X + 2.0f, midY, r.Right - 2.0f, midY, Color.FromArgb(110, 0, 0, 0), 1.5f * k);
                if (!string.IsNullOrEmpty(corner))
                {
                    _renderer.DrawTextStr(corner, new RectangleF(r.X + 7.0f * k, r.Y + 4.0f * k, 32.0f * k, 14.0f * k), 8.2f * k, true, muted);
                }
            }
            DrawFlap(pad, hh, use24 ? "" : now.ToString("tt"));
            DrawFlap(pad + cardW + gap, mm, "");

            _renderer.DrawTextStr($"{now:ddd, MMM d}  ·  :{now:ss}",
                new RectangleF(pad, Height - 18.0f * k, Width - pad * 2.0f, 14.0f * k),
                8.8f * k, true, muted, mono: true, hAlign: StringAlignment.Center);
        }

        private void DrawNetSpeed(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 12.0f * k;
            float down = _state.Telemetry.NetDownKbps;
            float up = _state.Telemetry.NetUpKbps;
            Color dlCol = Color.FromArgb(255, 48, 209, 88);
            Color ulCol = Color.FromArgb(255, 88, 166, 255);

            // Header with live signal dot
            _renderer.FillCircle(pad + 4.0f * k, pad + 6.0f * k, 3.5f * k, down > 1.0f || up > 1.0f ? dlCol : muted);
            _renderer.DrawTextStr("NETWORK", new RectangleF(pad + 12.0f * k, pad - 1.0f * k, Width - pad * 2.0f, 14.0f * k), 8.2f * k, true, muted, mono: true);

            // Translucent twin metric cards (never flat black!)
            float colGap = 8.0f * k;
            float colW = (Width - pad * 2.0f - colGap) * 0.5f;
            float cardY = pad + 18.0f * k;
            float cardH = 38.0f * k;

            var dlCard = new RectangleF(pad, cardY, colW, cardH);
            _renderer.FillRoundedRect(dlCard, 9.0f * k, Color.FromArgb(28, dlCol.R, dlCol.G, dlCol.B));
            _renderer.DrawRoundedRect(dlCard, 9.0f * k, Color.FromArgb(52, dlCol.R, dlCol.G, dlCol.B), 0.9f);
            _renderer.DrawTextStr("\u2193 DOWN", new RectangleF(dlCard.X + 8.0f * k, dlCard.Y + 4.0f * k, colW - 14.0f * k, 12.0f * k), 7.6f * k, true, dlCol);
            _renderer.DrawTextStr(FormatRate(down), new RectangleF(dlCard.X + 8.0f * k, dlCard.Y + 16.0f * k, colW - 14.0f * k, 19.0f * k), 12.0f * k, true, ink, mono: true);

            var ulCard = new RectangleF(pad + colW + colGap, cardY, colW, cardH);
            _renderer.FillRoundedRect(ulCard, 9.0f * k, Color.FromArgb(28, ulCol.R, ulCol.G, ulCol.B));
            _renderer.DrawRoundedRect(ulCard, 9.0f * k, Color.FromArgb(52, ulCol.R, ulCol.G, ulCol.B), 0.9f);
            _renderer.DrawTextStr("\u2191 UP", new RectangleF(ulCard.X + 8.0f * k, ulCard.Y + 4.0f * k, colW - 14.0f * k, 12.0f * k), 7.6f * k, true, ulCol);
            _renderer.DrawTextStr(FormatRate(up), new RectangleF(ulCard.X + 8.0f * k, ulCard.Y + 16.0f * k, colW - 14.0f * k, 19.0f * k), 12.0f * k, true, ink, mono: true);

            // Sleek translucent sparkline container
            var sparkR = new RectangleF(pad, cardY + cardH + 8.0f * k, Width - pad * 2.0f, Math.Max(18.0f * k, Height - (cardY + cardH + 8.0f * k) - pad));
            _renderer.FillRoundedRect(sparkR, 8.0f * k, Color.FromArgb(24, ink.R, ink.G, ink.B));
            _renderer.DrawRoundedRect(sparkR, 8.0f * k, Color.FromArgb(30, ink.R, ink.G, ink.B), 0.8f);
            Array.Copy(_netHist, 1, _netHist, 0, _netHist.Length - 1);
            _netHist[_netHist.Length - 1] = down;
            float maxNet = 500.0f;
            for (int i = 0; i < _netHist.Length; ++i) if (_netHist[i] > maxNet) maxNet = _netHist[i];
            DrawSparkline(new RectangleF(sparkR.X + 2.0f, sparkR.Y + 2.0f, sparkR.Width - 4.0f, sparkR.Height - 4.0f), _netHist, dlCol, maxNet);
        }

        private void DrawCountdown(DateTime now, Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 14.0f * k;
            string label = "Next Weekend";
            DateTime target = now.Date.AddDays(((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7);
            if (target <= now) target = target.AddDays(7);

            // Prefer the user's next upcoming reminder if one exists
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ReminderItem nextRem = null;
            foreach (var r in _state.Reminders)
            {
                if (!r.Completed && r.DueTimestampMs > nowUnix && (nextRem == null || r.DueTimestampMs < nextRem.DueTimestampMs))
                    nextRem = r;
            }
            if (nextRem != null)
            {
                label = string.IsNullOrWhiteSpace(nextRem.Title) ? "Upcoming Reminder" : nextRem.Title;
                target = DateTimeOffset.FromUnixTimeMilliseconds(nextRem.DueTimestampMs).LocalDateTime;
            }

            TimeSpan left = target > now ? (target - now) : TimeSpan.Zero;
            _renderer.DrawTextStr("COUNTDOWN", new RectangleF(pad, pad - 2.0f * k, Width - pad * 2.0f, 14.0f * k), 8.2f * k, true, accent);
            _renderer.DrawTextStr(label, new RectangleF(pad, pad + 13.0f * k, Width - pad * 2.0f, 18.0f * k), 11.2f * k, true, ink);

            string big = left.Days > 0
                ? $"{left.Days}d {left.Hours:D2}h {left.Minutes:D2}m"
                : $"{left.Hours:D2}h {left.Minutes:D2}m {left.Seconds:D2}s";
            _renderer.DrawTextStr(big, new RectangleF(pad, pad + 36.0f * k, Width - pad * 2.0f, 34.0f * k), 21.0f * k, true, ink, mono: true);
            _renderer.DrawTextStr(target.ToString("ddd, MMM d · h:mm tt"), new RectangleF(pad, Height - 20.0f * k, Width - pad * 2.0f, 14.0f * k), 8.5f * k, false, muted);
        }

        private int _friendsPlatformFilter = 0; // 0 = All, 1 = Discord, 2 = Xbox, 3 = Steam

        private void DrawOnlineFriends(Color ink, Color muted, Color faint, Color accent)
        {
            OnlineFriendsService.RefreshIfStale(_state);
            float k = ScalePercent / 100.0f;
            float pad = 14.0f * k;

            List<OnlineFriendInfo> snapshot;
            bool loading;
            string statusNote;
            string discordNote, steamNote, xboxNote;
            lock (_state.SyncRoot)
            {
                loading = _state.OnlineFriends.Loading;
                statusNote = _state.OnlineFriends.StatusNote ?? "";
                discordNote = _state.OnlineFriends.DiscordNote ?? "";
                steamNote = _state.OnlineFriends.SteamNote ?? "";
                xboxNote = _state.OnlineFriends.XboxNote ?? "";
                snapshot = new List<OnlineFriendInfo>(_state.OnlineFriends.Friends);
            }

            var filtered = new List<OnlineFriendInfo>(snapshot.Count);
            foreach (var f in snapshot)
            {
                if (_friendsPlatformFilter == 0 ||
                    (_friendsPlatformFilter == 1 && f.Platform == FriendPlatform.Discord) ||
                    (_friendsPlatformFilter == 2 && f.Platform == FriendPlatform.Xbox) ||
                    (_friendsPlatformFilter == 3 && f.Platform == FriendPlatform.Steam))
                {
                    filtered.Add(f);
                }
            }

            // Header row: title + online count + Refresh + Setup
            _renderer.DrawTextStr("ONLINE FRIENDS", new RectangleF(pad, pad, 130.0f * k, 16.0f * k), 8.6f * k, true, muted);
            string badge = $"{filtered.Count}";
            var badgeR = new RectangleF(pad + 102.0f * k, pad + 1.0f * k, 24.0f * k, 14.0f * k);
            _renderer.FillRoundedRect(badgeR, 7.0f * k, Color.FromArgb(46, 48, 209, 88));
            _renderer.DrawTextStr(badge, badgeR, 8.0f * k, true, Color.FromArgb(255, 72, 232, 114), mono: true, hAlign: StringAlignment.Center);

            var setupR = new RectangleF(Width - pad - 68.0f * k, pad - 1.0f * k, 42.0f * k, 16.0f * k);
            _renderer.FillRoundedRect(setupR, 7.0f * k, Color.FromArgb(28, ink.R, ink.G, ink.B));
            _renderer.DrawTextStr("Keys", setupR, 7.8f * k, true, ink, hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("dw-friends-keys", setupR, () => PromptFriendsKeys(_state));

            var refR = new RectangleF(Width - pad - 22.0f * k, pad - 1.0f * k, 22.0f * k, 16.0f * k);
            _renderer.FillRoundedRect(refR, 7.0f * k, Color.FromArgb(28, ink.R, ink.G, ink.B));
            _renderer.DrawTextStr(loading ? "…" : "\u21BB", refR, 8.6f * k, true, ink, hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("dw-friends-refresh", refR, () => OnlineFriendsService.RefreshIfStale(_state, force: true));

            // Platform filter chips: All · Discord · Xbox · Steam
            float chipY = pad + 20.0f * k;
            (string Label, int FilterIdx, Color Col)[] chips =
            {
                ("All",     0, accent),
                ("Discord", 1, Color.FromArgb(255, 88, 101, 242)),
                ("Xbox",    2, Color.FromArgb(255, 16, 156, 36)),
                ("Steam",   3, Color.FromArgb(255, 42, 157, 244))
            };
            float cx = pad;
            for (int c = 0; c < chips.Length; ++c)
            {
                float cw = (c == 0 ? 34.0f : 56.0f) * k;
                var cr = new RectangleF(cx, chipY, cw, 18.0f * k);
                bool active = _friendsPlatformFilter == chips[c].FilterIdx;
                _renderer.FillRoundedRect(cr, 9.0f * k, active
                    ? Color.FromArgb(72, chips[c].Col.R, chips[c].Col.G, chips[c].Col.B)
                    : Color.FromArgb(20, ink.R, ink.G, ink.B));
                _renderer.DrawTextStr(chips[c].Label, cr, 7.8f * k, active, active ? ink : muted, hAlign: StringAlignment.Center);
                int capIdx = chips[c].FilterIdx;
                _renderer.AddHitRegion($"dw-friends-flt-{c}", cr, () => { _friendsPlatformFilter = capIdx; RenderNow(); });
                cx += cw + 5.0f * k;
            }

            float listY = chipY + 24.0f * k;
            if (filtered.Count == 0)
            {
                // The chosen source explains itself: not connected, no key, failed, or nobody online.
                string msg = _friendsPlatformFilter == 1 ? discordNote
                    : _friendsPlatformFilter == 2 ? xboxNote
                    : _friendsPlatformFilter == 3 ? steamNote
                    : statusNote;
                if (string.IsNullOrWhiteSpace(msg)) msg = "No friends online";
                _renderer.DrawTextStr(msg, new RectangleF(pad, listY + 22.0f * k, Width - pad * 2.0f, 34.0f * k),
                    9.4f * k, false, muted, hAlign: StringAlignment.Center, noWrap: false);
                return;
            }

            int maxRows = 4;
            float rowH = 30.0f * k;
            for (int i = 0; i < Math.Min(maxRows, filtered.Count); ++i)
            {
                var f = filtered[i];
                float ry = listY + i * rowH;
                Color platCol = f.Platform switch
                {
                    FriendPlatform.Discord => Color.FromArgb(255, 88, 101, 242),
                    FriendPlatform.Xbox => Color.FromArgb(255, 16, 156, 36),
                    _ => Color.FromArgb(255, 42, 157, 244)
                };
                string platTag = f.Platform switch
                {
                    FriendPlatform.Discord => "D",
                    FriendPlatform.Xbox => "X",
                    _ => "S"
                };

                var pBadge = new RectangleF(pad, ry + 5.0f * k, 18.0f * k, 18.0f * k);
                _renderer.FillRoundedRect(pBadge, 6.0f * k, Color.FromArgb(220, platCol.R, platCol.G, platCol.B));
                _renderer.DrawTextStr(platTag, pBadge, 8.2f * k, true, Color.White, hAlign: StringAlignment.Center);

                Color dotCol = f.Status.Equals("Away", StringComparison.OrdinalIgnoreCase)
                    ? Color.FromArgb(255, 255, 190, 40)
                    : f.Status.Equals("Busy", StringComparison.OrdinalIgnoreCase)
                        ? Color.FromArgb(255, 255, 84, 74)
                        : Color.FromArgb(255, 48, 209, 88);
                _renderer.FillCircle(pBadge.Right - 1.5f * k, pBadge.Bottom - 1.5f * k, 3.0f * k, dotCol);

                float tx = pBadge.Right + 8.0f * k;
                float tw = Width - tx - pad;
                if (!string.IsNullOrWhiteSpace(f.Activity))
                {
                    _renderer.DrawTextStr(f.Name, new RectangleF(tx, ry + 1.0f * k, tw, 14.0f * k), 9.4f * k, true, ink);
                    _renderer.DrawTextStr(f.Activity, new RectangleF(tx, ry + 14.5f * k, tw, 12.0f * k), 7.8f * k, false, muted);
                }
                else
                {
                    _renderer.DrawTextStr(f.Name, new RectangleF(tx, ry + 5.0f * k, tw - 48.0f * k, 16.0f * k), 9.6f * k, true, ink);
                    _renderer.DrawTextStr(f.Status, new RectangleF(Width - pad - 52.0f * k, ry + 6.0f * k, 52.0f * k, 14.0f * k), 7.8f * k, false, dotCol, hAlign: StringAlignment.Far);
                }
            }
        }

        private static void PromptFriendsKeys(GlobalAppState state)
        {
            string steamCurrent = CredentialStore.Read(FeatureCredentialTargets.SteamApiKey);
            string steamNew = TextPromptForm.AskSecret(
                "Steam Web API Key",
                "Optional: paste your Steam Web API key (steamcommunity.com/dev/apikey) to show online Steam friends. Leave blank to keep/skip.",
                steamCurrent);
            if (steamNew != null && steamNew != steamCurrent)
            {
                if (string.IsNullOrWhiteSpace(steamNew)) CredentialStore.Delete(FeatureCredentialTargets.SteamApiKey);
                else CredentialStore.Save(FeatureCredentialTargets.SteamApiKey, steamNew.Trim());
            }

            string xboxCurrent = CredentialStore.Read(FeatureCredentialTargets.XboxApiKey);
            string xboxNew = TextPromptForm.AskSecret(
                "Xbox Live API Key (OpenXBL)",
                "Optional: paste your OpenXBL API key (xbl.io) to show online Xbox friends. Leave blank to keep/skip.",
                xboxCurrent);
            if (xboxNew != null && xboxNew != xboxCurrent)
            {
                if (string.IsNullOrWhiteSpace(xboxNew)) CredentialStore.Delete(FeatureCredentialTargets.XboxApiKey);
                else CredentialStore.Save(FeatureCredentialTargets.XboxApiKey, xboxNew.Trim());
            }
            OnlineFriendsService.RefreshIfStale(state, force: true);
        }

        private void DrawDailyQuote(Color ink, Color muted, Color accent)
        {
            float k = ScalePercent / 100.0f;
            float pad = 16.0f * k;
            string q = CuratedQuotes[_quoteIndex % CuratedQuotes.Length];
            _renderer.DrawTextStr("\u201C", new RectangleF(pad - 2.0f * k, pad - 8.0f * k, 24.0f * k, 28.0f * k), 24.0f * k, true, accent);
            _renderer.DrawTextStr(q, new RectangleF(pad, pad + 14.0f * k, Width - pad * 2.0f, Height - pad * 2.0f - 24.0f * k),
                11.4f * k, true, ink, vAlign: StringAlignment.Center, noWrap: false);
            _renderer.DrawTextStr("Click for next quote", new RectangleF(pad, Height - 19.0f * k, Width - pad * 2.0f, 13.0f * k),
                8.0f * k, false, muted, hAlign: StringAlignment.Far);
            _renderer.AddHitRegion("dw-quote-next", new RectangleF(pad, pad, Width - pad * 2.0f, Height - pad * 2.0f), () =>
            {
                _quoteIndex = (_quoteIndex + 1) % CuratedQuotes.Length;
                RenderNow();
            });
        }

        private void DrawCustomTile(Color ink, Color muted, Color faint, Color accent)
        {
            float k = ScalePercent / 100.0f;
            if (_state.CustomTiles.Count == 0)
            {
                _renderer.DrawTextStr("\u25A2", new RectangleF(16, 18, Width - 32, 34), 24.0f * k, false, faint, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("Local tile", new RectangleF(16, 60, Width - 32, 18), 10.0f * k, true, ink, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("POST /tile to 127.0.0.1:47823", new RectangleF(16, 80, Width - 32, 18), 8.0f * k, false, muted, hAlign: StringAlignment.Center);
                return;
            }

            CustomTileData tile = _state.CustomTiles[0];
            _renderer.FillCircle(24, 24, 4.0f * k, accent);
            _renderer.DrawTextStr(tile.Title.ToUpperInvariant(), new RectangleF(36, 14, Width - 56, 20), 9.0f * k, true, muted, mono: true);
            _renderer.DrawTextStr(tile.Value, new RectangleF(16, 38, Width - 32, 42), 26.0f * k, true, ink, mono: true);
            if (!string.IsNullOrEmpty(tile.Subtitle))
                _renderer.DrawTextStr(tile.Subtitle, new RectangleF(16, Height - 28.0f * k, Width - 32, 18), 8.5f * k, false, faint);

            _renderer.AddHitRegion("tile-cycle", new RectangleF(2, 2, Width - 4, Height - 4), () =>
            {
                if (_state.CustomTiles.Count > 1)
                {
                    lock (_state.SyncRoot)
                    {
                        CustomTileData first = _state.CustomTiles[0];
                        _state.CustomTiles.RemoveAt(0);
                        _state.CustomTiles.Add(first);
                    }
                }
                RenderNow();
            });
        }

        private static void DrawTrackedFontLine(Graphics g, Font font, string text, float centerX, float top, float tracking, Color color)
        {
            using (font)
            using (var brush = new SolidBrush(color))
            using (var fmt = StringFormat.GenericTypographic)
            {
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                if (string.IsNullOrEmpty(text)) return;
                float[] widths = new float[text.Length];
                float totalW = 0.0f;
                for (int i = 0; i < text.Length; ++i)
                {
                    widths[i] = g.MeasureString(text[i].ToString(), font, 1000, fmt).Width;
                    totalW += widths[i];
                    if (i < text.Length - 1) totalW += tracking;
                }
                float cx = centerX - totalW * 0.5f;
                for (int i = 0; i < text.Length; ++i)
                {
                    g.DrawString(text[i].ToString(), font, brush, cx, top, fmt);
                    cx += widths[i] + tracking;
                }
            }
        }

        private static GraphicsPath RoundedPath(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Max(2.0f, radius * 2.0f);
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ------------------------------------------------------------------
        // Interaction: drag anywhere, controls first
        // ------------------------------------------------------------------
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);

            if (e.Button == MouseButtons.Right)
            {
                ShowWidgetContextMenu();
                return;
            }

            if (e.Button == MouseButtons.Left)
            {
                if (!_state.Settings.LockDesktopWidgets && e.X >= Width - 20 && e.Y >= Height - 20)
                {
                    _isResizing = true;
                    _resizeStartCursor = Cursor.Position;
                    _resizeStartScale = ScalePercent;
                    Capture = true;
                    RenderNow();
                    return;
                }

                try
                {
                    if (_renderer.DispatchClick(e.X, e.Y))
                    {
                        if (!string.IsNullOrEmpty(_renderer.ActiveDragId)) Capture = true;
                        return;
                    }
                }
                catch { }

                if (_state.Settings.LockDesktopWidgets) return;
                Point cursor = Cursor.Position;
                _dragOffsetX = cursor.X - _screenX;
                _dragOffsetY = cursor.Y - _screenY;
                _isDragging = true;
                Capture = true;
                ScreenSnapGuideForm.ShowFor(Screen.FromPoint(cursor).Bounds, false, false, null, null);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _hoverX = e.X;
            _hoverY = e.Y;
            if (!string.IsNullOrEmpty(_renderer.ActiveDragId) && (Control.MouseButtons & MouseButtons.Left) != 0)
            {
                _renderer.DispatchDrag(e.X, e.Y);
                return;
            }
            if (!_pointerInside)
            {
                _pointerInside = true;
                RenderNow();
            }

            if (!_state.Settings.LockDesktopWidgets)
            {
                Cursor = (e.X >= Width - 32 && e.Y >= Height - 32) ? Cursors.SizeNWSE : Cursors.SizeAll;
            }
            else
            {
                Cursor = Cursors.Default;
            }

            if (_isResizing && !_state.Settings.LockDesktopWidgets)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _isResizing = false;
                    Capture = false;
                    return;
                }
                Point cur = Cursor.Position;
                int delta = ((cur.X - _resizeStartCursor.X) + (cur.Y - _resizeStartCursor.Y)) / 4;
                int targetScale = Math.Clamp(_resizeStartScale + delta, 60, 200);
                if (targetScale != ScalePercent)
                {
                    ApplyScale(targetScale);
                }
                return;
            }

            if (_isDragging && !_state.Settings.LockDesktopWidgets)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _isDragging = false;
                    Capture = false;
                    ScreenSnapGuideForm.HideGuide();
                    return;
                }

                // Zero-lag native move + center snap + smart widget-to-widget alignment guides + grid snap
                Point cursor = Cursor.Position;
                int nx = cursor.X - _dragOffsetX;
                int ny = cursor.Y - _dragOffsetY;

                Rectangle mon = Screen.FromPoint(cursor).Bounds;
                int centerX = mon.Left + (mon.Width - Width) / 2;
                int centerY = mon.Top + (mon.Height - Height) / 2;
                const int snapThreshold = 14;
                bool snapX = Math.Abs(nx - centerX) <= snapThreshold;
                bool snapY = Math.Abs(ny - centerY) <= snapThreshold;
                if (snapX) nx = centerX;
                if (snapY) ny = centerY;

                float? alignX = null;
                float? alignY = null;
                const int widgetSnap = 10;
                foreach (var other in AuxiliaryWindows.ActiveWidgets)
                {
                    if (other == null || other == this || other.IsDisposed || !other.Visible) continue;
                    int oLeft = other.Left, oRight = other.Left + other.Width, oMidX = other.Left + other.Width / 2;
                    int oTop = other.Top, oBot = other.Top + other.Height, oMidY = other.Top + other.Height / 2;

                    if (!snapX && !alignX.HasValue)
                    {
                        if (Math.Abs(nx - oLeft) <= widgetSnap) { nx = oLeft; alignX = oLeft - mon.Left; }
                        else if (Math.Abs((nx + Width) - oRight) <= widgetSnap) { nx = oRight - Width; alignX = oRight - mon.Left; }
                        else if (Math.Abs((nx + Width / 2) - oMidX) <= widgetSnap) { nx = oMidX - Width / 2; alignX = oMidX - mon.Left; }
                        else if (Math.Abs(nx - (oRight + 12)) <= widgetSnap) { nx = oRight + 12; alignX = oRight + 12 - mon.Left; }
                        else if (Math.Abs((nx + Width) - (oLeft - 12)) <= widgetSnap) { nx = oLeft - 12 - Width; alignX = oLeft - 12 - mon.Left; }
                    }
                    if (!snapY && !alignY.HasValue)
                    {
                        if (Math.Abs(ny - oTop) <= widgetSnap) { ny = oTop; alignY = oTop - mon.Top; }
                        else if (Math.Abs((ny + Height) - oBot) <= widgetSnap) { ny = oBot - Height; alignY = oBot - mon.Top; }
                        else if (Math.Abs((ny + Height / 2) - oMidY) <= widgetSnap) { ny = oMidY - Height / 2; alignY = oMidY - mon.Top; }
                        else if (Math.Abs(ny - (oBot + 12)) <= widgetSnap) { ny = oBot + 12; alignY = oBot + 12 - mon.Top; }
                        else if (Math.Abs((ny + Height) - (oTop - 12)) <= widgetSnap) { ny = oTop - 12 - Height; alignY = oTop - 12 - mon.Top; }
                    }
                }

                // Subtle 48px grid snap when not locked to center or another widget
                const int gridStep = 48;
                const int gridSnap = 6;
                if (!snapX && !alignX.HasValue)
                {
                    int gx = mon.Left + (int)Math.Round((nx - mon.Left) / (double)gridStep) * gridStep;
                    if (Math.Abs(nx - gx) <= gridSnap) nx = gx;
                }
                if (!snapY && !alignY.HasValue)
                {
                    int gy = mon.Top + (int)Math.Round((ny - mon.Top) / (double)gridStep) * gridStep;
                    if (Math.Abs(ny - gy) <= gridSnap) ny = gy;
                }

                ScreenSnapGuideForm.ShowFor(mon, snapX, snapY, alignX, alignY);

                if (nx == _screenX && ny == _screenY) return;
                _screenX = nx;
                _screenY = ny;
                PositionWindow(); // Native SetWindowPos only — zero per-pixel GDI repaint lag!
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!string.IsNullOrEmpty(_renderer.ActiveDragId))
            {
                _renderer.ClearActiveDrag();
                Capture = false;
                return;
            }
            if (e.Button == MouseButtons.Left && _isResizing)
            {
                _isResizing = false;
                Capture = false;
                if (WidgetType == WidgetType.DayClock)
                    _state.Settings.DayClockScalePercent = ScalePercent;
                AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, this);
                ConfigManager.SaveAtomic(_state);
                RenderNow();
                return;
            }
            if (e.Button == MouseButtons.Left && _isDragging)
            {
                _isDragging = false;
                Capture = false;
                ScreenSnapGuideForm.HideGuide();
                // Refresh glass backdrop once on drop and persist position
                RenderNow();
                AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, this);
                ConfigManager.SaveAtomic(_state);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_pointerInside && !_isDragging && !_isResizing)
            {
                _pointerInside = false;
                _hoverX = -9999.0f;
                _hoverY = -9999.0f;
                RenderNow();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_state.Settings.LockDesktopWidgets) return;
            ApplyScale(ScalePercent + (e.Delta > 0 ? 10 : -10));
        }

        private void ShowWidgetContextMenu()
        {
            ThemedWidgetMenuForm.ShowFor(_state, this, Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Close() destroys the handle first; reading Handle here would
                // recreate it on a disposed form.
                try { if (IsHandleCreated) DesktopLayer.Detach(Handle); } catch { }
                if (_ownsRenderer) _renderer.Dispose();
                _photo?.Dispose();
                _photo = null;
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Full to-do list, opened by clicking a To-Do widget.
    // ========================================================================
    public sealed class TodoListWindow : Form
    {
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private readonly GlobalAppState _state;
        private readonly Action _onChanged;
        private readonly CheckedListBox _list;
        private readonly TextBox _entry;

        public TodoListWindow(GlobalAppState state, Action onChanged)
        {
            _state = state;
            _onChanged = onChanged;

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            bool light = theme.IsLight;
            Color bgWin = light ? Color.FromArgb(245, 245, 248) : (theme.IsGlass ? Color.FromArgb(14, 15, 20) : theme.Fill);
            Color bgHdr = light ? Color.FromArgb(234, 235, 240) : Color.FromArgb(Math.Min(255, bgWin.R + 8), Math.Min(255, bgWin.G + 8), Math.Min(255, bgWin.B + 10));
            Color bgList = light ? Color.White : Color.FromArgb(Math.Min(255, bgWin.R + 12), Math.Min(255, bgWin.G + 12), Math.Min(255, bgWin.B + 16));
            Color fgMain = light ? Color.FromArgb(16, 18, 22) : Color.FromArgb(242, 242, 246);
            Color accentCol = _state.Settings.AccentColorArgb != 0
                ? Color.FromArgb(255, Color.FromArgb(_state.Settings.AccentColorArgb))
                : theme.Accent;

            Text = "To-Do";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = bgWin;
            ForeColor = fgMain;
            ClientSize = new Size(368, 438);
            TopMost = true;
            KeyPreview = true;
            Padding = new Padding(1);

            Paint += (_, pe) =>
            {
                pe.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var pen = new Pen(light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(48, 255, 255, 255), 1.2f);
                pe.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            };
            HandleCreated += (_, _) =>
            {
                try { Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, Width + 1, Height + 1, 22, 22)); } catch { }
            };

            // Draggable theme-matched header bar with Close button
            var header = new Panel { Left = 0, Top = 0, Width = Width, Height = 44, BackColor = bgHdr };
            header.MouseDown += DragBar;
            var title = new Label
            {
                Text = "To-Do",
                Left = 18,
                Top = 11,
                Width = 220,
                Height = 22,
                ForeColor = fgMain,
                Font = Rendering.UiFonts.Get(12.0f, true)
            };
            title.MouseDown += DragBar;
            header.Controls.Add(title);

            var btnClose = new Button
            {
                Text = "\u00D7",
                Left = Width - 38,
                Top = 8,
                Width = 28,
                Height = 28,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.Transparent,
                ForeColor = fgMain,
                Font = Rendering.UiFonts.Get(13.0f, false),
                Cursor = Cursors.Hand
            };
            btnClose.FlatAppearance.BorderSize = 0;
            btnClose.FlatAppearance.MouseOverBackColor = Color.FromArgb(210, 255, 69, 58);
            btnClose.Click += (_, _) => Close();
            header.Controls.Add(btnClose);
            Controls.Add(header);

            _list = new CheckedListBox
            {
                Left = 16,
                Top = 56,
                Width = 336,
                Height = 278,
                BackColor = bgList,
                ForeColor = fgMain,
                BorderStyle = BorderStyle.None,
                CheckOnClick = true,
                Font = Rendering.UiFonts.Get(10.5f, false)
            };
            _list.ItemCheck += (_, e) =>
            {
                if (e.Index < 0 || e.Index >= _state.TodoList.Count) return;
                _state.TodoList[e.Index].Done = e.NewValue == CheckState.Checked;
                ConfigManager.SaveAtomic(_state);
                BeginInvoke(new Action(() => _onChanged?.Invoke()));
            };
            Controls.Add(_list);

            _entry = new TextBox
            {
                Left = 16,
                Top = 346,
                Width = 252,
                BackColor = bgList,
                ForeColor = fgMain,
                BorderStyle = BorderStyle.FixedSingle,
                Font = Rendering.UiFonts.Get(10.5f, false),
                PlaceholderText = "Add a task..."
            };
            _entry.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    AddCurrent();
                    e.SuppressKeyPress = true;
                }
            };
            Controls.Add(_entry);

            var add = new Button
            {
                Text = "Add",
                Left = 276,
                Top = 345,
                Width = 76,
                Height = 28,
                BackColor = accentCol,
                ForeColor = ThemeSpec.AdaptiveInkForBackground(accentCol),
                FlatStyle = FlatStyle.Flat,
                Font = Rendering.UiFonts.Get(10.0f, true),
                Cursor = Cursors.Hand
            };
            add.FlatAppearance.BorderSize = 0;
            add.Click += (_, _) => AddCurrent();
            Controls.Add(add);

            var remove = new Button
            {
                Text = "Remove selected",
                Left = 16,
                Top = 388,
                Width = 152,
                Height = 30,
                BackColor = bgHdr,
                ForeColor = fgMain,
                FlatStyle = FlatStyle.Flat,
                Font = Rendering.UiFonts.Get(9.5f, false),
                Cursor = Cursors.Hand
            };
            remove.FlatAppearance.BorderSize = 0;
            remove.Click += (_, _) =>
            {
                int i = _list.SelectedIndex;
                if (i < 0 || i >= _state.TodoList.Count) return;
                _state.TodoList.RemoveAt(i);
                ConfigManager.SaveAtomic(_state);
                RefreshList();
                _onChanged?.Invoke();
            };
            Controls.Add(remove);

            RefreshList();
        }

        private void DragBar(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
        }

        private void AddCurrent()
        {
            string text = _entry.Text?.Trim() ?? "";
            if (text.Length == 0) return;
            _state.TodoList.Add(new TodoItem { Text = text });
            _entry.Clear();
            ConfigManager.SaveAtomic(_state);
            RefreshList();
            _onChanged?.Invoke();
        }

        private void RefreshList()
        {
            _list.BeginUpdate();
            _list.Items.Clear();
            lock (_state.SyncRoot)
            {
                foreach (TodoItem item in _state.TodoList)
                    _list.Items.Add(item.Text, item.Done);
            }
            _list.EndUpdate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }
    }

    // ========================================================================
    // Full-screen translucent '+' center-snap crosshair shown while dragging
    // any desktop widget so you can align smoothly to exact screen center.
    // ========================================================================
    internal sealed class ScreenSnapGuideForm : Form
    {
        private static ScreenSnapGuideForm _inst;
        private readonly LiquidGlassRenderer _renderer = new();
        private bool _snapX;
        private bool _snapY;
        private float? _alignX;
        private float? _alignY;

        private ScreenSnapGuideForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x00000020 | 0x08000000; // LAYERED | TOOLWINDOW | TRANSPARENT | NOACTIVATE
                return cp;
            }
        }

        public static void ShowFor(Rectangle monitorBounds, bool snapX, bool snapY, float? alignX = null, float? alignY = null)
        {
            try
            {
                if (_inst == null || _inst.IsDisposed) _inst = new ScreenSnapGuideForm();
                if (_inst.Bounds != monitorBounds) _inst.Bounds = monitorBounds;
                bool changed = !_inst.Visible || _inst._snapX != snapX || _inst._snapY != snapY ||
                               _inst._alignX != alignX || _inst._alignY != alignY;
                _inst._snapX = snapX;
                _inst._snapY = snapY;
                _inst._alignX = alignX;
                _inst._alignY = alignY;
                if (!_inst.Visible) _inst.Show();
                if (changed) _inst.RenderGuide();
            }
            catch { }
        }

        public static void HideGuide()
        {
            try
            {
                if (_inst != null && !_inst.IsDisposed && _inst.Visible) _inst.Hide();
            }
            catch { }
        }

        private void RenderGuide()
        {
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            float cx = Width * 0.5f;
            float cy = Height * 0.5f;

            // Subtle gray alignment grid (48px cells) so you can place & align widgets cleanly anywhere
            const int gridStep = 48;
            using (var gridPen = new Pen(Color.FromArgb(34, 195, 200, 210), 1.0f))
            {
                for (int gx = gridStep; gx < Width; gx += gridStep)
                {
                    if (Math.Abs(gx - cx) < 6) continue;
                    _renderer.G.DrawLine(gridPen, gx, 0, gx, Height);
                }
                for (int gy = gridStep; gy < Height; gy += gridStep)
                {
                    if (Math.Abs(gy - cy) < 6) continue;
                    _renderer.G.DrawLine(gridPen, 0, gy, Width, gy);
                }
            }

            // Blue center guidelines on both vertical and horizontal middles
            Color vCol = _snapX ? Color.FromArgb(230, 43, 228, 234) : Color.FromArgb(110, 56, 189, 248);
            Color hCol = _snapY ? Color.FromArgb(230, 43, 228, 234) : Color.FromArgb(110, 56, 189, 248);
            _renderer.DrawLine(cx, 0, cx, Height, vCol, _snapX ? 1.8f : 1.15f);
            _renderer.DrawLine(0, cy, Width, cy, hCol, _snapY ? 1.8f : 1.15f);

            // Smart widget-to-widget alignment lines when snapped to another widget
            if (_alignX.HasValue || _alignY.HasValue)
            {
                using var alignPen = new Pen(Color.FromArgb(225, 43, 228, 234), 1.4f) { DashStyle = DashStyle.Dash };
                if (_alignX.HasValue) _renderer.G.DrawLine(alignPen, _alignX.Value, 0, _alignX.Value, Height);
                if (_alignY.HasValue) _renderer.G.DrawLine(alignPen, 0, _alignY.Value, Width, _alignY.Value);
            }

            // Crisp '+' center marker
            Color plusCol = (_snapX || _snapY) ? Color.FromArgb(245, 43, 228, 234) : Color.FromArgb(175, 56, 189, 248);
            _renderer.DrawLine(cx - 10, cy, cx + 10, cy, plusCol, 2.0f);
            _renderer.DrawLine(cx, cy - 10, cx, cy + 10, plusCol, 2.0f);
            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _renderer.Dispose();
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Custom Theme-Matching Right-Click Context Menu for Desktop Widgets
    // Replaces the legacy Windows ContextMenuStrip with a rounded glass/themed
    // floating card matching the user's active OpenPixel ThemeSpec.
    // ========================================================================
    internal sealed class ThemedWidgetMenuForm : Form
    {
        private static ThemedWidgetMenuForm _active;

        private readonly GlobalAppState _state;
        private readonly DesktopWidgetForm _widget;
        private readonly LiquidGlassRenderer _renderer = new();
        private float _hoverX = -9999.0f;
        private float _hoverY = -9999.0f;
        private bool _closing = false;

        private const int MenuW = 248;

        public static void ShowFor(GlobalAppState state, DesktopWidgetForm widget, Point screenPt)
        {
            try
            {
                if (_active != null && !_active.IsDisposed)
                {
                    _active.Close();
                    _active = null;
                }
            }
            catch { }

            var menu = new ThemedWidgetMenuForm(state, widget, screenPt);
            _active = menu;
            menu.Show();
            menu.Activate();
        }

        private ThemedWidgetMenuForm(GlobalAppState state, DesktopWidgetForm widget, Point screenPt)
        {
            _state = state;
            _widget = widget;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;

            int h = ComputeHeight();
            Size = new Size(MenuW, h);

            Rectangle work = Screen.FromPoint(screenPt).WorkingArea;
            int x = Math.Clamp(screenPt.X + 2, work.Left + 8, Math.Max(work.Left + 8, work.Right - MenuW - 8));
            int y = Math.Clamp(screenPt.Y + 2, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - h - 8));
            Location = new Point(x, y);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x00000008; // WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST
                return cp;
            }
        }

        private int ComputeHeight()
        {
            int h = 14; // top + bottom pad
            h += 28;    // header
            h += 30;    // lock toggle
            h += 44;    // scale pills
            h += 44;    // surface pills
            if (Screen.AllScreens.Length > 1) h += 44; // move to display (supports 6+ monitors)
            h += 30;    // choose colour
            if (_widget.WidgetType == WidgetType.DayClock)
            {
                h += 10;          // divider
                h += 7 * 26;      // 7 visibility toggles
                h += 32;          // letter spacing stepper
            }
            if (_widget.WidgetType == WidgetType.TodoList)
            {
                h += 10 + 28;     // divider + edit tasks
            }
            h += 10 + 30;         // divider + unpin
            return h;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RenderMenu();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            SafeClose();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                SafeClose();
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            _hoverX = e.X;
            _hoverY = e.Y;
            RenderMenu();
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hoverX = -9999.0f;
            _hoverY = -9999.0f;
            RenderMenu();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_renderer.DispatchClick(e.X, e.Y))
                {
                    if (!IsDisposed && !_closing) RenderMenu();
                }
            }
            else if (e.Button == MouseButtons.Right)
            {
                SafeClose();
            }
            base.OnMouseDown(e);
        }

        private void SafeClose()
        {
            if (_closing || IsDisposed) return;
            _closing = true;
            try
            {
                if (_active == this) _active = null;
                Close();
            }
            catch { }
        }

        private void RenderMenu()
        {
            if (_closing || IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            _renderer.ClearHitRegions();

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            bool light = theme.IsLight;
            Color ink = theme.TextPrimary;
            Color muted = theme.TextMuted;
            Color accent = _state.Settings.AccentColorArgb != 0
                ? Color.FromArgb(_state.Settings.AccentColorArgb)
                : theme.Accent;
            Color chipBg = light ? Color.FromArgb(20, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
            Color hoverBg = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);
            Color divCol = light ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);

            var card = new RectangleF(2, 2, Width - 4, Height - 4);
            const float radius = 16.0f;

            // Frosted glass backdrop for Glass themes, or rich themed surface for Dark/Light/Soft themes
            using (var clip = new GraphicsPath())
            {
                float d = radius * 2.0f;
                clip.AddArc(card.X, card.Y, d, d, 180, 90);
                clip.AddArc(card.Right - d, card.Y, d, d, 270, 90);
                clip.AddArc(card.Right - d, card.Bottom - d, d, d, 0, 90);
                clip.AddArc(card.X, card.Bottom - d, d, d, 90, 90);
                clip.CloseFigure();

                Region prev = _renderer.G.Clip;
                _renderer.G.SetClip(clip, CombineMode.Replace);
                bool drewGlass = false;
                if (theme.IsGlass)
                {
                    drewGlass = _renderer.RenderWidgetGlassBackdrop(
                        new Rectangle(Left + 2, Top + 2, Width - 4, Height - 4),
                        card.X, card.Y, card.Width, card.Height,
                        Math.Max(14.0f, _state.Settings.GlassBlurRadius), cornerSheen: 0.7f);
                    if (drewGlass)
                    {
                        Color tint = light ? Color.FromArgb(196, 248, 248, 250) : Color.FromArgb(196, 14, 15, 20);
                        _renderer.FillRoundedRect(card, radius, tint);
                    }
                }
                if (!drewGlass)
                {
                    Color fill = light
                        ? Color.FromArgb(246, 248, 248, 250)
                        : Color.FromArgb(246, Math.Max(16, (int)theme.Fill.R), Math.Max(16, (int)theme.Fill.G), Math.Max(20, (int)theme.Fill.B));
                    _renderer.FillRoundedRect(card, radius, fill);
                }
                _renderer.G.Clip = prev;

                Color rimTop = light ? Color.FromArgb(52, 0, 0, 0) : Color.FromArgb(72, 255, 255, 255);
                Color rimBot = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
                using var rimGrad = new LinearGradientBrush(card, rimTop, rimBot, 45.0f);
                using var rimPen = new Pen(rimGrad, 1.1f);
                _renderer.G.DrawPath(rimPen, clip);
            }

            float padX = 12.0f;
            float innerW = Width - padX * 2.0f;
            float y = 10.0f;

            // Title header
            string title = _widget.WidgetType switch
            {
                WidgetType.DayClock => "Custom Day Widget",
                WidgetType.AnalogClock => "Analog Clock",
                WidgetType.WorldClock => "World Clock",
                WidgetType.MinimalWeather or WidgetType.PlainWeather => "Weather Widget",
                WidgetType.TodoList => "To-Do Widget",
                WidgetType.FocusTimer => "Focus Timer",
                WidgetType.PcStats => "PC Stats",
                WidgetType.StockPrices => "Stocks Widget",
                WidgetType.NowPlaying => "Now Playing Widget",
                WidgetType.FlipClock => "Flip Clock",
                WidgetType.NetSpeed => "Net Speed",
                WidgetType.Countdown => "Countdown",
                WidgetType.DailyQuote => "Daily Quote",
                WidgetType.OnlineFriends => "Online Friends",
                WidgetType.CustomTile => "Custom Tile",
                _ => _widget.WidgetType.ToString()
            };
            _renderer.DrawTextStr(title, new RectangleF(padX + 4.0f, y, innerW - 8.0f, 20.0f), 10.5f, true, muted);
            y += 24.0f;

            void Divider()
            {
                _renderer.DrawLine(padX + 4.0f, y + 4.0f, Width - padX - 4.0f, y + 4.0f, divCol, 1.0f);
                y += 10.0f;
            }

            void ToggleRow(string id, string label, bool active, Action onClick, float rowH = 26.0f, Color? textCol = null, Color? swatch = null)
            {
                var rect = new RectangleF(padX, y, innerW, rowH);
                bool hov = _renderer.IsHovered(rect, _hoverX, _hoverY);
                if (hov) _renderer.FillRoundedRect(rect, 8.0f, hoverBg);
                _renderer.DrawTextStr(label, new RectangleF(rect.X + 8.0f, rect.Y, rect.Width - 34.0f, rect.Height),
                    10.2f, false, textCol ?? ink);
                if (swatch.HasValue)
                {
                    _renderer.FillCircle(rect.Right - 14.0f, rect.Y + rect.Height * 0.5f, 5.5f, swatch.Value);
                    _renderer.DrawCircle(rect.Right - 14.0f, rect.Y + rect.Height * 0.5f, 5.5f, divCol, 1.0f);
                }
                else if (active)
                {
                    _renderer.DrawTextStr("\u2713", new RectangleF(rect.Right - 24.0f, rect.Y, 18.0f, rect.Height),
                        10.8f, true, accent, hAlign: StringAlignment.Center);
                }
                _renderer.AddHitRegion(id, rect, onClick);
                y += rowH;
            }

            // Lock widgets toggle
            ToggleRow("wm-lock", "Lock widgets in place", _state.Settings.LockDesktopWidgets, () =>
            {
                _state.Settings.LockDesktopWidgets = !_state.Settings.LockDesktopWidgets;
                ConfigManager.SaveAtomic(_state);
                _widget.RenderNow();
            }, rowH: 28.0f);

            // Scale segmented row
            _renderer.DrawTextStr("Scale", new RectangleF(padX + 6.0f, y + 2.0f, innerW, 14.0f), 8.6f, true, muted);
            y += 17.0f;
            int[] scales = { 75, 100, 125, 150 };
            float pillGap = 4.0f;
            float pillW = (innerW - pillGap * (scales.Length - 1)) / scales.Length;
            for (int i = 0; i < scales.Length; i++)
            {
                int pct = scales[i];
                var r = new RectangleF(padX + i * (pillW + pillGap), y, pillW, 23.0f);
                bool sel = _widget.ScalePercent == pct;
                bool hov = _renderer.IsHovered(r, _hoverX, _hoverY);
                Color bg = sel ? Color.FromArgb(62, accent.R, accent.G, accent.B) : (hov ? hoverBg : chipBg);
                _renderer.FillRoundedRect(r, 8.0f, bg);
                if (sel) _renderer.DrawRoundedRect(r, 8.0f, Color.FromArgb(165, accent.R, accent.G, accent.B), 1.0f);
                _renderer.DrawTextStr($"{pct}%", r, 9.2f, sel, sel ? ink : muted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion($"wm-sc-{pct}", r, () =>
                {
                    _widget.ApplyScale(pct);
                    if (_widget.WidgetType == WidgetType.DayClock) _state.Settings.DayClockScalePercent = pct;
                    AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, _widget);
                    ConfigManager.SaveAtomic(_state);
                });
            }
            y += 28.0f;

            // Surface segmented row
            _renderer.DrawTextStr("Surface", new RectangleF(padX + 6.0f, y + 2.0f, innerW, 14.0f), 8.6f, true, muted);
            y += 17.0f;
            string[] modes = { "Glass", "Dark", "Light", "Text" };
            float modeW = (innerW - pillGap * (modes.Length - 1)) / modes.Length;
            for (int i = 0; i < modes.Length; i++)
            {
                int mIdx = i;
                var r = new RectangleF(padX + i * (modeW + pillGap), y, modeW, 23.0f);
                bool sel = _widget.StyleMode == mIdx;
                bool hov = _renderer.IsHovered(r, _hoverX, _hoverY);
                Color bg = sel ? Color.FromArgb(62, accent.R, accent.G, accent.B) : (hov ? hoverBg : chipBg);
                _renderer.FillRoundedRect(r, 8.0f, bg);
                if (sel) _renderer.DrawRoundedRect(r, 8.0f, Color.FromArgb(165, accent.R, accent.G, accent.B), 1.0f);
                _renderer.DrawTextStr(modes[i], r, 9.2f, sel, sel ? ink : muted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion($"wm-st-{mIdx}", r, () =>
                {
                    _widget.StyleMode = mIdx;
                    AuxiliaryWindows.NotifyWidgetLayoutChanged(_state, _widget);
                    ConfigManager.SaveAtomic(_state);
                    _widget.RenderNow();
                });
            }
            y += 28.0f;

            // Move to Display row (supports 2, 4, 6+ displays!)
            Screen[] allDisplays = Screen.AllScreens;
            if (allDisplays.Length > 1)
            {
                _renderer.DrawTextStr($"Move to Display ({allDisplays.Length})", new RectangleF(padX + 6.0f, y + 2.0f, innerW, 14.0f), 8.6f, true, muted);
                y += 17.0f;
                Screen curScr = Screen.FromPoint(new Point(_widget.Left + _widget.Width / 2, _widget.Top + _widget.Height / 2));
                float dW = (innerW - pillGap * (allDisplays.Length - 1)) / allDisplays.Length;
                for (int i = 0; i < allDisplays.Length; i++)
                {
                    int dIdx = i;
                    var r = new RectangleF(padX + i * (dW + pillGap), y, dW, 23.0f);
                    bool sel = allDisplays[i].DeviceName == curScr.DeviceName;
                    bool hov = _renderer.IsHovered(r, _hoverX, _hoverY);
                    Color bg = sel ? Color.FromArgb(62, accent.R, accent.G, accent.B) : (hov ? hoverBg : chipBg);
                    _renderer.FillRoundedRect(r, 8.0f, bg);
                    if (sel) _renderer.DrawRoundedRect(r, 8.0f, Color.FromArgb(165, accent.R, accent.G, accent.B), 1.0f);
                    _renderer.DrawTextStr($"{i + 1}", r, 9.2f, sel, sel ? ink : muted, hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion($"wm-disp-{dIdx}", r, () => _widget.MoveToDisplay(dIdx));
                }
                y += 28.0f;
            }

            // Choose colour (applies ONLY to this specific widget; Settings color picker changes all widgets)
            Color curSwatch = _widget.CustomColorArgb != 0
                ? Color.FromArgb(_widget.CustomColorArgb)
                : Color.FromArgb(_state.Settings.DayClockAccentColorArgb);
            if (curSwatch.A < 30) curSwatch = _widget.CustomAccent;
            ToggleRow("wm-color", "Choose colour…", false, () =>
            {
                SafeClose();
                using var cd = new ColorDialog { Color = curSwatch, FullOpen = true };
                if (cd.ShowDialog() == DialogResult.OK)
                {
                    _widget.CustomAccent = cd.Color;
                    _widget.CustomColorArgb = cd.Color.ToArgb();
                    _widget.ForceRenderNow();
                }
            }, rowH: 28.0f, swatch: curSwatch);

            if (_widget.WidgetType == WidgetType.DayClock)
            {
                Divider();
                var s = _state.Settings;
                void DayToggle(string id, string label, Func<bool> get, Action<bool> set)
                {
                    ToggleRow(id, label, get(), () =>
                    {
                        set(!get());
                        ConfigManager.SaveAtomic(_state);
                        _widget.RenderNow();
                    }, rowH: 26.0f);
                }
                DayToggle("dc-t-day", "Show day name", () => s.DayClockShowWeekday, v => s.DayClockShowWeekday = v);
                DayToggle("dc-t-date", "Show date", () => s.DayClockShowDate, v => s.DayClockShowDate = v);
                DayToggle("dc-t-time", "Show time", () => s.DayClockShowTime, v => s.DayClockShowTime = v);
                DayToggle("dc-t-dash", "Dashes around time", () => s.DayClockShowDashes, v => s.DayClockShowDashes = v);
                DayToggle("dc-t-play", "Show now playing", () => s.DayClockShowNowPlaying, v => s.DayClockShowNowPlaying = v);
                DayToggle("dc-t-wth", "Show weather", () => s.DayClockShowWeather, v => s.DayClockShowWeather = v);
                DayToggle("dc-t-bin", "Show Recycle Bin", () => s.DayClockShowRecycleBin, v => s.DayClockShowRecycleBin = v);

                // Inline letter spacing stepper
                var spRow = new RectangleF(padX, y + 2.0f, innerW, 26.0f);
                _renderer.DrawTextStr($"Letter spacing ({s.DayClockLetterSpacing}px)",
                    new RectangleF(spRow.X + 8.0f, spRow.Y, spRow.Width - 68.0f, spRow.Height), 9.6f, false, muted);
                var minusBtn = new RectangleF(spRow.Right - 56.0f, spRow.Y + 2.0f, 24.0f, 22.0f);
                var plusBtn = new RectangleF(spRow.Right - 28.0f, spRow.Y + 2.0f, 24.0f, 22.0f);
                _renderer.FillRoundedRect(minusBtn, 7.0f, _renderer.IsHovered(minusBtn, _hoverX, _hoverY) ? hoverBg : chipBg);
                _renderer.FillRoundedRect(plusBtn, 7.0f, _renderer.IsHovered(plusBtn, _hoverX, _hoverY) ? hoverBg : chipBg);
                _renderer.DrawTextStr("\u2212", minusBtn, 11.0f, true, ink, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("+", plusBtn, 11.0f, true, ink, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("dc-sp-minus", minusBtn, () =>
                {
                    s.DayClockLetterSpacing = Math.Max(0, s.DayClockLetterSpacing - 2);
                    ConfigManager.SaveAtomic(_state);
                    _widget.RenderNow();
                });
                _renderer.AddHitRegion("dc-sp-plus", plusBtn, () =>
                {
                    s.DayClockLetterSpacing = Math.Min(24, s.DayClockLetterSpacing + 2);
                    ConfigManager.SaveAtomic(_state);
                    _widget.RenderNow();
                });
                y += 32.0f;
            }

            if (_widget.WidgetType == WidgetType.TodoList)
            {
                Divider();
                ToggleRow("wm-todo", "Edit tasks…", false, () =>
                {
                    SafeClose();
                    _widget.OpenTodoWindowPublic();
                }, rowH: 28.0f);
            }

            Divider();
            ToggleRow("wm-unpin", "Unpin from desktop", false, () =>
            {
                SafeClose();
                AuxiliaryWindows.ToggleDesktopWidget(_state, _widget.WidgetType);
            }, rowH: 28.0f, textCol: Color.FromArgb(255, 255, 92, 84));

            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_active == this) _active = null;
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
