using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // Auxiliary window manager.
    //   1. Desktop widgets (desktop-layer hosted, per-type renderers)
    //   2. Live .mp4/.mkv video wallpaper (Media Foundation decode)
    //   3. Bottom notch taskbar (real icons, tray, status cluster)
    //   4. Detachable drawers (lyrics, stream chat, no-focus web)
    // ========================================================================
    public static class AuxiliaryWindows
    {
        private static readonly List<DesktopWidgetForm> _widgets = new();
        private static LiveVideoWallpaperForm _wallpaperForm;
        private static BottomTaskbarForm _taskbarForm;
        private static DrawerForm _lyricsDrawer;
        private static DrawerForm _chatDrawer;
        private static WebViewWindow _webWindow;
        private static string _lastWallpaperKey = "";
        private static string _lastWallpaperStamp = "";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, System.Text.StringBuilder pvParam, uint fWinIni);

        public static IReadOnlyList<DesktopWidgetForm> ActiveWidgets => _widgets;
        public static LiveVideoWallpaperForm WallpaperForm => _wallpaperForm;

        public static bool TryGetWallpaperColor(out Color color)
        {
            color = Color.Black;
            LiveVideoWallpaperForm form = _wallpaperForm;
            if (form == null || form.IsDisposed) return false;
            return form.TryGetAverageColor(out color);
        }

        public static bool IsDesktopWidgetPinned(GlobalAppState state, WidgetType type)
        {
            if (_widgets.Exists(w => !w.IsDisposed && w.WidgetType == type)) return true;
            return state?.Settings?.PinnedWidgets != null && state.Settings.PinnedWidgets.Exists(p => p != null && p.Type == (int)type);
        }

        public static void ApplyDayClockSettings(GlobalAppState state)
        {
            if (state == null) return;
            int scale = Math.Clamp(state.Settings.DayClockScalePercent, 50, 200);
            var rec = state.Settings.PinnedWidgets?.Find(p => p != null && p.Type == (int)WidgetType.DayClock);
            if (rec != null) rec.ScalePercent = scale;
            Color widgetCol = Color.FromArgb(state.Settings.DayClockAccentColorArgb);
            foreach (var form in _widgets)
            {
                if (form == null || form.IsDisposed) continue;
                form.CustomAccent = widgetCol;
                if (form.WidgetType == WidgetType.DayClock && form.ScalePercent != scale)
                    form.ApplyScale(scale);
                form.RenderNow();
            }
        }

        public static void ToggleDesktopWidget(GlobalAppState state, WidgetType type)
        {
            DesktopWidgetForm existing = _widgets.Find(w => w.WidgetType == type);
            if (existing != null)
            {
                _widgets.Remove(existing);
                existing.Close();
                existing.Dispose();
                state.Settings.PinnedWidgets.RemoveAll(p => p.Type == (int)type);
                ConfigManager.SaveAtomic(state);
                return;
            }

            var form = new DesktopWidgetForm(state, type, 48 + _widgets.Count * 40, 96 + _widgets.Count * 30);
            _widgets.Add(form);
            form.Show();
            form.AttachAndRender();
            state.Settings.PinnedWidgets.RemoveAll(p => p.Type == (int)type);
            state.Settings.PinnedWidgets.Add(new WidgetPinRecord
            {
                Type = (int)type,
                X = form.Left,
                Y = form.Top,
                ScalePercent = form.ScalePercent
            });
            ConfigManager.SaveAtomic(state);
        }

        // Re-creates the desktop widgets recorded in settings on launch.
        public static void RestorePinnedWidgets(GlobalAppState state)
        {
            foreach (WidgetPinRecord pin in new List<WidgetPinRecord>(state.Settings.PinnedWidgets))
            {
                if (pin == null || !Enum.IsDefined(typeof(WidgetType), pin.Type)) continue;
                WidgetType type = (WidgetType)pin.Type;
                if (_widgets.Exists(w => w.WidgetType == type)) continue;

                var form = new DesktopWidgetForm(state, type, pin.X, pin.Y);
                if (pin.ScalePercent != 100) form.ApplyScale(pin.ScalePercent);
                _widgets.Add(form);
                form.Show();
                form.AttachAndRender();
            }
        }

        public static void NotifyWidgetLayoutChanged(GlobalAppState state, DesktopWidgetForm form)
        {
            WidgetPinRecord record = state.Settings.PinnedWidgets.Find(p => p.Type == (int)form.WidgetType);
            if (record == null)
            {
                record = new WidgetPinRecord { Type = (int)form.WidgetType };
                state.Settings.PinnedWidgets.Add(record);
            }
            record.X = form.Left;
            record.Y = form.Top;
            record.ScalePercent = form.ScalePercent;
            record.StyleMode = form.StyleMode;
            record.CustomAccentArgb = form.CustomAccent.ToArgb();
            SaveCurrentWallpaperLayout(state);
        }

        public static void ForceRepaintAllWidgets(GlobalAppState state = null)
        {
            if (state != null) SaveCurrentWallpaperLayout(state);
            for (int i = _widgets.Count - 1; i >= 0; --i)
            {
                DesktopWidgetForm w = _widgets[i];
                if (w.IsDisposed) { _widgets.RemoveAt(i); continue; }
                if (w.Visible) w.ForceRenderNow();
            }
        }

        private static (string Key, string Stamp) GetCurrentWallpaperIdentity(GlobalAppState state)
        {
            if (state?.Settings?.LiveVideoWallpaperEnabled == true && !string.IsNullOrWhiteSpace(state.Settings.LiveVideoWallpaperPath))
            {
                string vp = state.Settings.LiveVideoWallpaperPath.Trim();
                return ("video:" + vp, "video:" + vp);
            }
            string path = "";
            try
            {
                var sb = new System.Text.StringBuilder(520);
                if (SystemParametersInfoW(0x0073, (uint)sb.Capacity, sb, 0))
                    path = sb.ToString().TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    string transcoded = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                    if (File.Exists(transcoded)) path = transcoded;
                }
            }
            catch { }
            if (string.IsNullOrWhiteSpace(path)) return ("", "");
            long ticks = 0;
            try { if (File.Exists(path)) ticks = File.GetLastWriteTimeUtc(path).Ticks; } catch { }
            // Key distinguishes distinct wallpaper files; if Windows only exposes TranscodedWallpaper, include ticks
            string key = path.EndsWith("TranscodedWallpaper", StringComparison.OrdinalIgnoreCase)
                ? path + "#" + ticks
                : path;
            return (key, path + "#" + ticks);
        }

        private static void SaveCurrentWallpaperLayout(GlobalAppState state)
        {
            if (state == null || !state.Settings.PerWallpaperWidgetLayouts) return;
            var (key, _) = GetCurrentWallpaperIdentity(state);
            if (string.IsNullOrWhiteSpace(key)) return;
            state.Settings.WallpaperLayouts ??= new Dictionary<string, WallpaperLayoutProfile>(StringComparer.OrdinalIgnoreCase);
            var copy = new List<WidgetPinRecord>();
            foreach (var p in state.Settings.PinnedWidgets)
            {
                if (p == null) continue;
                copy.Add(new WidgetPinRecord
                {
                    Type = p.Type,
                    X = p.X,
                    Y = p.Y,
                    ScalePercent = p.ScalePercent,
                    StyleMode = p.StyleMode,
                    CustomAccentArgb = p.CustomAccentArgb
                });
            }
            state.Settings.WallpaperLayouts[key] = new WallpaperLayoutProfile
            {
                Theme = state.Settings.Theme,
                PinnedWidgets = copy
            };
        }

        public static void SyncWallpaperChangeIfNeeded(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            var (key, stamp) = GetCurrentWallpaperIdentity(state);
            if (string.IsNullOrEmpty(stamp)) return;

            if (string.IsNullOrEmpty(_lastWallpaperStamp))
            {
                _lastWallpaperKey = key;
                _lastWallpaperStamp = stamp;
                return;
            }

            bool stampChanged = !string.Equals(stamp, _lastWallpaperStamp, StringComparison.OrdinalIgnoreCase);
            if (!stampChanged && !force) return;

            string prevKey = _lastWallpaperKey;
            _lastWallpaperKey = key;
            _lastWallpaperStamp = stamp;

            // Always invalidate Skia wallpaper glass cache so every widget re-syncs immediately
            SkiaLiquidGlass.InvalidateWallpaperCache();

            // Per-wallpaper widget positions & theme
            if (state.Settings.PerWallpaperWidgetLayouts &&
                !string.IsNullOrEmpty(prevKey) &&
                !string.Equals(prevKey, key, StringComparison.OrdinalIgnoreCase))
            {
                state.Settings.WallpaperLayouts ??= new Dictionary<string, WallpaperLayoutProfile>(StringComparer.OrdinalIgnoreCase);
                // Save outgoing wallpaper layout
                var outCopy = new List<WidgetPinRecord>();
                foreach (var p in state.Settings.PinnedWidgets)
                {
                    if (p == null) continue;
                    outCopy.Add(new WidgetPinRecord
                    {
                        Type = p.Type,
                        X = p.X,
                        Y = p.Y,
                        ScalePercent = p.ScalePercent,
                        StyleMode = p.StyleMode,
                        CustomAccentArgb = p.CustomAccentArgb
                    });
                }
                state.Settings.WallpaperLayouts[prevKey] = new WallpaperLayoutProfile
                {
                    Theme = state.Settings.Theme,
                    PinnedWidgets = outCopy
                };

                // Restore incoming wallpaper layout if previously saved
                if (state.Settings.WallpaperLayouts.TryGetValue(key, out WallpaperLayoutProfile saved) && saved != null)
                {
                    state.Settings.Theme = saved.Theme;
                    state.SnapThemeBlend(saved.Theme);
                    if (saved.PinnedWidgets != null)
                    {
                        ApplySavedWidgetRecords(state, saved.PinnedWidgets);
                    }
                }
                ConfigManager.SaveAtomic(state);
            }

            ForceRepaintAllWidgets();
            WindowsSystemHooks.RequestUiWake();
        }

        private static void ApplySavedWidgetRecords(GlobalAppState state, List<WidgetPinRecord> records)
        {
            var wantedTypes = new HashSet<int>();
            foreach (var r in records) if (r != null) wantedTypes.Add(r.Type);

            // Remove widgets not in the saved layout
            for (int i = _widgets.Count - 1; i >= 0; --i)
            {
                var w = _widgets[i];
                if (w.IsDisposed || !wantedTypes.Contains((int)w.WidgetType))
                {
                    _widgets.RemoveAt(i);
                    try { w.Close(); w.Dispose(); } catch { }
                }
            }

            state.Settings.PinnedWidgets.Clear();
            foreach (var rec in records)
            {
                if (rec == null || !Enum.IsDefined(typeof(WidgetType), rec.Type)) continue;
                WidgetType wt = (WidgetType)rec.Type;
                state.Settings.PinnedWidgets.Add(new WidgetPinRecord
                {
                    Type = rec.Type,
                    X = rec.X,
                    Y = rec.Y,
                    ScalePercent = rec.ScalePercent,
                    StyleMode = rec.StyleMode,
                    CustomAccentArgb = rec.CustomAccentArgb
                });

                var existing = _widgets.Find(w => !w.IsDisposed && w.WidgetType == wt);
                if (existing != null)
                {
                    existing.StyleMode = rec.StyleMode;
                    if (rec.CustomAccentArgb != 0) existing.CustomAccent = Color.FromArgb(rec.CustomAccentArgb);
                    existing.MoveAndScale(rec.X, rec.Y, rec.ScalePercent);
                }
                else
                {
                    var form = new DesktopWidgetForm(state, wt, rec.X, rec.Y);
                    form.StyleMode = rec.StyleMode;
                    if (rec.CustomAccentArgb != 0) form.CustomAccent = Color.FromArgb(rec.CustomAccentArgb);
                    if (rec.ScalePercent != 100) form.ApplyScale(rec.ScalePercent);
                    _widgets.Add(form);
                    form.Show();
                    form.AttachAndRender();
                }
            }
        }

        // Display mode / DPI changes re-clamp every desktop surface instead of
        // leaving widgets at stale coordinates.
        public static void HookDisplayReclamp(GlobalAppState state)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) =>
            {
                try
                {
                    foreach (DesktopWidgetForm w in _widgets)
                    {
                        if (!w.IsDisposed) w.RenderNow();
                    }
                    UpdateBottomTaskbar(state);
                }
                catch { }
            };
        }

        public static void RefreshAllDesktopWidgets(GlobalAppState state)
        {
            TelemetryHistory.Sample(state.Telemetry);
            StockQuotes.Refresh(state.Settings.StockSymbols);
            WeatherService.EnsureFresh(state);
            SyncWallpaperChangeIfNeeded(state);

            for (int i = _widgets.Count - 1; i >= 0; --i)
            {
                DesktopWidgetForm w = _widgets[i];
                if (w.IsDisposed) { _widgets.RemoveAt(i); continue; }
                if (w.Visible) w.RefreshIfStale();
            }
        }

        public static void UpdateLiveVideoWallpaper(GlobalAppState state)
        {
            if (state.Settings.LiveVideoWallpaperEnabled)
            {
                string path = state.Settings.LiveVideoWallpaperPath ?? "";
                if (_wallpaperForm == null || _wallpaperForm.IsDisposed)
                {
                    _wallpaperForm = new LiveVideoWallpaperForm(state);
                    _wallpaperForm.Show();
                }
                _wallpaperForm.UpdateSource(path);
                _wallpaperForm.StepAndRenderFrame();
            }
            else if (_wallpaperForm != null && !_wallpaperForm.IsDisposed)
            {
                _wallpaperForm.Close();
                _wallpaperForm.Dispose();
                _wallpaperForm = null;
            }
        }

        public static void HideWindowsNativeTaskbar()
        {
            IntPtr hTray = TrayIcons.ExplorerTray();
            if (hTray != IntPtr.Zero) Win32Layered.ShowWindow(hTray, 0); // SW_HIDE
            IntPtr hSec = Win32Layered.FindWindowW("Shell_SecondaryTrayWnd", null);
            while (hSec != IntPtr.Zero)
            {
                Win32Layered.ShowWindow(hSec, 0);
                hSec = Win32Layered.FindWindowExW(IntPtr.Zero, hSec, "Shell_SecondaryTrayWnd", null);
            }
        }

        public static void UpdateBottomTaskbar(GlobalAppState state)
        {
            if (state.Settings.BottomTaskbarEnabled)
            {
                if (_taskbarForm == null || _taskbarForm.IsDisposed)
                {
                    TrayIcons.Start();
                    _taskbarForm = new BottomTaskbarForm(state);
                    SpawnTaskbarWatchdogProcess();
                }
                HideWindowsNativeTaskbar();
                _taskbarForm.Show();
                _taskbarForm.RenderNow();
            }
            else
            {
                if (_taskbarForm != null && !_taskbarForm.IsDisposed)
                {
                    _taskbarForm.Close();
                    _taskbarForm.Dispose();
                    _taskbarForm = null;
                }
                TrayIcons.Stop();
                RestoreWindowsNativeTaskbar();
            }
        }

        public static void RestoreWindowsNativeTaskbar()
        {
            IntPtr hTray = TrayIcons.ExplorerTray();
            if (hTray != IntPtr.Zero) Win32Layered.ShowWindow(hTray, 5); // SW_SHOW
            IntPtr hSec = Win32Layered.FindWindowW("Shell_SecondaryTrayWnd", null);
            while (hSec != IntPtr.Zero)
            {
                Win32Layered.ShowWindow(hSec, 5);
                hSec = Win32Layered.FindWindowExW(IntPtr.Zero, hSec, "Shell_SecondaryTrayWnd", null);
            }
        }

        private static bool _watchdogSpawned;

        public static void SpawnTaskbarWatchdogProcess()
        {
            // Spawn a detached watchdog outside OpenPixel's process tree so even if
            // OpenPixel is killed via Task Manager ("End task" / "End process tree"),
            // the original Windows taskbar is immediately restored.
            if (_watchdogSpawned) return;
            _watchdogSpawned = true;
            try
            {
                string exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    int pid = Environment.ProcessId;
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"\" /b \"{exe}\" --watchdog {pid}")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
            }
            catch { }
        }

        public static void UpdateDrawers(GlobalAppState state)
        {
            if (state.LyricsDrawerVisible)
            {
                _lyricsDrawer ??= new DrawerForm(state, 0);
                _lyricsDrawer.Show();
                _lyricsDrawer.RenderNow();
            }
            else if (_lyricsDrawer != null) _lyricsDrawer.Hide();

            if (state.ChatDrawerVisible)
            {
                _chatDrawer ??= new DrawerForm(state, 1);
                _chatDrawer.Show();
                _chatDrawer.RenderNow();
            }
            else if (_chatDrawer != null) _chatDrawer.Hide();

            if (state.WebDrawerVisible)
            {
                if (_webWindow == null || _webWindow.IsDisposed) _webWindow = new WebViewWindow(state);
                _webWindow.Navigate(state.CurrentWebDrawerUrl, state.CurrentWebDrawerTitle);
                _webWindow.Present();
            }
            else if (_webWindow != null)
            {
                // Stay completely dormant (and free) when closed.
                _webWindow.Close();
                _webWindow.Dispose();
                _webWindow = null;
            }
        }

        public static void CloseAll(GlobalAppState state)
        {
            foreach (DesktopWidgetForm w in _widgets) { try { w.Close(); w.Dispose(); } catch { } }
            _widgets.Clear();
            try { _wallpaperForm?.Close(); _wallpaperForm?.Dispose(); } catch { }
            try { _taskbarForm?.Close(); _taskbarForm?.Dispose(); } catch { }
            try { _lyricsDrawer?.Close(); _lyricsDrawer?.Dispose(); } catch { }
            try { _chatDrawer?.Close(); _chatDrawer?.Dispose(); } catch { }
            try { _webWindow?.Close(); _webWindow?.Dispose(); } catch { }
            _wallpaperForm = null;
            _taskbarForm = null;
            _lyricsDrawer = null;
            _chatDrawer = null;
            _webWindow = null;
            TrayIcons.Stop();
            RestoreWindowsNativeTaskbar();
        }
    }

    // ========================================================================
    // Live video wallpaper
    // ========================================================================
    public sealed class LiveVideoWallpaperForm : Form
    {
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly VideoWallpaperDecoder _decoder = new();
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };
        private string _path = "";
        private float _phase;
        private long _lastPaintMs;
        private int _pausePollMs;
        private bool _paused;

        public LiveVideoWallpaperForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Rectangle scr = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            Bounds = new Rectangle(scr.Left, scr.Top, scr.Width, scr.Height);
            _timer.Tick += (_, _) => StepAndRenderFrame();
            _timer.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000 | 0x00000020; // LAYERED|TOOLWINDOW|NOACTIVATE|TRANSPARENT
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            DesktopLayer.Attach(Handle, asWallpaper: true);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x007E || m.Msg == 0x001A)
            {
                DesktopLayer.Reset();
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed) DesktopLayer.Attach(Handle, asWallpaper: true);
                }));
            }
            base.WndProc(ref m);
        }

        public void UpdateSource(string path)
        {
            path ??= "";
            if (path == _path) return;
            _path = path;

            if (path.Length > 0 && File.Exists(path))
            {
                _decoder.Start(path);
            }
            else
            {
                _decoder.Stop();
            }
        }

        public bool TryGetAverageColor(out Color color)
        {
            if (_decoder.HasVideo && _decoder.TryGetAverageColor(out color)) return true;
            color = Color.Black;
            return false;
        }

        private bool ShouldPause()
        {
            if (_state.IsFullscreenGameActive) return true;
            if (_state.Settings.PauseEffectsOnBattery &&
                System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) return true;
            if (_state.Settings.PauseVideoWallpaperWhenCovered && IsCoveredByMaximizedWindow()) return true;
            if (ExternalWallpaperToolRunning()) return true;
            return false;
        }

        private bool IsCoveredByMaximizedWindow()
        {
            IntPtr fg = Win32Layered.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            Win32Layered.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            if (!IsZoomed(fg)) return false;
            return true;
        }

        private static long _externalCheckMs;
        private static bool _externalRunning;

        // Lively / Wallpaper Engine own the desktop layer themselves; running ours
        // on top of them would flicker between the two renderers.
        private static bool ExternalWallpaperToolRunning()
        {
            if (Environment.TickCount64 - _externalCheckMs < 10000) return _externalRunning;
            _externalCheckMs = Environment.TickCount64;
            _externalRunning = false;
            foreach (string name in new[] { "Lively", "livelywpf", "wallpaper32", "wallpaper64" })
            {
                try
                {
                    if (Process.GetProcessesByName(name).Length > 0) { _externalRunning = true; break; }
                }
                catch { }
            }
            return _externalRunning;
        }

        public void StepAndRenderFrame()
        {
            if (IsDisposed || !IsHandleCreated) return;
            long now = Environment.TickCount64;
            int minInterval = _paused ? 400 : 28;
            if (now - _lastPaintMs < minInterval) return;
            _lastPaintMs = now;

            _paused = ShouldPause();
            if (_paused)
            {
                _decoder.Pause();
            }
            else
            {
                _decoder.Resume();
            }

            if (_state.IsFullscreenGameActive)
            {
                if (Visible) Hide();
                return;
            }
            if (!Visible) Show();
            DesktopLayer.Attach(Handle, asWallpaper: true);
            Win32Layered.SetWindowPos(Handle, new IntPtr(1), Left, Top, Width, Height, 0x0010 | 0x0001);

            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            Graphics g = _renderer.G;

            bool drewFrame = _decoder.HasVideo &&
                             _decoder.DrawFrame(g, new Rectangle(0, 0, Width, Height), BuildColorMatrix());

            if (!drewFrame)
            {
                DrawFallbackGradient(g, now);
            }
            else
            {
                DrawHueTint(g);
            }

            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        private void DrawFallbackGradient(Graphics g, long now)
        {
            _phase += 0.08f;
            float hueShift = _state.Settings.WallpaperHue;
            int r1 = Math.Clamp((int)(16 + 14 * MathF.Sin(_phase + hueShift)), 6, 60);
            int g1 = Math.Clamp((int)(24 + 20 * MathF.Cos(_phase * 0.7f)), 8, 80);
            int b1 = Math.Clamp((int)(42 + 26 * MathF.Sin(_phase * 0.5f)), 16, 110);
            int r2 = Math.Clamp((int)(38 + 20 * MathF.Cos(_phase * 0.9f)), 12, 90);
            int g2 = Math.Clamp((int)(14 + 12 * MathF.Sin(_phase * 1.1f)), 6, 60);
            int b2 = Math.Clamp((int)(52 + 24 * MathF.Cos(_phase * 0.6f)), 20, 110);

            using (var grad = new LinearGradientBrush(
                new PointF(0, 0), new PointF(Width, Height),
                Color.FromArgb(255, r1, g1, b1),
                Color.FromArgb(255, r2, g2, b2)))
            {
                g.FillRectangle(grad, 0, 0, Width, Height);
            }

            for (int i = 0; i < 4; ++i)
            {
                float ox = Width * (0.2f + 0.2f * i) + MathF.Sin(_phase * 1.3f + i) * 45.0f;
                float oy = Height * 0.5f + MathF.Cos(_phase * 0.9f + i * 1.7f) * 35.0f;
                _renderer.FillCircle(ox, oy, 55.0f + i * 12.0f, Color.FromArgb(26, 94, 210, 255));
            }
        }

        // Brightness / contrast / saturation run as a single GDI+ colour matrix
        // while the frame is blitted, so adjusting them costs no extra pass.
        private ColorMatrix BuildColorMatrix()
        {
            AppSettings s = _state.Settings;
            float sat = Math.Clamp(s.WallpaperSaturation, 0.0f, 200.0f) / 100.0f;
            float bright = Math.Clamp(s.WallpaperBrightness, 20.0f, 200.0f) / 100.0f;
            float contrast = Math.Clamp(s.WallpaperContrast, 20.0f, 200.0f) / 100.0f;
            if (Math.Abs(sat - 1.0f) < 0.01f && Math.Abs(bright - 1.0f) < 0.01f && Math.Abs(contrast - 1.0f) < 0.01f)
                return null;

            float scale = bright * contrast;
            float translate = 0.5f * (1.0f - contrast) * bright;
            const float lr = 0.213f, lg = 0.715f, lb = 0.072f;
            float inv = 1.0f - sat;

            return new ColorMatrix(new[]
            {
                new[] { (lr * inv + sat) * scale, lr * inv * scale, lr * inv * scale, 0.0f, 0.0f },
                new[] { lg * inv * scale, (lg * inv + sat) * scale, lg * inv * scale, 0.0f, 0.0f },
                new[] { lb * inv * scale, lb * inv * scale, (lb * inv + sat) * scale, 0.0f, 0.0f },
                new[] { 0.0f, 0.0f, 0.0f, 1.0f, 0.0f },
                new[] { translate, translate, translate, 0.0f, 1.0f }
            });
        }

        // Hue is a translucent wash on top of the corrected frame: it shifts the
        // perceived colour without a per-pixel pass on every decoded frame.
        private void DrawHueTint(Graphics g)
        {
            float hue = ((_state.Settings.WallpaperHue % 360.0f) + 360.0f) % 360.0f;
            if (hue < 1.0f) return;
            Color tint = HsvToRgb(hue, 0.85f, 1.0f);
            using var brush = new SolidBrush(Color.FromArgb(26, tint));
            g.FillRectangle(brush, 0, 0, Width, Height);
        }

        private static Color HsvToRgb(float hueDegrees, float saturation, float value)
        {
            float c = value * saturation;
            float h = hueDegrees / 60.0f;
            float x = c * (1.0f - Math.Abs(h % 2.0f - 1.0f));
            float m = value - c;
            float r, g, b;
            if (h < 1.0f) { r = c; g = x; b = 0; }
            else if (h < 2.0f) { r = x; g = c; b = 0; }
            else if (h < 3.0f) { r = 0; g = c; b = x; }
            else if (h < 4.0f) { r = 0; g = x; b = c; }
            else if (h < 5.0f) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromArgb(255, (int)((r + m) * 255), (int)((g + m) * 255), (int)((b + m) * 255));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Stop();
                _timer.Dispose();
                try { if (IsHandleCreated) DesktopLayer.Detach(Handle); } catch { }
                _decoder.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Bottom notch taskbar
    // ========================================================================
    public sealed partial class BottomTaskbarForm : Form
    {
        private const int BarHeight = 56;
        private const int BottomMargin = 0;
        private const int FlarePad = 18;

        private const uint ABM_NEW = 0x00000000;
        private const uint ABM_REMOVE = 0x00000001;
        private const uint ABM_QUERYPOS = 0x00000002;
        private const uint ABM_SETPOS = 0x00000003;
        private const uint ABE_BOTTOM = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public Win32Layered.RECT rc;
            public int lParam;
        }

        [DllImport("shell32.dll")]
        private static extern uint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        private bool _appBarRegistered;
        private Rectangle _appBarMonitor = Rectangle.Empty;
        private float _hideSlide01;       // 0 = docked visible, 1 = slid down off-screen
        private float _hideSlideTarget;

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private float _mouseX = -1000;
        private float _mouseY = -1000;

        private readonly Dictionary<string, float> _animValues = new();
        private readonly Dictionary<string, float> _animTargets = new();
        private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 12 };
        private readonly System.Windows.Forms.Timer _visibilityTimer = new() { Interval = 120 };
        private readonly System.Windows.Forms.Timer _dragHoverTimer = new() { Interval = 450 };
        private List<TaskbarApp> _cachedDockApps = new();
        private IReadOnlyList<TrayIcon> _cachedTray = Array.Empty<TrayIcon>();
        private readonly List<(RectangleF Rect, TrayIcon Icon)> _trayZones = new();
        private long _lastAppsRefreshMs;
        private readonly List<(RectangleF Rect, TaskbarApp App, bool IsShowDesktop)> _dragZones = new();
        private readonly List<(RectangleF Rect, string Label, TaskbarApp App)> _hoverZones = new();
        private TaskbarApp _dragHoverApp;
        private bool _dragHoverShowDesktop;
        private StartMenuForm _startMenu;
        private TaskbarHoverPopupForm _hoverPopup;
        private string _lastHoverKey = "";
        private long _lastAnimTicks;
        private bool _paintPending;
        private int _clockSecond = -1;
        private bool _forceHidden;
        private bool _highResTimer;
        private readonly System.Windows.Forms.Timer _previewTimer = new() { Interval = 280 };
        private (RectangleF Rect, string Label, TaskbarApp App) _previewZone;

        private static long _netCheckMs;
        private static bool _netWired;
        private static bool _netWireless;
        private static bool _netAvailable;

        public BottomTaskbarForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            AllowDrop = true;
            StartPosition = FormStartPosition.Manual;
            Rectangle mon = TargetMonitor().Bounds;
            int initW = 560;
            Bounds = new Rectangle(mon.Left + (mon.Width - initW) / 2, mon.Bottom - BarHeight - BottomMargin, initW, BarHeight);

            _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); ShowHoverPopup(_previewZone); };
            _animTimer.Tick += (_, _) => StepTaskbarAnimations();
            _animTimer.Start();
            _visibilityTimer.Tick += (_, _) => TickVisibility();
            _visibilityTimer.Start();
            _dragHoverTimer.Tick += (_, _) =>
            {
                _dragHoverTimer.Stop();
                if (_dragHoverShowDesktop)
                {
                    TriggerShowDesktop();
                    _dragHoverShowDesktop = false;
                }
                else if (_dragHoverApp != null)
                {
                    TaskbarApps.Activate(_dragHoverApp);
                    _dragHoverApp = null;
                }
            };
        }

        private MonitorInfo TargetMonitor()
        {
            Screen[] screens = Screen.AllScreens;
            int idx = Math.Clamp(_state.Settings.MonitorIndex, 0, Math.Max(0, screens.Length - 1));
            Rectangle b = screens.Length > 0 ? screens[idx].Bounds : new Rectangle(0, 0, 1920, 1080);
            return new MonitorInfo { Bounds = b };
        }

        private struct MonitorInfo { public Rectangle Bounds; }

        private float Animate(string key, float target)
        {
            _animTargets[key] = target;
            if (!_animValues.TryGetValue(key, out float value))
            {
                _animValues[key] = target;
                return target;
            }
            return value;
        }

        private void StepTaskbarAnimations()
        {
            if (IsDisposed) { _animTimer.Stop(); return; }
            // Stopwatch, not TickCount64: its ~16 ms steps made every other frame jump.
            long now = Stopwatch.GetTimestamp();
            float dt = _lastAnimTicks > 0 ? Math.Clamp((float)(now - _lastAnimTicks) / Stopwatch.Frequency, 0.001f, 0.05f) : 0.016f;
            _lastAnimTicks = now;

            bool moved = false;
            // Match island.js exponential easing: v + (t - v) * (1 - exp(-dt * rate))
            float hoverAlpha = 1.0f - MathF.Exp(-dt * 14.0f);
            foreach (KeyValuePair<string, float> pair in _animTargets)
            {
                _animValues.TryGetValue(pair.Key, out float current);
                float next = current + (pair.Value - current) * hoverAlpha;
                if (MathF.Abs(next - pair.Value) < 0.004f)
                {
                    next = pair.Value;
                    if (MathF.Abs(current - pair.Value) > 0.001f) moved = true;
                }
                else moved = true;
                _animValues[pair.Key] = next;
            }

            float slideAlpha = 1.0f - MathF.Exp(-dt * 16.0f);
            float slideNext = _hideSlide01 + (_hideSlideTarget - _hideSlide01) * slideAlpha;
            if (MathF.Abs(slideNext - _hideSlideTarget) < 0.004f)
            {
                if (MathF.Abs(_hideSlide01 - _hideSlideTarget) > 0.001f) moved = true;
                slideNext = _hideSlideTarget;
            }
            else moved = true;
            _hideSlide01 = slideNext;

            SetHighResolutionTimer(moved); // while something is actually in motion

            int second = DateTime.Now.Second;
            if (second != _clockSecond) { _clockSecond = second; moved = true; }

            if (moved || _paintPending) RenderNow();
        }

        private void SetHighResolutionTimer(bool wanted)
        {
            if (wanted == _highResTimer) return;
            _highResTimer = wanted;
            if (wanted) Win32Layered.BeginHighResolutionTimer();
            else Win32Layered.EndHighResolutionTimer();
        }

        private void SyncAppBarReservation(bool shouldReserve)
        {
            if (!IsHandleCreated) return;
            Rectangle mon = TargetMonitor().Bounds;
            if (!shouldReserve)
            {
                if (_appBarRegistered)
                {
                    var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Handle };
                    try { SHAppBarMessage(ABM_REMOVE, ref abd); } catch { }
                    _appBarRegistered = false;
                    _appBarMonitor = Rectangle.Empty;
                }
                return;
            }

            if (_appBarRegistered && _appBarMonitor == mon) return;

            var data = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                hWnd = Handle,
                uCallbackMessage = 0x8000 + 42,
                uEdge = ABE_BOTTOM,
                rc = new Win32Layered.RECT
                {
                    left = mon.Left,
                    right = mon.Right,
                    top = mon.Bottom - BarHeight,
                    bottom = mon.Bottom
                }
            };
            try
            {
                if (!_appBarRegistered)
                {
                    SHAppBarMessage(ABM_NEW, ref data);
                    _appBarRegistered = true;
                }
                SHAppBarMessage(ABM_QUERYPOS, ref data);
                data.rc.top = data.rc.bottom - BarHeight;
                SHAppBarMessage(ABM_SETPOS, ref data);
                _appBarMonitor = mon;
            }
            catch { }
        }

        private bool _autoHideRevealed = false;
        private long _autoHideLeaveMs = 0;

        private void TickVisibility()
        {
            if (IsDisposed) { _visibilityTimer.Stop(); return; }

            if (_state.Settings.BottomTaskbarEnabled)
            {
                AuxiliaryWindows.HideWindowsNativeTaskbar();
            }

            if (_state.IsFullscreenGameActive || _state.IsAnyFullscreenApp)
            {
                SyncAppBarReservation(false);
                if (Visible) Hide();
                _forceHidden = true;
                _autoHideRevealed = false;
                return;
            }

            _forceHidden = false;
            bool autoHideSetting = _state.Settings.TaskbarAutoHideMaximized;
            SyncAppBarReservation(!autoHideSetting);

            bool maximized = autoHideSetting && IsForegroundMaximized();
            if (!maximized)
            {
                _autoHideRevealed = false;
                _autoHideLeaveMs = 0;
                _hideSlideTarget = 0.0f;
                if (!Visible)
                {
                    Show();
                    RenderNow();
                }
                return;
            }

            // Debounced bottom-edge reveal: trigger at bottom 4px, hold while pointer
            // stays inside taskbar + popup zone, and wait 340ms after leaving before sliding down.
            Rectangle mon = TargetMonitor().Bounds;
            int cy = Cursor.Position.Y;
            long nowMs = Environment.TickCount64;
            bool inTrigger = cy >= mon.Bottom - 4;
            bool inKeepZone = cy >= mon.Bottom - (BarHeight + 24) || _trayFlyout is { Visible: true } ||
                              (_hoverPopup is { Visible: true } && _hoverPopup.Bounds.Contains(Cursor.Position));

            if (inTrigger)
            {
                _autoHideRevealed = true;
                _autoHideLeaveMs = 0;
            }
            else if (_autoHideRevealed)
            {
                if (inKeepZone)
                {
                    _autoHideLeaveMs = 0;
                }
                else
                {
                    if (_autoHideLeaveMs == 0) _autoHideLeaveMs = nowMs;
                    else if (nowMs - _autoHideLeaveMs >= 340)
                    {
                        _autoHideRevealed = false;
                        _autoHideLeaveMs = 0;
                    }
                }
            }

            _hideSlideTarget = _autoHideRevealed ? 0.0f : 1.0f;
            if (!Visible && _hideSlide01 < 0.98f)
            {
                Show();
                RenderNow();
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private bool IsForegroundMaximized()
        {
            IntPtr fg = Win32Layered.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle || !IsWindowVisible(fg)) return false;
            Win32Layered.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(fg, cls, cls.Capacity);
            string cname = cls.ToString();
            if (cname == "Progman" || cname == "WorkerW" || cname == "Shell_TrayWnd" ||
                cname == "Shell_SecondaryTrayWnd" || cname == "NotifyIconOverflowWindow" ||
                cname == "tooltips_class32" || cname == "Windows.UI.Core.CoreWindow")
                return false;
            if (IsZoomed(fg)) return true;
            if (!Win32Layered.GetWindowRect(fg, out Win32Layered.RECT r)) return false;
            Rectangle b = TargetMonitor().Bounds;
            return r.left <= b.Left + 4 && r.top <= b.Top + 4 && r.right >= b.Right - 4 && r.bottom >= b.Bottom - 4;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        private int MeasureWidth(int apps, int tray)
        {
            int width = FlarePad * 2 + 24; // concave shoulder pads + left/right inner padding
            width += 40 + 8;               // start button
            width += apps * 46;            // app slots
            if (_state.Media.HasSession) width += 62; // inline mini album art + play/pause
            width += 8 + 1 + 8;            // divider
            width += tray * 26;            // tray icons
            width += 24;                   // overflow chevron
            width += 24 + 24 + 26;         // wifi + volume + battery
            width += 10 + 98;              // clock block
            width += 8 + 1 + 8;            // divider
            width += 34 + 18;              // bell + show desktop strip + right padding
            return width;
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            _paintPending = false;

            if (_state.IsFullscreenGameActive || _forceHidden)
            {
                if (Visible) Hide();
                return;
            }

            Rectangle monitor = TargetMonitor().Bounds;
            long nowTick = Environment.TickCount64;
            if (nowTick - _lastAppsRefreshMs >= 400 || _cachedDockApps.Count == 0)
            {
                _lastAppsRefreshMs = nowTick;
                TaskbarApps.Refresh();
                _cachedTray = TrayIcons.Snapshot();
                int maxFitApps = Math.Max(4, Math.Min(16, (monitor.Width - 440) / 46));
                _cachedDockApps = TaskbarApps.DockItems(maxFitApps);
            }
            List<TrayIcon> tray = PinnedTrayIcons(_cachedTray);
            int trayCount = tray.Count;
            List<TaskbarApp> dockApps = _cachedDockApps;

            int width = MeasureWidth(dockApps.Count, trayCount);
            int x = monitor.Left + (monitor.Width - width) / 2;
            int slideOffset = (int)MathF.Round(_hideSlide01 * (BarHeight + 2));
            int y = monitor.Bottom - BarHeight - BottomMargin + slideOffset;
            var target = new Rectangle(x, y, width, BarHeight);
            if (Bounds != target) Bounds = target;

            if (_hideSlide01 >= 0.99f && _hideSlideTarget >= 0.99f)
            {
                if (Visible) Hide();
                return;
            }

            if (!Visible) Show();
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            _renderer.ClearHitRegions();
            _dragZones.Clear();
            _hoverZones.Clear();
            _trayZones.Clear();

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            var barRect = new RectangleF(FlarePad, 2, Width - FlarePad * 2, Height - 2);
            float notchR = Math.Min((Height - 4) * 0.45f, 18.0f * Math.Clamp(_state.Settings.CornerRadiusScale, 0.4f, 1.4f));
            // Flush bottom-docked upside-down notch with inverted concave outer shoulders
            using GraphicsPath path = _renderer.CreateBottomTaskbarNotchPath(barRect.X, barRect.Y, barRect.Width, barRect.Height, notchR);
            Graphics g = _renderer.G;
            Region prev = g.Clip;
            g.SetClip(path, CombineMode.Replace);

            bool drewGlass = false;
            if (theme.IsGlass || _state.Settings.Theme == SurfaceTheme.Acrylic)
            {
                // Exact same crystal glass + optical distortion as the top notch!
                drewGlass = _renderer.RenderLiquidGlassBackdrop(
                    Bounds, 0, 0, Width, Height,
                    MathF.Max(8.0f, _state.Settings.GlassBlurRadius),
                    _state.Settings.Theme,
                    notchR, FlarePad,
                    // Recapturing the screen mid-magnification drops frames: hold it while hovered.
                    reuseWithoutCaptureMs: _mouseX >= 0 ? 2000.0f : 250.0f,
                    minRefreshIntervalMs: 180.0f);
            }
            if (!drewGlass)
            {
                Color solidFill = _state.Settings.Theme == SurfaceTheme.CandyGlass
                    ? Color.FromArgb(240, 34, 18, 36)
                    : (theme.IsGlass ? Color.FromArgb(236, 14, 15, 20) : theme.Fill);
                using var fillBrush = new SolidBrush(solidFill);
                g.FillPath(fillBrush, path);
            }
            else if (!theme.IsLight)
            {
                // Adaptive Apple-style Liquid Glass legibility scrim over dark & bright/white windows
                _renderer.ApplyAdaptiveGlassLegibilityScrim(
                    new RectangleF(0, 0, Width, Height), 1.0f, _state.Settings.Theme, minAlpha: 96, maxAlpha: 188);
            }
            Color tbInk = theme.IsLight ? theme.TextPrimary : Color.FromArgb(255, 246, 246, 250);
            Color tbMuted = theme.IsLight ? theme.TextMuted : Color.FromArgb(210, 214, 218, 228);

            // Only the icons move on hover: text and hairlines snap to whole pixels, so lifting
            // the whole bar by a couple of pixels made them hop.
            bool dockHovered = _mouseX >= barRect.X && _mouseX <= barRect.Right && _mouseY >= 0 && _mouseY <= Height;
            float cy = barRect.Y + barRect.Height * 0.5f;
            float cursor = FlarePad + 12.0f;

            // Start button
            var startBtn = new RectangleF(cursor, cy - 20, 40, 40);
            _hoverZones.Add((startBtn, "Start", null));
            float startHover = Animate("tb-start", _renderer.IsHovered(startBtn, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (startHover > 0.01f)
                _renderer.FillRoundedRect(startBtn, 10, Color.FromArgb((int)(40 * startHover), 255, 255, 255));
            _renderer.DrawLucideIcon("layout-grid", startBtn.X + 20, cy, 19, theme.TextPrimary);
            _renderer.AddHitRegion("tb-start", startBtn, OpenStartMenu);
            cursor += 40 + 8;

            // Pinned + running apps with macOS Dock-style smooth neighbor magnification & lift (no flat gray box)
            for (int i = 0; i < dockApps.Count; ++i)
            {
                TaskbarApp app = dockApps[i];
                var slot = new RectangleF(cursor, cy - 21, 42, 42);
                _dragZones.Add((slot, app, false));
                float iconCenterX = slot.X + slot.Width * 0.5f;
                float dist = dockHovered ? MathF.Abs(_mouseX - iconCenterX) : 999.0f;
                float proximity = dockHovered ? MathF.Exp(-(dist * dist) / (2.0f * 44.0f * 44.0f)) : 0.0f;
                float hover = Animate($"dock-{i}", proximity);
                float mag = (_state.Settings.TaskbarDockMagnification ? 8.5f : 3.5f) * hover;
                float liftY = mag * 0.65f;

                Bitmap icon = AppIcons.ForPinnedShortcut(app.LaunchPath, app.Window);
                if (icon != null)
                {
                    float side = 27.0f + mag * 1.15f;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    PixelOffsetMode offset = g.PixelOffsetMode;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality; // sub-pixel size and position while scaling
                    g.DrawImage(icon, slot.X + (slot.Width - side) * 0.5f, slot.Y + (slot.Height - side) * 0.5f - liftY - 1.0f, side, side);
                    g.PixelOffsetMode = offset;
                }
                else
                {
                    _renderer.FillCircle(slot.X + 21, slot.Y + 20 - liftY, 9.0f + mag * 0.35f,
                        Color.FromArgb(160, 215, 218, 226));
                }

                if (app.Running)
                {
                    float pillW = app.IsActive ? 14.0f : 5.0f;
                    Color indCol = app.IsActive ? tbInk : Color.FromArgb(200, tbInk.R, tbInk.G, tbInk.B);
                    bool several = app.Windows.Count > 1; // a trailing dot marks a stack of windows
                    float pillX = slot.X + (slot.Width - pillW) * 0.5f - (several ? 3.5f : 0.0f);
                    _renderer.FillRoundedRect(new RectangleF(pillX, slot.Bottom - 3.0f, pillW, 2.8f), 1.4f, indCol);
                    if (several)
                        _renderer.FillRoundedRect(new RectangleF(pillX + pillW + 3.0f, slot.Bottom - 3.0f, 4.0f, 2.8f), 1.4f, Color.FromArgb(130, indCol));
                }

                if (app.UnreadCount > 0)
                {
                    string badge = app.UnreadCount > 9 ? "9+" : app.UnreadCount.ToString();
                    var bRect = new RectangleF(slot.Right - 15, slot.Top + 1, 15, 15);
                    _renderer.FillRoundedRect(bRect, 7.5f, Color.FromArgb(255, 255, 69, 58));
                    _renderer.DrawTextStr(badge, bRect, 8.2f, true, Color.White, mono: true, hAlign: StringAlignment.Center);
                }

                TaskbarApp captured = app;
                _hoverZones.Add((slot, string.IsNullOrWhiteSpace(app.Label) ? "App" : app.Label, app));
                string zoneLabel = _hoverZones[^1].Label;
                _renderer.AddHitRegion($"tb-p-{i}", slot, () =>
                {
                    // Like Windows: a stack of windows asks which one.
                    if (captured.Windows.Count > 1) ShowHoverPopup((slot, zoneLabel, captured));
                    else TaskbarApps.Activate(captured);
                });
                cursor += 46;
            }

            // Inline mini music widget (album art + play/pause glyph)
            if (_state.Media.HasSession)
            {
                var mediaZone = new RectangleF(cursor, cy - 17, 58, 34);
                float medHover = Animate("tb-media", _renderer.IsHovered(mediaZone, _mouseX, _mouseY) ? 1.0f : 0.0f);
                if (medHover > 0.01f)
                    _renderer.FillRoundedRect(mediaZone, 9, Color.FromArgb((int)(36 * medHover), 255, 255, 255));
                var artRect = new RectangleF(cursor + 3, cy - 14, 28, 28);
                if (_state.Media.AlbumArt != null)
                {
                    using var artClip = _renderer.CreateIslandOrNotchPath(artRect.X, artRect.Y, artRect.Width, artRect.Height, 7, 0, EdgePlacement.TopCenter);
                    Region prevArt = g.Clip;
                    g.SetClip(artClip, CombineMode.Intersect);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    try { g.DrawImage(_state.Media.AlbumArt, artRect); } catch { }
                    g.Clip = prevArt;
                }
                else
                {
                    _renderer.FillRoundedRect(artRect, 7, _state.Media.DominantColor);
                }
                var ppBtn = new RectangleF(cursor + 34, cy - 12, 22, 24);
                _renderer.DrawLucideIcon(_state.Media.IsPlaying ? "pause" : "play", ppBtn.X + 11, cy, 13.5f, theme.TextPrimary);
                string songLabel = string.IsNullOrWhiteSpace(_state.Media.Artist)
                    ? _state.Media.Title
                    : $"{_state.Media.Title} \u2013 {_state.Media.Artist}";
                _hoverZones.Add((mediaZone, string.IsNullOrWhiteSpace(songLabel) ? "Now Playing" : songLabel, null));
                _renderer.AddHitRegion("tb-media-toggle", mediaZone, () =>
                {
                    WindowsSystemHooks.MediaTogglePlayPause(_state);
                    RenderNow();
                });
                cursor += 62;
            }

            // Divider
            cursor += 8;
            _renderer.DrawLine(cursor, cy - 12, cursor, cy + 12, Color.FromArgb(40, 255, 255, 255), 1.0f);
            cursor += 1 + 8;

            // Overflow chevron (hidden icons), then the icons the user keeps on the bar
            var chevron = new RectangleF(cursor, cy - 12, 22, 24);
            _chevron = chevron;
            bool trayOpen = _trayFlyout is { Visible: true };
            float chevHov = Animate("tb-chev", trayOpen || _renderer.IsHovered(chevron, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (chevHov > 0.01f) _renderer.FillRoundedRect(chevron, 7, Color.FromArgb((int)(34 * chevHov), 255, 255, 255));
            if (!trayOpen) _hoverZones.Add((chevron, "Show hidden icons", null));
            float tip0 = cy + (trayOpen ? 2.5f : -2.5f), arm = cy + (trayOpen ? -2.5f : 2.5f);
            _renderer.DrawLine(chevron.X + 6.5f, arm, chevron.X + 11, tip0, theme.TextPrimary, 1.6f);
            _renderer.DrawLine(chevron.X + 11, tip0, chevron.X + 15.5f, arm, theme.TextPrimary, 1.6f);
            _renderer.AddHitRegion("tb-overflow", chevron, ToggleTrayOverflow);
            cursor += 24;

            for (int i = 0; i < trayCount; ++i)
            {
                TrayIcon icon = tray[i];
                var zone = new RectangleF(cursor, cy - 13, 26, 26);
                float iconHover = Animate($"tray-{i}", _renderer.IsHovered(zone, _mouseX, _mouseY) ? 1.0f : 0.0f);
                if (iconHover > 0.01f) _renderer.FillRoundedRect(zone, 7, Color.FromArgb((int)(34 * iconHover), 255, 255, 255));
                TrayIcons.Draw(g, icon, new RectangleF(zone.X + 4.5f, zone.Y + 4.5f, 17, 17));
                _trayZones.Add((zone, icon));
                string tip = icon.Tip.Split('\n')[0].Trim();
                if (tip.Length > 0) _hoverZones.Add((zone, tip, null));
                cursor += 26;
            }

            // Status cluster: Wi-Fi / Ethernet, volume, battery -> Native Windows Quick Settings (Win+A)
            RefreshNetworkState();
            var quickCluster = new RectangleF(cursor, cy - 16, 74, 32);
            _hoverZones.Add((quickCluster, "Quick Settings (Wi-Fi, Volume, Battery)", null));
            float qsHover = Animate("tb-qs", _renderer.IsHovered(quickCluster, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (qsHover > 0.01f) _renderer.FillRoundedRect(quickCluster, 9, Color.FromArgb((int)(36 * qsHover), 255, 255, 255));

            var wifi = new RectangleF(cursor + 2, cy - 10, 20, 20);
            DrawNetworkIcon(wifi, theme.TextPrimary);
            _renderer.AddHitRegion("tb-network", wifi, OpenQuickSettings);
            cursor += 24;

            var volume = new RectangleF(cursor + 2, cy - 10, 20, 20);
            DrawVolumeIcon(volume, theme.TextPrimary, _state.MasterOutputMuted ? 0 : _state.MasterVolume);
            _renderer.AddHitRegion("tb-volume", volume, OpenQuickSettings);
            cursor += 24;

            if (_state.Telemetry.HasBattery)
            {
                var battery = new RectangleF(cursor + 2, cy - 8, 22, 16);
                DrawBatteryIcon(battery, theme.TextPrimary, _state.Telemetry.BatteryPercent,
                    System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online);
                _renderer.AddHitRegion("tb-battery", battery, OpenQuickSettings);
            }
            cursor += 26;

            // Clock: two stacked lines -> click opens Native Notification Center & Calendar (Win+N)
            cursor += 10;
            DateTime now = DateTime.Now;
            var clockZone = new RectangleF(cursor, cy - 19, 98, 38);
            _hoverZones.Add((clockZone, now.ToString("dddd, MMMM d, yyyy"), null));
            float clkHover = Animate("tb-clock", _renderer.IsHovered(clockZone, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (clkHover > 0.01f) _renderer.FillRoundedRect(clockZone, 9, Color.FromArgb((int)(36 * clkHover), 255, 255, 255));
            string timeText = _state.Settings.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
            _renderer.DrawTextStr(timeText, new RectangleF(cursor, cy - 18, 94, 19), 12.2f, true, tbInk, mono: false, hAlign: StringAlignment.Far);
            _renderer.DrawTextStr(now.ToString("M/d/yyyy"), new RectangleF(cursor, cy + 2, 94, 16), 10.0f, false, tbMuted, mono: false, hAlign: StringAlignment.Far);
            _renderer.AddHitRegion("tb-clock", clockZone, OpenNotificationCenter);
            cursor += 98;

            cursor += 8;
            _renderer.DrawLine(cursor, cy - 12, cursor, cy + 12, Color.FromArgb(40, 255, 255, 255), 1.0f);
            cursor += 1 + 8;

            var bell = new RectangleF(cursor, cy - 17, 34, 34);
            _hoverZones.Add((bell, "Notifications & Calendar", null));
            float bellHover = Animate("tb-bell", _renderer.IsHovered(bell, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (bellHover > 0.01f) _renderer.FillRoundedRect(bell, 9, Color.FromArgb((int)(38 * bellHover), 255, 255, 255));
            _renderer.DrawLucideIcon("bell", bell.X + 17, cy, 16.5f, theme.TextPrimary);
            if (_state.Notifications.Count > 0)
                _renderer.FillCircle(bell.Right - 7, bell.Y + 6, 3.5f, Color.FromArgb(255, 255, 69, 58));
            _renderer.AddHitRegion("tb-bell", bell, OpenNotificationCenter);
            cursor += 34;

            // Show Desktop edge strip (click or drag-over reveals desktop)
            var showDesk = new RectangleF(cursor, cy - 15, 12, 30);
            _hoverZones.Add((showDesk, "Show desktop", null));
            _dragZones.Add((showDesk, null, true));
            _renderer.DrawLine(showDesk.X + 5, cy - 8, showDesk.X + 5, cy + 8, Color.FromArgb(46, 255, 255, 255), 1.2f);
            _renderer.AddHitRegion("tb-showdesktop", showDesk, TriggerShowDesktop);

            g.Clip = prev;
            // Crisp 1.25px specular gradient rim shine tracing the top edge, rounded corners, and concave outer shoulders
            Color rimTop = theme.IsLight ? Color.FromArgb(62, 12, 12, 14) : Color.FromArgb(drewGlass ? 92 : 68, 255, 255, 255);
            Color rimBot = theme.IsLight ? Color.FromArgb(18, 12, 12, 14) : Color.FromArgb(14, theme.Edge.R, theme.Edge.G, theme.Edge.B);
            using (var rimGrad = new LinearGradientBrush(new RectangleF(0, barRect.Y, Width, barRect.Height), rimTop, rimBot, 90.0f))
            using (var pen = new Pen(rimGrad, 1.25f))
            {
                g.DrawPath(pen, path);
            }
            _renderer.EndLayeredFrame(Handle, Location, 254);
        }

        private void OpenStartMenu()
        {
            // Trigger the real native Windows Start Menu via VK_LWIN.
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // VK_LWIN down
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // VK_LWIN up
            }
            catch { }
        }

        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static void OpenQuickSettings()
        {
            // Native Windows 11 Quick Settings flyout (Wi-Fi, Bluetooth, Volume, Brightness, Battery)
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
                Win32Layered.keybd_event(0x41, 0, 0, UIntPtr.Zero); // A down
                Win32Layered.keybd_event(0x41, 0, 2, UIntPtr.Zero); // A up
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up
            }
            catch { }
        }

        private static void OpenNotificationCenter()
        {
            // Native Windows 11 Notification Center & Calendar (Win + N)
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
                Win32Layered.keybd_event(0x4E, 0, 0, UIntPtr.Zero); // N down
                Win32Layered.keybd_event(0x4E, 0, 2, UIntPtr.Zero); // N up
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up
            }
            catch { }
        }

        private static void OpenUri(string uri)
        {
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
            catch { }
        }

        private static void RefreshNetworkState()
        {
            if (Environment.TickCount64 - _netCheckMs < 5000) return;
            _netCheckMs = Environment.TickCount64;
            try
            {
                _netAvailable = NetworkInterface.GetIsNetworkAvailable();
                _netWired = false;
                _netWireless = false;
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) _netWireless = true;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                             ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) _netWired = true;
                }
            }
            catch { }
        }

        private void DrawNetworkIcon(RectangleF r, Color color)
        {
            if (_netWireless)
            {
                Graphics g = _renderer.G;
                using var pen = new Pen(color, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                float cx = r.X + r.Width * 0.5f;
                float bottom = r.Bottom - 3;
                for (int i = 2; i >= 0; --i)
                {
                    float radius = 3.4f + i * 4.4f;
                    g.DrawArc(pen, cx - radius, bottom - radius, radius * 2, radius * 2, 225, 90);
                }
                _renderer.FillCircle(cx, bottom, 1.7f, color);
            }
            else
            {
                // Ethernet: a plug with a cable stub.
                _renderer.DrawRoundedRect(new RectangleF(r.X + 2, r.Y + 4, 14, 10), 2.5f, color, 1.4f);
                _renderer.DrawLine(r.X + 5, r.Y + 4, r.X + 5, r.Y + 1, color, 1.4f);
                _renderer.DrawLine(r.X + 13, r.Y + 4, r.X + 13, r.Y + 1, color, 1.4f);
            }
        }

        private void DrawVolumeIcon(RectangleF r, Color color, float volumePercent)
        {
            Graphics g = _renderer.G;
            using var brush = new SolidBrush(color);
            float cy = r.Y + r.Height * 0.5f;
            g.FillPolygon(brush, new[]
            {
                new PointF(r.X + 2, cy - 3),
                new PointF(r.X + 6, cy - 3),
                new PointF(r.X + 10, cy - 7),
                new PointF(r.X + 10, cy + 7),
                new PointF(r.X + 6, cy + 3),
                new PointF(r.X + 2, cy + 3)
            });
            if (volumePercent > 0)
            {
                using var pen = new Pen(color, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(pen, r.X + 6, cy - 5, 8, 10, -55, 110);
                if (volumePercent > 60) g.DrawArc(pen, r.X + 6, cy - 8, 13, 16, -50, 100);
            }
            else
            {
                _renderer.DrawLine(r.X + 12, cy - 4, r.X + 17, cy + 4, Color.FromArgb(255, 255, 105, 97), 1.5f);
                _renderer.DrawLine(r.X + 17, cy - 4, r.X + 12, cy + 4, Color.FromArgb(255, 255, 105, 97), 1.5f);
            }
        }

        private void DrawBatteryIcon(RectangleF r, Color color, int percent, bool charging)
        {
            _renderer.DrawRoundedRect(r, 3.0f, color, 1.2f);
            _renderer.FillRoundedRect(new RectangleF(r.Right, r.Y + 4, 2, r.Height - 8), 1.0f, color);
            float fillWidth = Math.Max(0, (r.Width - 4) * Math.Clamp(percent, 0, 100) / 100.0f);
            if (fillWidth > 1)
                _renderer.FillRoundedRect(new RectangleF(r.X + 2, r.Y + 2, fillWidth, r.Height - 4), 2.0f,
                    charging ? Color.FromArgb(255, 120, 220, 150) : color);
            if (charging)
                _renderer.DrawTextStr("\u26A1", new RectangleF(r.X - 2, r.Y - 8, r.Width + 4, 10), 7.0f, false, color, hAlign: StringAlignment.Center);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X;
            _mouseY = e.Y;
            _paintPending = true;
            TrayMove(this);
            if (_trayDragging) return;
            UpdateHoverPopup(e.X, e.Y);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _mouseX = -1000;
            _mouseY = -1000;
            _paintPending = true;
            ScheduleHideHoverPopup();
        }

        private void UpdateHoverPopup(float mx, float my)
        {
            foreach (var z in _hoverZones)
            {
                if (!z.Rect.Contains(mx, my)) continue;
                string key = z.App != null
                    ? $"app:{z.App.Label}:{(z.App.Windows.Count > 0 ? z.App.Windows[0].Hwnd : IntPtr.Zero)}"
                    : $"lbl:{z.Label}";
                if (key == _lastHoverKey && (_previewTimer.Enabled || _hoverPopup is { Visible: true })) return;
                _lastHoverKey = key;

                // Previews wait for the pointer to settle; once one is open, they follow it.
                _previewTimer.Stop();
                if (z.App != null && _hoverPopup is not { Visible: true })
                {
                    _previewZone = z;
                    _previewTimer.Start();
                }
                else ShowHoverPopup(z);
                return;
            }
            ScheduleHideHoverPopup();
        }

        private void ShowHoverPopup((RectangleF Rect, string Label, TaskbarApp App) z)
        {
            _hoverPopup ??= new TaskbarHoverPopupForm(_state);
            int anchorScreenX = Left + (int)(z.Rect.X + z.Rect.Width * 0.5f);
            int anchorScreenTop = Top - 6;
            bool showWindows = z.App is { Running: true } &&
                               (_state.Settings.TaskbarLiveHoverPreviews || z.App.Windows.Count > 1);
            var anchor = Rectangle.Round(z.Rect);
            anchor.Offset(Left, Top);
            _hoverPopup.ShowFor(z.Label, showWindows ? z.App : null, anchorScreenX, anchorScreenTop, anchor);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            _previewTimer.Stop();
        }

        private void ScheduleHideHoverPopup()
        {
            // The popup closes itself once the pointer has left both it and its icon.
            _previewTimer.Stop();
            _lastHoverKey = "";
        }

        private static void TriggerShowDesktop()
        {
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
                Win32Layered.keybd_event(0x44, 0, 0, UIntPtr.Zero); // D down
                Win32Layered.keybd_event(0x44, 0, 2, UIntPtr.Zero); // D up
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up
            }
            catch { }
        }

        protected override void OnDragOver(DragEventArgs drgevent)
        {
            base.OnDragOver(drgevent);
            drgevent.Effect = DragDropEffects.Move;
            Point client = PointToClient(new Point(drgevent.X, drgevent.Y));
            foreach (var z in _dragZones)
            {
                if (!z.Rect.Contains(client.X, client.Y)) continue;
                if (z.IsShowDesktop)
                {
                    if (!_dragHoverShowDesktop)
                    {
                        _dragHoverShowDesktop = true;
                        _dragHoverApp = null;
                        _dragHoverTimer.Stop();
                        _dragHoverTimer.Start();
                    }
                    return;
                }
                if (z.App != null && !ReferenceEquals(_dragHoverApp, z.App))
                {
                    _dragHoverApp = z.App;
                    _dragHoverShowDesktop = false;
                    _dragHoverTimer.Stop();
                    _dragHoverTimer.Start();
                }
                return;
            }
            _dragHoverTimer.Stop();
            _dragHoverApp = null;
            _dragHoverShowDesktop = false;
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            _dragHoverTimer.Stop();
            _dragHoverApp = null;
            _dragHoverShowDesktop = false;
        }

        protected override void OnDragDrop(DragEventArgs drgevent)
        {
            base.OnDragDrop(drgevent);
            _dragHoverTimer.Stop();
            _dragHoverApp = null;
            _dragHoverShowDesktop = false;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_hoverPopup != null && _hoverPopup.Visible) _hoverPopup.Hide();

            // Tray icons act on release (or start a drag), like in Explorer.
            foreach (var z in _trayZones)
            {
                if (!z.Rect.Contains(e.X, e.Y)) continue;
                TrayDown(z.Icon, e.Clicks > 1);
                return;
            }

            if (e.Button == MouseButtons.Right)
            {
                ShowContextMenuAt(e.X, e.Y);
                return;
            }
            _renderer.DispatchClick(e.X, e.Y);
            RenderNow();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            TrayUp(this, e.Button);
        }

        private void ShowContextMenuAt(int x, int y)
        {
            TaskbarApp hitApp = null;
            foreach (var z in _hoverZones)
            {
                if (z.App != null && z.Rect.Contains(x, y))
                {
                    hitApp = z.App;
                    break;
                }
            }

            var menu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                BackColor = Color.FromArgb(255, 20, 20, 22),
                ForeColor = Color.FromArgb(255, 240, 240, 244),
                Font = UiFonts.Get(9.5f, false),
                Renderer = new DarkTaskbarMenuRenderer()
            };

            if (hitApp != null)
            {
                string title = string.IsNullOrWhiteSpace(hitApp.Label) ? "Application" : hitApp.Label;
                var hdr = new ToolStripMenuItem(title)
                {
                    Enabled = false,
                    Font = UiFonts.Get(9.5f, true)
                };
                menu.Items.Add(hdr);
                menu.Items.Add(new ToolStripSeparator());

                var openItem = new ToolStripMenuItem(hitApp.Running ? "Bring to front" : "Open");
                openItem.Click += (_, _) => TaskbarApps.Activate(hitApp);
                menu.Items.Add(openItem);

                if (!string.IsNullOrWhiteSpace(hitApp.LaunchPath))
                {
                    var newWin = new ToolStripMenuItem("New window");
                    newWin.Click += (_, _) =>
                    {
                        try { Process.Start(new ProcessStartInfo(hitApp.LaunchPath) { UseShellExecute = true }); } catch { }
                    };
                    menu.Items.Add(newWin);
                }

                if (hitApp.Running && hitApp.Window != IntPtr.Zero)
                {
                    menu.Items.Add(new ToolStripSeparator());
                    var closeItem = new ToolStripMenuItem(hitApp.Windows.Count > 1 ? "Close all windows" : "Close window");
                    closeItem.Click += (_, _) =>
                    {
                        foreach (var w in hitApp.Windows) PostMessageW(w.Hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                    };
                    menu.Items.Add(closeItem);

                    var endTask = new ToolStripMenuItem("End task");
                    endTask.ForeColor = Color.FromArgb(255, 255, 96, 92);
                    endTask.Click += (_, _) =>
                    {
                        try
                        {
                            Win32Layered.GetWindowThreadProcessId(hitApp.Window, out uint pid);
                            if (pid > 0 && pid != (uint)Environment.ProcessId)
                            {
                                using var p = Process.GetProcessById((int)pid);
                                p.Kill(entireProcessTree: true);
                            }
                        }
                        catch { }
                    };
                    menu.Items.Add(endTask);
                }
            }
            else
            {
                var tbSettings = new ToolStripMenuItem("Taskbar settings");
                tbSettings.Click += (_, _) =>
                {
                    _state.ActiveSettingsCat = SettingsCategory.Taskbar;
                    try { Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true }); } catch { }
                };
                menu.Items.Add(tbSettings);

                var taskMgr = new ToolStripMenuItem("Task Manager");
                taskMgr.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
                };
                menu.Items.Add(taskMgr);

                var quickSettings = new ToolStripMenuItem("Quick Settings");
                quickSettings.Click += (_, _) => OpenQuickSettings();
                menu.Items.Add(quickSettings);

                menu.Items.Add(new ToolStripSeparator());
                var showDesk = new ToolStripMenuItem("Show desktop");
                showDesk.Click += (_, _) => TriggerShowDesktop();
                menu.Items.Add(showDesk);
            }

            menu.Closed += (_, _) => BeginInvoke(new Action(() => menu.Dispose()));
            menu.Show(this, new Point(x, Math.Max(0, y - 4)), ToolStripDropDownDirection.AboveRight);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SyncAppBarReservation(false);
                _animTimer.Dispose();
                SetHighResolutionTimer(false);
                _previewTimer.Dispose();
                _visibilityTimer.Dispose();
                _dragHoverTimer.Dispose();
                _hoverPopup?.Dispose();
                _trayFlyout?.Dispose();
                _startMenu?.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class DarkTaskbarMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkTaskbarMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var r = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected && e.Item.Enabled)
            {
                using var br = new SolidBrush(Color.FromArgb(255, 42, 42, 46));
                e.Graphics.FillRectangle(br, r);
            }
        }

        private sealed class DarkColorTable : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Color.FromArgb(255, 20, 20, 22);
            public override Color MenuBorder => Color.FromArgb(255, 48, 48, 54);
            public override Color SeparatorDark => Color.FromArgb(255, 44, 44, 48);
            public override Color SeparatorLight => Color.FromArgb(255, 44, 44, 48);
        }
    }

    // ========================================================================
    // Floating Taskbar Tooltip & Window Preview Cards (hover above icon): one
    // card per window of the app, like the Windows 11 taskbar.
    // ========================================================================
    public sealed class TaskbarHoverPopupForm : Form
    {
        private const int CardMaxW = 212, CardMinW = 96, PanelH = 150, Pad = 4;

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _watch = new() { Interval = 60 };
        private readonly List<(IntPtr Hwnd, string Title)> _windows = new();
        private readonly List<IntPtr> _thumbs = new(); // DWM thumbnail handles
        private string _label = "";
        private TaskbarApp _app;
        private Rectangle _anchor;
        private float _cardW;
        private int _hover = -1;
        private bool _hoverClose;
        private long _awayMs;

        // DWM draws the live previews itself (minimized windows included), at no capture cost.
        [StructLayout(LayoutKind.Sequential)]
        private struct ThumbProps
        {
            public uint Flags;
            public Win32Layered.RECT Destination, Source;
            public byte Opacity;
            public int Visible, ClientAreaOnly;
        }

        [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
        [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
        [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out Size size);
        [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbProps properties);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        public TaskbarHoverPopupForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 1, 1);
            _watch.Tick += (_, _) => Watch();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; // LAYERED | TOOLWINDOW | NOACTIVATE
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void ShowFor(string label, TaskbarApp previewApp, int anchorCenterX, int anchorBottomY, Rectangle anchor)
        {
            _label = label ?? "";
            _app = previewApp;
            _anchor = anchor;
            _hover = -1;
            _awayMs = 0;
            _windows.Clear();
            if (_app != null) _windows.AddRange(_app.Windows);
            Place(anchorCenterX, anchorBottomY);
            if (!Visible) Show();
            RenderNow();
            AttachThumbnails();
            _watch.Start();
        }

        private void Place(int anchorCenterX, int anchorBottomY)
        {
            Rectangle mon = Screen.FromPoint(new Point(anchorCenterX, anchorBottomY)).Bounds;
            int w, h;
            if (_windows.Count > 0)
            {
                // ponytail: cards shrink to fit; windows past the narrowest width are left off.
                int room = mon.Width - 16 - Pad * 2;
                int shown = Math.Min(_windows.Count, Math.Max(1, room / CardMinW));
                if (_windows.Count > shown) _windows.RemoveRange(shown, _windows.Count - shown);
                _cardW = Math.Min(CardMaxW, room / (float)shown);
                w = (int)(_cardW * shown) + Pad * 2;
                h = PanelH;
            }
            else
            {
                w = Math.Clamp(_label.Length * 7 + 26, 64, 280);
                h = 30;
            }
            int x = Math.Clamp(anchorCenterX - w / 2, mon.Left + 8, Math.Max(mon.Left + 8, mon.Right - w - 8));
            int y = Math.Max(mon.Top + 8, anchorBottomY - h);
            Bounds = new Rectangle(x, y, w, h);
        }

        private void DetachThumbnails()
        {
            foreach (IntPtr thumb in _thumbs)
                if (thumb != IntPtr.Zero) DwmUnregisterThumbnail(thumb);
            _thumbs.Clear();
        }

        private void AttachThumbnails()
        {
            DetachThumbnails();
            if (!_state.Settings.TaskbarLiveHoverPreviews) return;
            for (int i = 0; i < _windows.Count; ++i)
            {
                if (DwmRegisterThumbnail(Handle, _windows[i].Hwnd, out IntPtr thumb) != 0) continue;
                _thumbs.Add(thumb);
                if (DwmQueryThumbnailSourceSize(thumb, out Size source) != 0 || source.Width <= 0 || source.Height <= 0) continue;
                RectangleF box = ThumbRect(i);
                float scale = Math.Min(box.Width / source.Width, box.Height / source.Height);
                int w = (int)(source.Width * scale), h = (int)(source.Height * scale);
                int x = (int)(box.X + (box.Width - w) * 0.5f), y = (int)(box.Y + (box.Height - h) * 0.5f);
                var props = new ThumbProps
                {
                    Flags = 0x01 | 0x04 | 0x08, // destination rect, opacity, visible
                    Destination = new Win32Layered.RECT { left = x, top = y, right = x + w, bottom = y + h },
                    Opacity = 255,
                    Visible = 1
                };
                DwmUpdateThumbnailProperties(thumb, ref props);
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) DetachThumbnails();
        }

        private RectangleF CardRect(int i) => new(Pad + i * _cardW, Pad, _cardW, Height - Pad * 2);

        private RectangleF ThumbRect(int i)
        {
            RectangleF card = CardRect(i);
            return new RectangleF(card.X + 6, card.Y + 27, card.Width - 12, card.Height - 33);
        }

        private RectangleF CloseRect(int i)
        {
            RectangleF card = CardRect(i);
            return new RectangleF(card.Right - 24, card.Y + 4, 18, 18);
        }

        private void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            var box = new RectangleF(1, 1, Width - 2, Height - 2);
            float r = _app != null ? 14.0f : 10.0f;
            _renderer.FillRoundedRect(box, r, Color.FromArgb(242, 16, 16, 18));
            _renderer.DrawRoundedRect(box, r, Color.FromArgb(56, 255, 255, 255), 1.0f);

            if (_app == null)
                _renderer.DrawTextStr(_label, new RectangleF(8, 5, Width - 16, Height - 10), 9.0f, false, Color.FromArgb(255, 242, 242, 246), hAlign: StringAlignment.Center);

            Graphics g = _renderer.G;
            for (int i = 0; i < _windows.Count; ++i)
            {
                var (hwnd, title) = _windows[i];
                RectangleF card = CardRect(i);
                bool hovered = i == _hover;
                if (hovered) _renderer.FillRoundedRect(card, 10, Color.FromArgb(30, 255, 255, 255));

                Bitmap appIcon = AppIcons.ForPinnedShortcut(_app.LaunchPath, hwnd);
                float titleX = card.X + 8;
                if (appIcon != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(appIcon, titleX, card.Y + 6, 15, 15);
                    titleX += 20;
                }
                float titleRight = card.Right - (hovered ? 28 : 8);
                _renderer.DrawTextStr(title, new RectangleF(titleX, card.Y + 5, Math.Max(1, titleRight - titleX), 18), 9.2f, true, Color.FromArgb(255, 242, 242, 246));
                if (hovered)
                {
                    RectangleF close = CloseRect(i);
                    _renderer.FillRoundedRect(close, 5, _hoverClose ? Color.FromArgb(255, 196, 43, 28) : Color.FromArgb(32, 255, 255, 255));
                    _renderer.DrawTextStr("\u00D7", close, 11.0f, true, Color.White, hAlign: StringAlignment.Center);
                }

                // Backdrop for the live preview DWM draws on top; the icon shows if there is none.
                RectangleF thumbRect = ThumbRect(i);
                _renderer.FillRoundedRect(thumbRect, 8, Color.FromArgb(255, 26, 26, 30));
                if (appIcon != null)
                    g.DrawImage(appIcon, thumbRect.X + (thumbRect.Width - 32) * 0.5f, thumbRect.Y + (thumbRect.Height - 32) * 0.5f, 32, 32);
            }

            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        private void Watch()
        {
            if (!Visible) { _watch.Stop(); return; }
            // Stretch down over the gap so the pointer can travel from the icon to the cards.
            Rectangle bridge = Rectangle.FromLTRB(_anchor.Left, Bounds.Bottom - 1, _anchor.Right, _anchor.Bottom);
            Point p = Cursor.Position;
            if (Bounds.Contains(p) || _anchor.Contains(p) || bridge.Contains(p)) { _awayMs = 0; return; }
            if (_awayMs == 0) _awayMs = Environment.TickCount64;
            else if (Environment.TickCount64 - _awayMs > 250) Hide();
        }

        private void HitTest(Point p, out int card, out bool close)
        {
            card = -1;
            for (int i = 0; i < _windows.Count; ++i)
                if (CardRect(i).Contains(p)) card = i;
            close = card >= 0 && CloseRect(card).Contains(p);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            HitTest(e.Location, out int card, out bool close);
            if (card == _hover && close == _hoverClose) return;
            _hover = card;
            _hoverClose = close;
            RenderNow();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover < 0) return;
            _hover = -1;
            if (Visible) RenderNow();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            HitTest(e.Location, out int card, out bool close);
            if (card < 0) { Hide(); return; }
            IntPtr hwnd = _windows[card].Hwnd;
            if (close || e.Button == MouseButtons.Middle)
            {
                PostMessageW(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                _windows.RemoveAt(card);
                _hover = -1;
                if (_windows.Count == 0) { Hide(); return; }
                Place(Left + Width / 2, Bottom);
                RenderNow();
                AttachThumbnails();
                return;
            }
            TaskbarApps.Focus(hwnd);
            Hide();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DetachThumbnails();
                _watch.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Start panel, anchored above the notch so no window is pushed around.
    // ========================================================================
    public sealed class StartMenuForm : Form
    {
        private const float PanelW = 680.0f;
        private const float PanelH = 520.0f;

        private sealed class StartAppEntry
        {
            public string Name = "";
            public string LaunchPath = "";
            public TaskbarApp RunningApp;
            public bool IsPinnedOrRunning;
            public Color Accent = Color.FromArgb(255, 10, 132, 255);
        }

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
        private readonly Dictionary<string, float> _hover = new();
        private readonly Dictionary<string, float> _hoverTarget = new();
        private readonly List<StartAppEntry> _allApps = new();
        private readonly List<StartAppEntry> _filtered = new();
        private string _searchQuery = "";
        private float _scrollY = 0.0f;
        private long _openedMs;
        private long _lastMs;
        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;

        public StartMenuForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, (int)PanelW, (int)PanelH);

            LoadAllInstalledApps();
            ApplyFilter();
            _openedMs = Environment.TickCount64;
            _timer.Tick += (_, _) => Step();
            _timer.Start();
            Shown += (_, _) => RenderNow();
        }

        private void LoadAllInstalledApps()
        {
            _allApps.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Pinned & running taskbar apps first
            TaskbarApps.Refresh();
            foreach (var app in TaskbarApps.All(24))
            {
                if (string.IsNullOrWhiteSpace(app.Label)) continue;
                if (seen.Add(app.Label))
                {
                    _allApps.Add(new StartAppEntry
                    {
                        Name = app.Label,
                        LaunchPath = app.LaunchPath ?? "",
                        RunningApp = app,
                        IsPinnedOrRunning = true,
                        Accent = app.Accent
                    });
                }
            }

            // 2. Every installed application shortcut from Windows Start Menu (All Users + Current User)
            var installed = new List<StartAppEntry>();
            string[] roots =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
            };
            Color[] palette =
            {
                Color.FromArgb(255, 10, 132, 255), Color.FromArgb(255, 48, 209, 88),
                Color.FromArgb(255, 255, 159, 10), Color.FromArgb(255, 191, 90, 242),
                Color.FromArgb(255, 255, 69, 58),  Color.FromArgb(255, 100, 210, 255)
            };

            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        string lower = name.ToLowerInvariant();
                        if (lower.Contains("uninstall") || lower.Contains("readme") || lower.Contains("help") ||
                            lower.Contains("license") || lower.Contains("website") || lower.Contains("manual"))
                            continue;
                        if (!seen.Add(name)) continue;
                        installed.Add(new StartAppEntry
                        {
                            Name = name,
                            LaunchPath = lnk,
                            IsPinnedOrRunning = false,
                            Accent = palette[Math.Abs(name.GetHashCode()) % palette.Length]
                        });
                    }
                }
                catch { }
            }

            installed.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            _allApps.AddRange(installed);
        }

        private void ApplyFilter()
        {
            _filtered.Clear();
            string q = _searchQuery.Trim();
            foreach (var app in _allApps)
            {
                if (string.IsNullOrEmpty(q) || app.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    _filtered.Add(app);
            }
            _scrollY = 0.0f;
        }

        public void ShowAt(Point location)
        {
            Rectangle wa = Screen.FromPoint(location).WorkingArea;
            int x = Math.Clamp(location.X, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
            int y = Math.Clamp(location.Y, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
            Location = new Point(x, y);
            Show();
            Activate();
            RenderNow();
        }

        private float OpenProgress
        {
            get
            {
                float raw = Math.Clamp((Environment.TickCount64 - _openedMs) / 200.0f, 0.0f, 1.0f);
                return SpringPresets.CubicEaseOut(raw);
            }
        }

        private void Step()
        {
            if (IsDisposed || !Visible) { _timer.Stop(); return; }
            long now = Environment.TickCount64;
            float dt = _lastMs > 0 ? Math.Clamp((now - _lastMs) / 1000.0f, 0.001f, 0.08f) : 0.016f;
            _lastMs = now;

            bool moved = OpenProgress < 1.0f;
            foreach (KeyValuePair<string, float> pair in _hoverTarget)
            {
                _hover.TryGetValue(pair.Key, out float current);
                float next = current + (pair.Value - current) * Math.Min(1.0f, dt * 15.0f);
                if (MathF.Abs(next - pair.Value) < 0.004f) { next = pair.Value; if (MathF.Abs(current - pair.Value) > 0.001f) moved = true; }
                else moved = true;
                _hover[pair.Key] = next;
            }
            if (moved) RenderNow();
        }

        private float Hover(string key, bool hovered)
        {
            _hoverTarget[key] = hovered ? 1.0f : 0.0f;
            if (!_hover.ContainsKey(key)) _hover[key] = 0.0f;
            return _hover[key];
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            _renderer.ClearHitRegions();

            ThemeSpec theme = _state.CurrentTheme;
            float t = OpenProgress;
            float offsetY = (1.0f - t) * 14.0f;
            var bgView = new ThemeSpec
            {
                Name = theme.Name,
                Fill = Color.FromArgb(0, 0, 0, 0),
                Edge = Color.FromArgb(0, 0, 0, 0),
                Accent = Color.FromArgb(0, 0, 0, 0),
                TextPrimary = Color.FromArgb(0, 0, 0, 0),
                TextMuted = Color.FromArgb(0, 0, 0, 0),
                TextFaint = Color.FromArgb(0, 0, 0, 0),
                DefaultBar = theme.DefaultBar,
                IsGlass = theme.IsGlass,
                IsLight = theme.IsLight
            };
            ThemeSpec fx = ThemeSpec.Lerp(bgView, theme, t);

            var panel = new RectangleF(4, offsetY + 4, Width - 8, Height - 12);
            bool glass = false;
            if (!_state.Settings.DrawWithProcessor && theme.IsGlass)
                glass = _renderer.RenderLiquidGlassBackdrop(Bounds, 4, 4, Width - 8, Height - 12,
                    _state.Settings.GlassBlurRadius, _state.Settings.Theme == SurfaceTheme.CandyGlass);
            if (!glass) _renderer.FillRoundedRect(panel, 20, theme.IsGlass ? Color.FromArgb(246, 14, 15, 20) : theme.Fill);
            _renderer.DrawRoundedRect(panel, 20, fx.Edge, 1.0f);

            // Header + Live Search bar
            var searchBox = new RectangleF(24, offsetY + 20, Width - 48, 36);
            _renderer.FillRoundedRect(searchBox, 12, Color.FromArgb(24, 255, 255, 255));
            _renderer.DrawRoundedRect(searchBox, 12, Color.FromArgb(40, 255, 255, 255), 1.0f);
            _renderer.DrawLucideIcon("search", searchBox.X + 18, searchBox.Y + 18, 14, fx.TextMuted);
            string searchDisplay = string.IsNullOrEmpty(_searchQuery)
                ? $"Search {_allApps.Count} installed apps..."
                : _searchQuery + "|";
            _renderer.DrawTextStr(searchDisplay, new RectangleF(searchBox.X + 36, searchBox.Y + 7, searchBox.Width - 48, 22),
                11.5f, false, string.IsNullOrEmpty(_searchQuery) ? fx.TextFaint : fx.TextPrimary);

            _renderer.DrawTextStr(string.IsNullOrEmpty(_searchQuery) ? "All Apps" : $"Results ({_filtered.Count})",
                new RectangleF(24, offsetY + 66, 260, 20), 11.5f, true, fx.TextMuted);
            _renderer.DrawTextStr("Scroll to browse  \u00B7  Esc to close",
                new RectangleF(Width - 260, offsetY + 67, 236, 18), 9.0f, false, fx.TextFaint, hAlign: StringAlignment.Far);

            // Scrollable 5-column All-Apps grid
            float gridTop = offsetY + 94;
            float gridBottom = Height - 20;
            float gridH = Math.Max(60.0f, gridBottom - gridTop);
            int cols = 5;
            float tileW = 118.0f;
            float tileH = 76.0f;
            float gap = 10.0f;
            int totalRows = (_filtered.Count + cols - 1) / cols;
            float contentH = totalRows * (tileH + gap);
            float maxScroll = Math.Max(0.0f, contentH - gridH);
            _scrollY = Math.Clamp(_scrollY, 0.0f, maxScroll);

            Region prevClip = _renderer.G.Clip;
            _renderer.G.SetClip(new RectangleF(20, gridTop, Width - 40, gridH), CombineMode.Replace);

            for (int i = 0; i < _filtered.Count; ++i)
            {
                int col = i % cols;
                int row = i / cols;
                float tx = 24 + col * (tileW + gap);
                float ty = gridTop + row * (tileH + gap) - _scrollY;
                if (ty + tileH < gridTop - 8 || ty > gridBottom + 8) continue;

                StartAppEntry entry = _filtered[i];
                var tile = new RectangleF(tx, ty, tileW, tileH);
                float hover = Hover($"tile-{i}", _renderer.IsHovered(tile, _mouseX, _mouseY));
                _renderer.FillRoundedRect(tile, 12, Color.FromArgb((int)(12 + 22 * hover), 255, 255, 255));

                Bitmap icon = AppIcons.ForPinnedShortcut(entry.LaunchPath, entry.RunningApp?.Window ?? IntPtr.Zero);
                if (icon != null)
                {
                    _renderer.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    _renderer.G.DrawImage(icon, tx + (tileW - 30) * 0.5f, ty + 10, 30, 30);
                }
                else
                {
                    _renderer.FillCircle(tx + tileW * 0.5f, ty + 25, 14, entry.Accent);
                    string ini = entry.Name.Length > 0 ? entry.Name.Substring(0, 1).ToUpperInvariant() : "?";
                    _renderer.DrawTextStr(ini, new RectangleF(tx + tileW * 0.5f - 14, ty + 13, 28, 24), 11.5f, true, Color.White, hAlign: StringAlignment.Center);
                }

                string label = entry.Name.Length > 15 ? entry.Name.Substring(0, 14) + "\u2026" : entry.Name;
                _renderer.DrawTextStr(label, new RectangleF(tx + 4, ty + 46, tileW - 8, 20), 9.5f, false, fx.TextPrimary, hAlign: StringAlignment.Center);

                StartAppEntry captured = entry;
                _renderer.AddHitRegion($"start-{i}", tile, () =>
                {
                    if (captured.RunningApp != null)
                    {
                        TaskbarApps.Activate(captured.RunningApp);
                    }
                    else if (!string.IsNullOrWhiteSpace(captured.LaunchPath))
                    {
                        try { Process.Start(new ProcessStartInfo(captured.LaunchPath) { UseShellExecute = true }); } catch { }
                    }
                    Close();
                });
            }

            _renderer.G.Clip = prevClip;

            if (_filtered.Count == 0)
            {
                _renderer.DrawTextStr("No matching apps found", new RectangleF(24, gridTop + 20, Width - 48, 24), 11.5f, false, fx.TextMuted, hAlign: StringAlignment.Center);
            }

            // Subtle vertical scroll indicator
            if (maxScroll > 1.0f)
            {
                float barH = Math.Max(28.0f, gridH * (gridH / contentH));
                float barY = gridTop + (_scrollY / maxScroll) * (gridH - barH);
                _renderer.FillRoundedRect(new RectangleF(Width - 14, barY, 4, barH), 2, Color.FromArgb(95, 255, 255, 255));
            }

            _renderer.EndLayeredFrame(Handle, Location, 254);
        }

        protected override bool ShowWithoutActivation => false;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                return cp;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) { Close(); return; }
            if (e.KeyCode == Keys.Back && _searchQuery.Length > 0)
            {
                _searchQuery = _searchQuery.Substring(0, _searchQuery.Length - 1);
                ApplyFilter();
                RenderNow();
            }
            else if (e.KeyCode == Keys.Enter && _filtered.Count > 0)
            {
                var first = _filtered[0];
                if (first.RunningApp != null) TaskbarApps.Activate(first.RunningApp);
                else if (!string.IsNullOrWhiteSpace(first.LaunchPath))
                    try { Process.Start(new ProcessStartInfo(first.LaunchPath) { UseShellExecute = true }); } catch { }
                Close();
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (!char.IsControl(e.KeyChar) && _searchQuery.Length < 48)
            {
                _searchQuery += e.KeyChar;
                ApplyFilter();
                RenderNow();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            _scrollY = Math.Max(0.0f, _scrollY - e.Delta * 0.5f);
            RenderNow();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X;
            _mouseY = e.Y;
            RenderNow();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _mouseX = e.X;
            _mouseY = e.Y;
            bool handled = false;
            try { handled = _renderer.DispatchClick(e.X, e.Y); } catch { }
            if (!handled) Close();
            else RenderNow();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Detachable drawers: synced lyrics, movable stream chat
    // ========================================================================
    public sealed class DrawerForm : Form
    {
        private readonly GlobalAppState _state;
        private readonly int _kind;
        private readonly LiquidGlassRenderer _renderer = new();
        private bool _dragging;
        private int _offX, _offY;

        public DrawerForm(GlobalAppState state, int kind)
        {
            _state = state;
            _kind = kind;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            int scrW = Screen.PrimaryScreen?.Bounds.Width ?? 1920;
            Bounds = kind == 1
                ? new Rectangle(scrW - 340, 90, 310, 210)
                : new Rectangle((scrW - 400) / 2, 244, 400, 210);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; // NOACTIVATE: never steals game focus
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            var box = new RectangleF(2, 2, Width - 4, Height - 4);
            _renderer.FillRoundedRect(box, 18, theme.IsGlass ? Color.FromArgb(238, 14, 16, 22) : theme.Fill);
            _renderer.DrawRoundedRect(box, 18, theme.Edge, 1.0f);

            if (_kind == 0)
            {
                _renderer.DrawTextStr("Synced Lyrics (LRCLIB)", new RectangleF(16, 12, Width - 32, 22), 12.5f, true, theme.Accent, hAlign: StringAlignment.Center);
                string body = _state.Media.HasSession
                    ? $"Playing: {_state.Media.Title} - {_state.Media.Artist}"
                    : "Play a track to display synchronized time-coded lyrics.";
                _renderer.DrawTextStr(body, new RectangleF(16, 48, Width - 32, Height - 64), 12.0f, false, theme.TextMuted, hAlign: StringAlignment.Center, noWrap: false);
            }
            else
            {
                string title = "LIVE CHAT DRAWER";
                float titleW = title.Length * 7.6f;
                float groupX = (Width - (12.0f + 8.0f + titleW)) * 0.5f;
                _renderer.FillCircle(groupX + 5.0f, 22.0f, 4.5f, Color.FromArgb(255, 255, 69, 58));
                _renderer.DrawTextStr(title, new RectangleF(groupX + 16.0f, 11.0f, titleW + 24.0f, 22.0f), 11.5f, true, Color.FromArgb(255, 255, 69, 58));
                string msg = _state.ChatMessages.Count > 0
                    ? $"{_state.ChatMessages[0].Username}: {_state.ChatMessages[0].Message}"
                    : "Connected \u00B7 Waiting for new Twitch / YouTube messages...";
                _renderer.DrawTextStr(msg, new RectangleF(18, 48, Width - 36, Height - 64), 11.5f, false, theme.TextMuted, hAlign: StringAlignment.Center, noWrap: false);
            }

            _renderer.EndLayeredFrame(Handle, Location, 248);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                Point pt = Cursor.Position;
                _offX = pt.X - Left;
                _offY = pt.Y - Top;
                _dragging = true;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                Point pt = Cursor.Position;
                Location = new Point(pt.X - _offX, pt.Y - _offY);
                RenderNow();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
            Capture = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _renderer.Dispose();
            base.Dispose(disposing);
        }
    }
}
