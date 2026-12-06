using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;

namespace OpenPixel.Services
{
    // ========================================================================
    // PowerToys FancyZones-style Easy Snap Engine
    // - Zero idle CPU: uses SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART/END)
    //   instead of a global mouse hook, so normal mouse movement has 0 overhead.
    // - Native Rust layout & hit-testing via RustNativeBridge (with C# fallback).
    // - Per-monitor independent layouts, gaps, and custom zones.
    // - Customizable trigger shortcut (default: Shift).
    // ========================================================================
    public sealed class EasySnapService : IDisposable
    {
        private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
        private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_EX_TOOLWINDOW = 0x00000080L;
        private const int SW_RESTORE = 9;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
            public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }

        private readonly GlobalAppState _state;
        private readonly WinEventDelegate _hookProc;
        private IntPtr _hookHandle;
        private readonly System.Windows.Forms.Timer _watchTimer;
        private readonly System.Windows.Forms.Timer _dragTimer;
        private readonly System.Windows.Forms.Timer _previewHideTimer;
        private EasySnapOverlayForm _overlay;
        private readonly uint _ownPid = (uint)Environment.ProcessId;

        private IntPtr _dragHwnd = IntPtr.Zero;
        private IntPtr _probeHwnd = IntPtr.Zero;
        private Point _probeStartPos;
        private Screen _activeScreen;
        private Rectangle[] _activeZones = Array.Empty<Rectangle>();
        private int _hoveredZone = -1;
        private Rectangle? _armedSnapRect;
        private bool _disposed;

        private static EasySnapService _instance;

