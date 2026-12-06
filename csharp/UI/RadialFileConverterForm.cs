using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // GTA-style Radial File Converter Overlay + Hold-Key Hook
    // Inspired by quick-action radial workflows: select a file in Windows File
    // Explorer, hold Fn (or custom shortcut), move cursor to a format wedge,
    // and release (or click) to convert immediately.
    // ========================================================================
    public sealed class RadialFileConverterForm : Form
    {
        private const int LogicalSize = 360;
        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 12 };

        private float _dpiScale = 1.0f;
        private string _sourcePath = "";
        private string _fileCategory = "";
        private string[] _formats = Array.Empty<string>();
        private int _hoveredIndex = -1;
        private float _openAnim = 0.0f;
        private float[] _wedgePop = Array.Empty<float>();
        private Bitmap _cachedGlassBmp;
        private long _lastTickMs;
        private bool _isDemoPreview;

        public bool IsWheelActive => Visible;

        public RadialFileConverterForm(GlobalAppState state)
        {
            _state = state;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;

            try
            {
                using var g = Graphics.FromHwnd(IntPtr.Zero);
                _dpiScale = Math.Clamp(g.DpiX / 96.0f, 1.0f, 2.5f);
            }
            catch { _dpiScale = 1.0f; }

            int px = (int)MathF.Round(LogicalSize * _dpiScale);
            Bounds = new Rectangle(-32000, -32000, px, px);
            _timer.Tick += (_, _) => StepAndRender();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
            }
        }

        public void ShowForFile(string filePath, bool demoPreview = false)
        {
            _sourcePath = filePath ?? "";
            _isDemoPreview = demoPreview;
            _fileCategory = demoPreview ? "Image" : FileConversionService.GetFileCategory(_sourcePath);
            _formats = demoPreview
                ? new[] { "PNG", "JPG", "JPEG", "ICO", "WEBP", "BMP" }
                : FileConversionService.FormatsFor(_sourcePath);
            if (_formats.Length == 0) return;

            _wedgePop = new float[_formats.Length];
            _hoveredIndex = -1;
            _openAnim = 0.0f;
            _lastTickMs = Environment.TickCount64;

            Point cursor = Cursor.Position;
            Rectangle mon = Screen.FromPoint(cursor).WorkingArea;
            int x = Math.Clamp(cursor.X - Width / 2, mon.Left + 8, Math.Max(mon.Left + 8, mon.Right - Width - 8));
            int y = Math.Clamp(cursor.Y - Height / 2, mon.Top + 8, Math.Max(mon.Top + 8, mon.Bottom - Height - 8));
            Location = new Point(x, y);
            CaptureGlassBackdropOnce();

            if (!Visible) Show();
            WindowsSystemHooks.ApplyWindowCaptureAffinity(Handle, _state);
            _timer.Start();
            RenderFrame();
        }

        public void ConfirmAndClose()
        {
            if (!Visible) return;
            int pick = _hoveredIndex;
            string src = _sourcePath;
            string fmt = (pick >= 0 && pick < _formats.Length) ? _formats[pick] : "";
            bool demo = _isDemoPreview;
            CancelAndClose();

            if (!string.IsNullOrEmpty(fmt))
            {
                if (demo)
                {
                    lock (_state.SyncRoot)
                    {
                        _state.ToastPopupType = TopPopupType.Notice;
                        _state.ToastTitle = "Radial Converter ready";
                        _state.ToastSubtitle = $"Selected .{fmt.ToLowerInvariant()} (select a file in Explorer to convert)";
                        _state.ToastAccent = _state.CurrentTheme.Accent;
                        _state.ToastIsReminder = false;
                        _state.ToastActive = true;
                        _state.ToastExpireMs = ConfigManager.GetTickMs() + 3500;
                    }
                    WindowsSystemHooks.RequestUiWake();
                }
                else
                {
                    FileConversionService.ConvertFromRadial(_state, src, fmt);
                }
            }
        }

        public void CancelAndClose()
        {
            _timer.Stop();
            _hoveredIndex = -1;
            if (Visible) Hide();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                CancelAndClose();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                UpdateHoverFromCursor();
                ConfirmAndClose();
            }
        }

        private void CaptureGlassBackdropOnce()
        {
            try { _cachedGlassBmp?.Dispose(); } catch { }
            _cachedGlassBmp = null;

            var surface = _state.Settings.Theme;
            var theme = _state.CurrentTheme;
            bool isGlass = theme.IsGlass || surface == SurfaceTheme.Acrylic || surface == SurfaceTheme.CandyGlass;
            if (!isGlass) return;

            try
            {
                int w = Math.Max(4, Width);
                int h = Math.Max(4, Height);
                using var srcBmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var sg = Graphics.FromImage(srcBmp))
                {
                    sg.CopyFromScreen(Location.X, Location.Y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                }

                var dstBmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                Color tint = surface == SurfaceTheme.CandyGlass
                    ? Color.FromArgb(118, 178, 56, 134)
                    : surface == SurfaceTheme.Acrylic
                        ? Color.FromArgb(128, 22, 26, 36)
                        : Color.FromArgb(88, 20, 24, 34);
                float radius = Math.Clamp(_state.Settings.GlassBlurRadius, 12.0f, 34.0f);

                var sData = srcBmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var dData = dstBmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                bool nativeOk = false;
                try
                {
                    nativeOk = RustNativeBridge.TryGlassBlurAndTint(sData.Scan0, dData.Scan0, w, h, radius, tint);
                }
                finally
                {
                    srcBmp.UnlockBits(sData);
                    dstBmp.UnlockBits(dData);
                }

                if (nativeOk) _cachedGlassBmp = dstBmp;
                else dstBmp.Dispose();
            }
            catch { }
        }

        private void UpdateHoverFromCursor()
        {
            if (_formats.Length == 0) { _hoveredIndex = -1; return; }
            Point pt = PointToClient(Cursor.Position);
            float lx = pt.X / _dpiScale;
            float ly = pt.Y / _dpiScale;
            float cx = LogicalSize * 0.5f;
            float cy = LogicalSize * 0.5f;
            _hoveredIndex = RustNativeBridge.RadialHitTest(lx - cx, ly - cy, 46.0f, 175.0f, _formats.Length);
        }

        private void StepAndRender()
        {
            if (!Visible) { _timer.Stop(); return; }
            long now = Environment.TickCount64;
            float dt = Math.Clamp((now - _lastTickMs) / 1000.0f, 0.001f, 0.05f);
            _lastTickMs = now;

            UpdateHoverFromCursor();
            RustNativeBridge.RadialStepSprings(dt, ref _openAnim, _wedgePop, _hoveredIndex);
            RenderFrame();
        }

        private void RenderFrame()
        {
            if (!_renderer.BeginLayeredFrame(Width, Height, _dpiScale)) return;
            var g = _renderer.G;
            var theme = _state.CurrentTheme;
            var surface = _state.Settings.Theme;
            bool isGlass = theme.IsGlass || surface == SurfaceTheme.Acrylic || surface == SurfaceTheme.CandyGlass;
            _renderer.GlassLegibilityShadow = isGlass && !theme.IsLight;
            float cx = LogicalSize * 0.5f;
            float cy = LogicalSize * 0.5f;
            float scale = 0.72f + 0.28f * _openAnim;

            g.TranslateTransform(cx, cy);
            g.ScaleTransform(scale, scale);

            float outerR = 144.0f;
            float innerR = 54.0f;
            int n = Math.Max(1, _formats.Length);
            // Wheel doesn't have to be full: <=4 options form a clean top fan instead of giant half-pies!
            float sliceSpan = n <= 4 ? Math.Min(78.0f, 360.0f / n) : (360.0f / n);
            float totalArc = sliceSpan * n;
            float startBaseDeg = -90.0f - totalArc * 0.5f;
            const float gapDeg = 3.2f;

            // Theme-matched base colors (Glass = frosted blur, Lavender = Lavender, Rose = Rose, PureWhite = white, etc.)
            Color baseFill = isGlass
                ? (surface == SurfaceTheme.CandyGlass ? Color.FromArgb(196, 46, 18, 42) : Color.FromArgb(182, 18, 20, 26))
                : Color.FromArgb(242, theme.Fill.R, theme.Fill.G, theme.Fill.B);
            Color baseEdge = isGlass
                ? Color.FromArgb(72, 255, 255, 255)
                : Color.FromArgb(theme.IsLight ? 90 : 62, theme.Edge.R, theme.Edge.G, theme.Edge.B);
            Color baseText = theme.TextPrimary;

            for (int i = 0; i < n; i++)
            {
                float pop = (i < _wedgePop.Length) ? _wedgePop[i] : 0.0f;
                float startDeg = startBaseDeg + i * sliceSpan + gapDeg * 0.5f;
                float arcDeg = sliceSpan - gapDeg;
                float midRad = (startDeg + arcDeg * 0.5f) * (MathF.PI / 180.0f);

                float rIn = innerR + pop * 3.5f;
                float rOut = outerR + pop * 8.0f;

                using var path = new GraphicsPath();
                path.AddArc(-rOut, -rOut, rOut * 2, rOut * 2, startDeg, arcDeg);
                path.AddArc(-rIn, -rIn, rIn * 2, rIn * 2, startDeg + arcDeg, -arcDeg);
                path.CloseFigure();

                if (isGlass && _cachedGlassBmp != null)
                {
                    var st = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.DrawImage(_cachedGlassBmp, -cx, -cy, LogicalSize, LogicalSize);
                    using var sheen = new LinearGradientBrush(
                        new RectangleF(-rOut, -rOut, rOut * 2, rOut * 2),
                        Color.FromArgb(62, 255, 255, 255),
                        Color.FromArgb(14, 255, 255, 255),
                        55.0f);
                    g.FillPath(sheen, path);
                    g.Restore(st);
                }

                Color fill = pop > 0.05f
                    ? Color.FromArgb((int)(168 + 64 * pop),
                        (int)(baseFill.R + (theme.Accent.R - baseFill.R) * pop * 0.85f),
                        (int)(baseFill.G + (theme.Accent.G - baseFill.G) * pop * 0.85f),
                        (int)(baseFill.B + (theme.Accent.B - baseFill.B) * pop * 0.85f))
                    : (isGlass ? Color.FromArgb(46, baseFill.R, baseFill.G, baseFill.B) : baseFill);
                using (var br = new SolidBrush(fill)) g.FillPath(br, path);

                Color edge = pop > 0.05f
                    ? Color.FromArgb((int)(175 + 80 * pop), Math.Min(255, theme.Accent.R + 40), Math.Min(255, theme.Accent.G + 40), Math.Min(255, theme.Accent.B + 40))
                    : (isGlass ? Color.FromArgb(118, 255, 255, 255) : baseEdge);
                using (var pen = new Pen(edge, pop > 0.05f ? 2.0f : 1.15f)) g.DrawPath(pen, path);

                float labelR = (rIn + rOut) * 0.5f;
                float lx = MathF.Cos(midRad) * labelR;
                float ly = MathF.Sin(midRad) * labelR;
                string rawFmt = _formats[i];
                string label = rawFmt.Equals("UNZIP", StringComparison.OrdinalIgnoreCase) ? "UNZIP" : "." + rawFmt.ToLowerInvariant();
                Color textCol = pop > 0.4f ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : baseText;
                _renderer.DrawTextStr(label, new RectangleF(lx - 34, ly - 12, 68, 24), pop > 0.3f ? 12.2f : 11.0f,
                    true, textCol, mono: true, hAlign: StringAlignment.Center);
            }

            // Center hub matching the active Liquid Glass / notch theme (reuses cached Rust glass!)
            using (var hubPath = new GraphicsPath())
            {
                float hubR = innerR - 4;
                hubPath.AddEllipse(-hubR, -hubR, hubR * 2, hubR * 2);
                if (isGlass && _cachedGlassBmp != null)
                {
                    var st = g.Save();
                    g.SetClip(hubPath, CombineMode.Intersect);
                    g.DrawImage(_cachedGlassBmp, -cx, -cy, LogicalSize, LogicalSize);
                    using var hubSheen = new LinearGradientBrush(
                        new RectangleF(-hubR, -hubR, hubR * 2, hubR * 2),
                        Color.FromArgb(72, 255, 255, 255),
                        Color.FromArgb(12, 255, 255, 255),
                        60.0f);
                    g.FillPath(hubSheen, hubPath);
                    g.Restore(st);
                }
                using var hubBrush = new SolidBrush(isGlass ? Color.FromArgb(92, baseFill.R, baseFill.G, baseFill.B) : baseFill);
                g.FillPath(hubBrush, hubPath);
                using var hubPen = new Pen(isGlass ? Color.FromArgb(135, 255, 255, 255) : baseEdge, 1.3f);
                g.DrawPath(hubPen, hubPath);
            }

            if (_hoveredIndex >= 0 && _hoveredIndex < _formats.Length)
            {
                string fLabel = _formats[_hoveredIndex].Equals("UNZIP", StringComparison.OrdinalIgnoreCase)
                    ? "UNZIP"
                    : "→ ." + _formats[_hoveredIndex].ToLowerInvariant();
                _renderer.DrawTextStr("CONVERT", new RectangleF(-44, -20, 88, 14), 7.6f, true, theme.Accent, mono: true, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr(fLabel, new RectangleF(-44, -4, 88, 22), 12.0f, true, baseText, mono: true, hAlign: StringAlignment.Center);
            }
            else
            {
                string badge = string.IsNullOrEmpty(_fileCategory) ? "FILE" : _fileCategory.ToUpperInvariant();
                string fname = _isDemoPreview ? "Preview" : Path.GetFileName(_sourcePath);
                if (fname.Length > 13) fname = fname.Substring(0, 12) + "…";
                _renderer.DrawTextStr(badge, new RectangleF(-44, -22, 88, 14), 7.6f, true, theme.Accent, mono: true, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr(fname, new RectangleF(-44, -6, 88, 16), 8.6f, false, baseText, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("Cancel", new RectangleF(-44, 10, 88, 14), 7.4f, false, theme.TextMuted, hAlign: StringAlignment.Center);
            }

            _renderer.EndLayeredFrame(Handle, Location, (byte)Math.Clamp((int)(254 * _openAnim), 0, 254));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _cachedGlassBmp?.Dispose();
                _timer.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Global low-level keyboard hook that listens for holding Fn (or the user's custom shortcut)
    // to display the GTA-style radial file converter wheel over Windows File Explorer.
    public sealed class RadialConverterHook : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private readonly GlobalAppState _state;
        private readonly Control _uiMarshal;
        private readonly RadialFileConverterForm _wheel;
        private readonly QuickLookPreviewForm _quickLook;
        private readonly LowLevelKeyboardProc _proc;
        private IntPtr _hookId = IntPtr.Zero;
        private bool _holdingTrigger;
        private bool _spaceDown;
        private long _lastSpaceToggleMs;

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public Rectangle rcCaret;
        }

        public RadialConverterHook(GlobalAppState state, Control uiMarshal, RadialFileConverterForm wheel, QuickLookPreviewForm quickLook = null)
        {
            _state = state;
            _uiMarshal = uiMarshal;
            _wheel = wheel;
            _quickLook = quickLook;
            _proc = HookCallback;
            try
            {
                using var cur = Process.GetCurrentProcess();
                using var mod = cur.MainModule;
                _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(mod?.ModuleName), 0);
            }
            catch { }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
                if (isDown || isUp)
                {
                    var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                    // macOS Quick Look: Spacebar over a supported file in File Explorer or Desktop
                    // Independent of RadialConverterEnabled, with key-repeat guard so holding Space doesn't flicker!
                    if (kb.vkCode == (uint)Keys.Space && _quickLook != null && _state.Settings.QuickLookEnabled)
                    {
                        if (isUp)
                        {
                            _spaceDown = false;
                        }
                        else if (isDown && !_spaceDown)
                        {
                            _spaceDown = true;
                            long nowMs = Environment.TickCount64;
                            if (nowMs - _lastSpaceToggleMs < 140) return CallNextHookEx(_hookId, nCode, wParam, lParam);
                            _lastSpaceToggleMs = nowMs;
                            bool anyMod = (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0
                                       || (GetAsyncKeyState((int)Keys.Menu) & 0x8000) != 0
                                       || (GetAsyncKeyState((int)Keys.ShiftKey) & 0x8000) != 0
                                       || (GetAsyncKeyState((int)Keys.LWin) & 0x8000) != 0;
                            if (!anyMod)
                            {
                                bool explorerReady = IsExplorerOrDesktopNotTyping();
                                MarshalToUi(() =>
                                {
                                    if (_quickLook.Visible) { _quickLook.ClosePreview(); return; }
                                    if (!explorerReady) return;
                                    string selected = FileConversionService.TryGetExplorerSelectedFile();
                                    if (!string.IsNullOrEmpty(selected))
                                        _quickLook.TryToggleForFile(selected);
                                });
                            }
                        }
                    }

                    if (isDown && kb.vkCode == (uint)Keys.Escape && _quickLook != null && _quickLook.Visible)
                    {
                        MarshalToUi(() => _quickLook.ClosePreview());
                    }

                    if (_state.Settings.RadialConverterEnabled)
                    {
                        if (isDown && kb.vkCode == (uint)Keys.Escape && _holdingTrigger)
                        {
                            _holdingTrigger = false;
                            MarshalToUi(() => _wheel.CancelAndClose());
                        }
                        else if (MatchesTrigger(kb, isDown))
                        {
                            if (isDown && !_holdingTrigger)
                            {
                                _holdingTrigger = true;
                                MarshalToUi(() =>
                                {
                                    string selected = FileConversionService.TryGetExplorerSelectedFile();
                                    if (!string.IsNullOrEmpty(selected) && !string.IsNullOrEmpty(FileConversionService.GetFileCategory(selected)))
                                        _wheel.ShowForFile(selected);
                                });
                            }
                            else if (isUp && _holdingTrigger)
                            {
                                _holdingTrigger = false;
                                MarshalToUi(() => _wheel.ConfirmAndClose());
                            }
                        }
                    }
                }
            }
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private bool MatchesTrigger(KBDLLHOOKSTRUCT kb, bool isDown)
        {
            string spec = (_state.Settings.HotkeyRadialConverter ?? "Fn").Trim();
            if (string.IsNullOrEmpty(spec) || spec.Equals("Fn", StringComparison.OrdinalIgnoreCase))
            {
                // Hardware Fn key (where exposed by keyboard driver) OR Alt+Q fallback for EC-locked laptops
                bool isFn = kb.vkCode == 0xFF || kb.scanCode == 0x63 || kb.scanCode == 0x163;
                if (isFn) return true;
                bool altDown = (GetAsyncKeyState((int)Keys.Menu) & 0x8000) != 0;
                if (kb.vkCode == (uint)Keys.Q && (altDown || _holdingTrigger)) return true;
                return false;
            }

            string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            bool needCtrl = false, needAlt = false, needShift = false;
            uint targetVk = 0;
            foreach (string raw in parts)
            {
                string p = raw.Trim();
                if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("Control", StringComparison.OrdinalIgnoreCase)) needCtrl = true;
                else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase)) needAlt = true;
                else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase)) needShift = true;
                else if (Enum.TryParse<Keys>(p, true, out var k)) targetVk = (uint)k;
                else if (p.Length == 1 && char.IsLetterOrDigit(p[0])) targetVk = (uint)char.ToUpperInvariant(p[0]);
            }
            if (targetVk == 0 || kb.vkCode != targetVk) return false;
            if (!isDown && _holdingTrigger) return true; // release the trigger key to confirm even if modifier released first
            if (needCtrl && (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) == 0) return false;
            if (needAlt && (GetAsyncKeyState((int)Keys.Menu) & 0x8000) == 0) return false;
            if (needShift && (GetAsyncKeyState((int)Keys.ShiftKey) & 0x8000) == 0) return false;
            return true;
        }

        private static bool IsExplorerOrDesktopNotTyping()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                var cls = new System.Text.StringBuilder(64);
                GetClassNameW(fg, cls, cls.Capacity);
                string c = cls.ToString();
                if (c != "CabinetWClass" && c != "Progman" && c != "WorkerW") return false;

                uint tid = GetWindowThreadProcessId(fg, out _);
                var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (GetGUIThreadInfo(tid, ref gti) && gti.hwndFocus != IntPtr.Zero)
                {
                    var fCls = new System.Text.StringBuilder(64);
                    GetClassNameW(gti.hwndFocus, fCls, fCls.Capacity);
                    string fc = fCls.ToString();
                    if (fc.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
                        fc.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                        fc.Contains("ComboBox", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        private void MarshalToUi(Action action)
        {
            try
            {
                if (_uiMarshal != null && !_uiMarshal.IsDisposed && _uiMarshal.IsHandleCreated)
                    _uiMarshal.BeginInvoke(action);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }
    }
}