        public EasySnapService(GlobalAppState state)
        {
            _state = state;
            _instance = this;
            _hookProc = OnWinEvent;
            _dragTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _dragTimer.Tick += (_, _) => OnDragTick();
            // Lightweight 32ms watcher catches custom-chrome drags & torn-out browser tabs
            // (Chrome/Edge/Brave/Firefox/Electron) that move windows without firing MOVESIZESTART.
            _watchTimer = new System.Windows.Forms.Timer { Interval = 32 };
            _watchTimer.Tick += (_, _) => OnWatchTick();
            _watchTimer.Start();
            _previewHideTimer = new System.Windows.Forms.Timer { Interval = 1700 };
            _previewHideTimer.Tick += (_, _) =>
            {
                _previewHideTimer.Stop();
                if (_dragHwnd == IntPtr.Zero) _overlay?.HideOverlay();
            };

            _hookHandle = SetWinEventHook(
                EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND,
                IntPtr.Zero, _hookProc, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }

        private void OnWatchTick()
        {
            if (_disposed || !_state.Settings.EasySnapEnabled || _dragHwnd != IntPtr.Zero) return;
            if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0)
            {
                _probeHwnd = IntPtr.Zero;
                return;
            }
            if (!IsShortcutActive(_state.Settings.EasySnapShortcut))
            {
                _probeHwnd = IntPtr.Zero;
                return;
            }

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || !IsSnappableWindow(fg))
            {
                _probeHwnd = IntPtr.Zero;
                return;
            }
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == _ownPid) return;

            if (!GetWindowRect(fg, out RECT r)) return;
            var pos = new Point(r.Left, r.Top);
            if (_probeHwnd != fg)
            {
                _probeHwnd = fg;
                _probeStartPos = pos;
                return;
            }
            // As soon as the foreground window (e.g. a torn-out browser tab or Electron window)
            // actually moves while LBUTTON + shortcut are held, engage Easy Snap immediately!
            if (Math.Abs(pos.X - _probeStartPos.X) >= 3 || Math.Abs(pos.Y - _probeStartPos.Y) >= 3)
            {
                _dragHwnd = fg;
                _probeHwnd = IntPtr.Zero;
                _armedSnapRect = null;
                _hoveredZone = -1;
                _activeScreen = null;
                _previewHideTimer.Stop();
                if (!_dragTimer.Enabled) _dragTimer.Start();
                OnDragTick();
            }
        }

        public static EasySnapMonitorConfig GetOrCreateMonitorConfig(AppSettings s, string deviceName)
        {
            s.EasySnapMonitors ??= new Dictionary<string, EasySnapMonitorConfig>(StringComparer.OrdinalIgnoreCase);
            string key = string.IsNullOrWhiteSpace(deviceName) ? "PRIMARY" : deviceName;
            if (!s.EasySnapMonitors.TryGetValue(key, out var cfg) || cfg == null)
            {
                cfg = new EasySnapMonitorConfig
                {
                    Enabled = true,
                    Layout = EasySnapLayoutPreset.PriorityGrid,
                    GapPx = 8
                };
                s.EasySnapMonitors[key] = cfg;
            }
            return cfg;
        }

        public static string PresetDisplayName(EasySnapLayoutPreset p) => p switch
        {
            EasySnapLayoutPreset.Columns2 => "2 Columns",
            EasySnapLayoutPreset.Columns3 => "3 Columns",
            EasySnapLayoutPreset.PriorityGrid => "Priority Grid",
            EasySnapLayoutPreset.Grid2x2 => "2×2 Grid",
            EasySnapLayoutPreset.Rows2 => "2 Rows",
            EasySnapLayoutPreset.LeftMainRightStack => "Left + Stack",
            EasySnapLayoutPreset.RightMainLeftStack => "Stack + Right",
            EasySnapLayoutPreset.FocusCenter => "Focus Center",
            EasySnapLayoutPreset.Custom => "Custom",
            _ => "Priority Grid"
        };

        public static string ShortcutDisplayName(EasySnapShortcut sc) => sc switch
        {
            EasySnapShortcut.Shift => "Shift",
            EasySnapShortcut.Ctrl => "Ctrl",
            EasySnapShortcut.Alt => "Alt",
            EasySnapShortcut.RightClick => "Right-Click",
            EasySnapShortcut.Always => "Always",
            _ => "Shift"
        };

        public static void PreviewMonitorLayout(GlobalAppState state, Screen screen)
        {
            if (_instance == null || state == null || screen == null) return;
            try
            {
                var cfg = GetOrCreateMonitorConfig(state.Settings, screen.DeviceName);
                var zones = ComputeZones(screen.WorkingArea, cfg);
                _instance._overlay ??= new EasySnapOverlayForm();
                _instance._overlay.ShowZones(screen.Bounds, zones, -1, ThemeSpec.Get(state.Settings.Theme),
                    $"Easy Snap · {PresetDisplayName(cfg.Layout)}");
                _instance._previewHideTimer.Stop();
                _instance._previewHideTimer.Start();
            }
            catch { }
        }

        private void OnWinEvent(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_disposed || !_state.Settings.EasySnapEnabled) return;
            if (hwnd == IntPtr.Zero || idObject != 0) return;

            if (eventType == EVENT_SYSTEM_MOVESIZESTART)
            {
                if (!IsSnappableWindow(hwnd)) return;
                _dragHwnd = hwnd;
                _armedSnapRect = null;
                _hoveredZone = -1;
                _activeScreen = null;
                _previewHideTimer.Stop();
                if (!_dragTimer.Enabled) _dragTimer.Start();
            }
            else if (eventType == EVENT_SYSTEM_MOVESIZEEND)
            {
                FinishDrag(hwnd);
            }
        }

        private void OnDragTick()
        {
            if (_disposed || _dragHwnd == IntPtr.Zero || !_state.Settings.EasySnapEnabled)
            {
                StopDrag();
                return;
            }
            if (!IsWindow(_dragHwnd) || (GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0)
            {
                FinishDrag(_dragHwnd);
                return;
            }

            if (!IsShortcutActive(_state.Settings.EasySnapShortcut))
            {
                _armedSnapRect = null;
                _hoveredZone = -1;
                _overlay?.HideOverlay();
                return;
            }

            Point cursor = Cursor.Position;
            Screen scr = Screen.FromPoint(cursor);
            var cfg = GetOrCreateMonitorConfig(_state.Settings, scr.DeviceName);
            if (!cfg.Enabled)
            {
                _armedSnapRect = null;
                _hoveredZone = -1;
                _overlay?.HideOverlay();
                return;
            }

            bool screenChanged = _activeScreen == null || _activeScreen.DeviceName != scr.DeviceName;
            if (screenChanged)
            {
                _activeScreen = scr;
                _activeZones = ComputeZones(scr.WorkingArea, cfg);
                _hoveredZone = -2; // force redraw
            }

            int hit = HitTestZones(cursor, _activeZones);
            if (hit != _hoveredZone || screenChanged || _overlay == null || !_overlay.Visible)
            {
                _hoveredZone = hit;
                _armedSnapRect = (hit >= 0 && hit < _activeZones.Length) ? _activeZones[hit] : null;
                _overlay ??= new EasySnapOverlayForm();
                string hint = $"Hold {ShortcutDisplayName(_state.Settings.EasySnapShortcut)} · {PresetDisplayName(cfg.Layout)}";
                _overlay.ShowZones(scr.Bounds, _activeZones, _hoveredZone, ThemeSpec.Get(_state.Settings.Theme), hint);
            }
        }

        private void FinishDrag(IntPtr hwnd)
        {
            Rectangle? target = _armedSnapRect;
            IntPtr snapHwnd = _dragHwnd != IntPtr.Zero ? _dragHwnd : hwnd;
            bool shortcutStillHeld = IsShortcutActive(_state.Settings.EasySnapShortcut);
            StopDrag();

            if (target.HasValue && shortcutStillHeld && snapHwnd != IntPtr.Zero && IsWindow(snapHwnd))
            {
                SnapWindowToRect(snapHwnd, target.Value);
            }
        }

        private void StopDrag()
        {
            _dragTimer.Stop();
            _dragHwnd = IntPtr.Zero;
            _armedSnapRect = null;
            _hoveredZone = -1;
            _activeScreen = null;
            _overlay?.HideOverlay();
        }

        private static bool IsShortcutActive(EasySnapShortcut sc) => sc switch
        {
            EasySnapShortcut.Shift => (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0,
            EasySnapShortcut.Ctrl => (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0,
            EasySnapShortcut.Alt => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0,
            EasySnapShortcut.RightClick => (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0,
            EasySnapShortcut.Always => true,
            _ => (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
        };

        private static bool IsSnappableWindow(IntPtr hwnd)
        {
            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if ((exStyle & WS_EX_TOOLWINDOW) != 0) return false;
            if ((style & WS_THICKFRAME) == 0 && (style & WS_CAPTION) == 0) return false;
            return true;
        }

        private static void SnapWindowToRect(IntPtr hwnd, Rectangle target)
        {
            try
            {
                if (IsZoomed(hwnd)) ShowWindow(hwnd, SW_RESTORE);

                // Compensate for Windows 10/11 invisible DWM drop-shadow borders so windows align pixel-flush
                int padL = 0, padT = 0, padR = 0, padB = 0;
                if (GetWindowRect(hwnd, out RECT winR) &&
                    DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT extR, Marshal.SizeOf<RECT>()) == 0)
                {
                    padL = extR.Left - winR.Left;
                    padT = extR.Top - winR.Top;
                    padR = winR.Right - extR.Right;
                    padB = winR.Bottom - extR.Bottom;
                    if (Math.Abs(padL) > 24 || Math.Abs(padR) > 24 || Math.Abs(padT) > 24 || Math.Abs(padB) > 24)
                        padL = padT = padR = padB = 0;
                }

                int x = target.X - padL;
                int y = target.Y - padT;
                int w = Math.Max(120, target.Width + padL + padR);
                int h = Math.Max(80, target.Height + padT + padB);
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
            }
            catch { }
        }

        public static Rectangle[] ComputeZones(Rectangle workArea, EasySnapMonitorConfig cfg)
        {
            float[] customNorm = null;
            int customCount = 0;
            if (cfg.Layout == EasySnapLayoutPreset.Custom && cfg.CustomZones != null && cfg.CustomZones.Count > 0)
            {
                customCount = Math.Min(16, cfg.CustomZones.Count);
                customNorm = new float[customCount * 4];
                for (int i = 0; i < customCount; ++i)
                {
                    customNorm[i * 4] = cfg.CustomZones[i].X;
                    customNorm[i * 4 + 1] = cfg.CustomZones[i].Y;
                    customNorm[i * 4 + 2] = cfg.CustomZones[i].W;
                    customNorm[i * 4 + 3] = cfg.CustomZones[i].H;
                }
            }

            // Native Rust path (sub-microsecond, zero allocations)
            if (RustNativeBridge.TryComputeEasySnapZones(workArea, (int)cfg.Layout, cfg.GapPx, customNorm, customCount, out var nativeZones) &&
                nativeZones.Length > 0)
            {
                return nativeZones;
            }

            // Pure C# fallback if openpixel_native.dll is absent
            int gap = Math.Clamp(cfg.GapPx, 0, 32);
            int half = gap / 2;
            var norms = new List<(float X, float Y, float W, float H)>();
            if (cfg.Layout == EasySnapLayoutPreset.Custom && cfg.CustomZones != null && cfg.CustomZones.Count > 0)
            {
                foreach (var z in cfg.CustomZones) norms.Add((z.X, z.Y, z.W, z.H));
            }
            if (norms.Count == 0)
            {
                switch (cfg.Layout)
                {
                    case EasySnapLayoutPreset.Columns2:
                        norms.Add((0f, 0f, 0.5f, 1f)); norms.Add((0.5f, 0f, 0.5f, 1f)); break;
                    case EasySnapLayoutPreset.Columns3:
                        norms.Add((0f, 0f, 1f / 3f, 1f)); norms.Add((1f / 3f, 0f, 1f / 3f, 1f)); norms.Add((2f / 3f, 0f, 1f / 3f, 1f)); break;
                    case EasySnapLayoutPreset.Grid2x2:
                        norms.Add((0f, 0f, 0.5f, 0.5f)); norms.Add((0.5f, 0f, 0.5f, 0.5f));
                        norms.Add((0f, 0.5f, 0.5f, 0.5f)); norms.Add((0.5f, 0.5f, 0.5f, 0.5f)); break;
                    case EasySnapLayoutPreset.Rows2:
                        norms.Add((0f, 0f, 1f, 0.5f)); norms.Add((0f, 0.5f, 1f, 0.5f)); break;
                    case EasySnapLayoutPreset.LeftMainRightStack:
                        norms.Add((0f, 0f, 0.60f, 1f)); norms.Add((0.60f, 0f, 0.40f, 0.5f)); norms.Add((0.60f, 0.5f, 0.40f, 0.5f)); break;
                    case EasySnapLayoutPreset.RightMainLeftStack:
                        norms.Add((0f, 0f, 0.40f, 0.5f)); norms.Add((0f, 0.5f, 0.40f, 0.5f)); norms.Add((0.40f, 0f, 0.60f, 1f)); break;
                    case EasySnapLayoutPreset.FocusCenter:
                        norms.Add((0f, 0f, 0.16f, 1f)); norms.Add((0.16f, 0.05f, 0.68f, 0.90f)); norms.Add((0.84f, 0f, 0.16f, 1f)); break;
                    default:
                        norms.Add((0f, 0f, 0.25f, 1f)); norms.Add((0.25f, 0f, 0.50f, 1f)); norms.Add((0.75f, 0f, 0.25f, 1f)); break;
                }
            }
            var res = new Rectangle[norms.Count];
            int ix = workArea.X + gap, iy = workArea.Y + gap;
            float iw = Math.Max(32, workArea.Width - gap * 2);
            float ih = Math.Max(32, workArea.Height - gap * 2);
            for (int i = 0; i < norms.Count; ++i)
            {
                var (nx, ny, nw, nh) = norms[i];
                int x0 = ix + (int)MathF.Round(nx * iw) + (nx > 0.001f ? half : 0);
                int y0 = iy + (int)MathF.Round(ny * ih) + (ny > 0.001f ? half : 0);
                int x1 = ix + (int)MathF.Round((nx + nw) * iw) - (nx + nw < 0.999f ? half : 0);
                int y1 = iy + (int)MathF.Round((ny + nh) * ih) - (ny + nh < 0.999f ? half : 0);
                res[i] = new Rectangle(x0, y0, Math.Max(24, x1 - x0), Math.Max(24, y1 - y0));
            }
            return res;
        }

        private static int HitTestZones(Point cursor, Rectangle[] zones)
        {
            int nativeHit = RustNativeBridge.TryHitTestEasySnapZone(cursor, zones);
            if (nativeHit != -2) return nativeHit;
            for (int i = 0; i < zones.Length; ++i)
                if (zones[i].Contains(cursor)) return i;
            return -1;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopDrag();
            _watchTimer.Stop();
            _watchTimer.Dispose();
            _dragTimer.Dispose();
            _previewHideTimer.Dispose();
            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWinEvent(_hookHandle); } catch { }
                _hookHandle = IntPtr.Zero;
            }
            try { _overlay?.Close(); _overlay?.Dispose(); } catch { }
            _overlay = null;
            if (_instance == this) _instance = null;
        }
    }

    // Ultra-lightweight click-through layered overlay that draws Easy Snap zones on the active monitor.
    internal sealed class EasySnapOverlayForm : Form
    {
        private readonly LiquidGlassRenderer _renderer = new();

        public EasySnapOverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Enabled = false;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000;
                return cp;
            }
        }

        public void ShowZones(Rectangle monitorBounds, Rectangle[] zones, int hoveredIdx, ThemeSpec theme, string headerHint)
        {
            if (IsDisposed) return;
            if (Bounds != monitorBounds) Bounds = monitorBounds;
            if (!Visible) Show();
            Win32Layered.SetWindowPos(Handle, new IntPtr(-1), monitorBounds.X, monitorBounds.Y, monitorBounds.Width, monitorBounds.Height, 0x0010);

            if (!_renderer.BeginLayeredFrame(Math.Max(1, monitorBounds.Width), Math.Max(1, monitorBounds.Height), 1.0f)) return;
            var g = _renderer.G;
            g.Clear(Color.FromArgb(24, 0, 0, 0));

            Color acc = theme.Accent;
            for (int i = 0; i < zones.Length; ++i)
            {
                bool hov = i == hoveredIdx;
                var local = new RectangleF(
                    zones[i].X - monitorBounds.X,
                    zones[i].Y - monitorBounds.Y,
                    zones[i].Width,
                    zones[i].Height);

                Color fill = hov
                    ? Color.FromArgb(118, acc.R, acc.G, acc.B)
                    : Color.FromArgb(72, 18, 22, 30);
                Color border = hov
                    ? Color.FromArgb(245, Math.Min(255, acc.R + 40), Math.Min(255, acc.G + 40), Math.Min(255, acc.B + 40))
                    : Color.FromArgb(150, 255, 255, 255);

                _renderer.FillRoundedRect(local, 16.0f, fill);
                _renderer.DrawRoundedRect(local, 16.0f, border, hov ? 3.0f : 1.5f);

                // Zone number badge in center
                string num = (i + 1).ToString();
                float badgeSz = hov ? 54.0f : 44.0f;
                var bRect = new RectangleF(
                    local.X + (local.Width - badgeSz) * 0.5f,
                    local.Y + (local.Height - badgeSz) * 0.5f,
                    badgeSz, badgeSz);
                _renderer.FillCircle(bRect.X + badgeSz * 0.5f, bRect.Y + badgeSz * 0.5f, badgeSz * 0.5f,
                    hov ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(135, 16, 18, 24));
                _renderer.DrawTextStr(num, bRect, hov ? 20.0f : 16.0f, true,
                    hov ? Color.FromArgb(255, 14, 16, 22) : Color.White, hAlign: StringAlignment.Center);
            }

            // Subtle top-center hint pill (below the notch)
            if (!string.IsNullOrWhiteSpace(headerHint))
            {
                float pw = 290.0f, ph = 30.0f;
                var pill = new RectangleF((monitorBounds.Width - pw) * 0.5f, 56.0f, pw, ph);
                _renderer.FillRoundedRect(pill, 15.0f, Color.FromArgb(205, 16, 18, 24));
                _renderer.DrawRoundedRect(pill, 15.0f, Color.FromArgb(100, 255, 255, 255), 1.0f);
                _renderer.DrawTextStr(headerHint, pill, 10.0f, true, Color.White, hAlign: StringAlignment.Center);
            }

            _renderer.EndLayeredFrame(Handle, monitorBounds.Location, 255);
        }

        public void HideOverlay()
        {
            if (!IsDisposed && Visible) Hide();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _renderer.Dispose();
            base.Dispose(disposing);
        }
    }
}
