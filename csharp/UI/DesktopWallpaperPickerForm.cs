using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // Transparent Floating Desktop Wallpaper Picker (Matuwall-inspired)
    // Borderless, zero solid window background box: floating shadowed cards
    // directly over your desktop with instant live preview (Esc reverts,
    // Enter or click commits), arrow/wheel navigation, Random, and Fit pills.
    // ========================================================================
    public sealed class DesktopWallpaperPickerForm : Form
    {
        private const float LogicalW = 1040.0f;
        private const float LogicalH = 260.0f;

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 12 };
        private readonly ConcurrentDictionary<string, Bitmap> _thumbs = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> _loadingThumbs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Random _rng = new();

        private float _dpiScale = 1.0f;
        private float _selectedIndex = 0.0f;
        private float _targetIndex = 0.0f;
        private float _openAnim = 0.0f;
        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;
        private long _lastTickMs;
        private int _originalWallpaperIndex = -1;
        private int _lastPreviewedIndex = -1;
        private int _targetMonitorIndex = -1; // -1 = All Screens, 0..N-1 = specific Display
        private bool _committed = false;

        public DesktopWallpaperPickerForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;

            try
            {
                using var g = Graphics.FromHwnd(IntPtr.Zero);
                _dpiScale = Math.Clamp(g.DpiX / 96.0f, 1.0f, 2.5f);
            }
            catch { _dpiScale = 1.0f; }

            Bounds = new Rectangle(-32000, -32000, (int)MathF.Round(LogicalW * _dpiScale), (int)MathF.Round(LogicalH * _dpiScale));
            _animTimer.Tick += (_, _) => StepAndRender();
        }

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

        public void TogglePicker()
        {
            if (Visible) { ClosePicker(revertIfUncommitted: true); return; }
            OpenPicker();
        }

        public void OpenPicker()
        {
            WallpaperService.EnsureFiles(_state, force: true);
            int count = _state.WallpaperFiles.Count;
            int idx = Math.Clamp(_state.Settings.WallpaperIndex, 0, Math.Max(0, count - 1));
            _originalWallpaperIndex = idx;
            _lastPreviewedIndex = idx;
            _committed = false;
            _selectedIndex = idx;
            _targetIndex = idx;
            _openAnim = 0.0f;
            _lastTickMs = Environment.TickCount64;

            Screen scr = Screen.FromPoint(Cursor.Position);
            Rectangle work = scr.WorkingArea;
            int w = Math.Min(work.Width - 24, (int)MathF.Round(LogicalW * _dpiScale));
            int h = (int)MathF.Round(LogicalH * _dpiScale);
            int x = work.Left + (work.Width - w) / 2;
            int y = work.Bottom - h - (int)(28 * _dpiScale);
            Bounds = new Rectangle(x, y, w, h);

            Show();
            Activate();
            _animTimer.Start();
            RenderFrame();
        }

        public void ClosePicker(bool revertIfUncommitted = false)
        {
            _animTimer.Stop();
            if (revertIfUncommitted && !_committed && _originalWallpaperIndex >= 0 &&
                _originalWallpaperIndex != _lastPreviewedIndex &&
                _originalWallpaperIndex < _state.WallpaperFiles.Count)
            {
                WallpaperService.Apply(_state, _originalWallpaperIndex);
            }
            if (Visible) Hide();
            _renderer.TrimIdleMemory();
            MemoryTrimmer.RequestTrim();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            ClosePicker(revertIfUncommitted: false);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int count = _state.WallpaperFiles.Count;
            if (e.KeyCode == Keys.Escape)
            {
                ClosePicker(revertIfUncommitted: false);
                e.Handled = true;
            }
            else if ((e.KeyCode == Keys.Left || e.KeyCode == Keys.Up) && count > 0)
            {
                MoveSelection((int)MathF.Round(_targetIndex) - 1);
                e.Handled = true;
            }
            else if ((e.KeyCode == Keys.Right || e.KeyCode == Keys.Down) && count > 0)
            {
                MoveSelection((int)MathF.Round(_targetIndex) + 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Home && count > 0)
            {
                MoveSelection(0);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.End && count > 0)
            {
                MoveSelection(count - 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter && count > 0)
            {
                ApplySelectedAndClose();
                e.Handled = true;
            }
        }

        private void ApplySelectedAndClose()
        {
            int count = _state.WallpaperFiles.Count;
            if (count <= 0) return;
            int pick = Math.Clamp((int)MathF.Round(_targetIndex), 0, count - 1);
            _committed = true;
            _lastPreviewedIndex = pick;
            WallpaperService.Apply(_state, pick, _targetMonitorIndex);
            ClosePicker(revertIfUncommitted: false);
        }

        private void MoveSelection(int nextIndex)
        {
            int count = _state.WallpaperFiles.Count;
            if (count <= 0) return;
            // Smoothly glide across all wallpapers without blocking the UI or stealing focus
            _targetIndex = Math.Clamp(nextIndex, 0, count - 1);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int count = _state.WallpaperFiles.Count;
            if (count <= 0) return;
            int step = e.Delta > 0 ? -1 : 1;
            MoveSelection((int)MathF.Round(_targetIndex) + step);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X / _dpiScale;
            _mouseY = e.Y / _dpiScale;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                ClosePicker(revertIfUncommitted: true);
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                if (!_renderer.DispatchClick(e.X / _dpiScale, e.Y / _dpiScale))
                {
                    ClosePicker(revertIfUncommitted: false);
                }
            }
        }

        private void StepAndRender()
        {
            if (!Visible) { _animTimer.Stop(); return; }
            long now = Environment.TickCount64;
            float dt = Math.Clamp((now - _lastTickMs) / 1000.0f, 0.001f, 0.05f);
            _lastTickMs = now;

            float k = 1.0f - MathF.Exp(-16.0f * dt);
            _openAnim += (1.0f - _openAnim) * k;
            _selectedIndex += (_targetIndex - _selectedIndex) * k;
            if (MathF.Abs(_selectedIndex - _targetIndex) < 0.002f) _selectedIndex = _targetIndex;

            RenderFrame();
        }

        private void EnsureThumbAsync(string path)
        {
            if (string.IsNullOrEmpty(path) || _thumbs.ContainsKey(path)) return;
            if (!_loadingThumbs.TryAdd(path, true)) return;

            _ = Task.Run(() =>
            {
                try
                {
                    int tw = 340, th = 192;
                    var bmp = new Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    if (WallpaperService.IsVideoFile(path))
                    {
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            using var bg = new LinearGradientBrush(new Rectangle(0, 0, tw, th),
                                Color.FromArgb(255, 22, 26, 44), Color.FromArgb(255, 10, 12, 20), LinearGradientMode.ForwardDiagonal);
                            g.FillRectangle(bg, 0, 0, tw, th);
                            // Crisp centered play circle + LIVE VIDEO badge
                            float cx = tw * 0.5f, cy = th * 0.44f, pr = 26.0f;
                            using var cBr = new SolidBrush(Color.FromArgb(64, 255, 255, 255));
                            g.FillEllipse(cBr, cx - pr, cy - pr, pr * 2, pr * 2);
                            using var triBr = new SolidBrush(Color.White);
                            g.FillPolygon(triBr, new PointF[] { new(cx - 7, cy - 11), new(cx + 12, cy), new(cx - 7, cy + 11) });
                            using var f = new Font("Segoe UI", 9.0f, FontStyle.Bold);
                            using var b = new SolidBrush(Color.FromArgb(230, 130, 210, 255));
                            using var sf = new StringFormat { Alignment = StringAlignment.Center };
                            g.DrawString("LIVE VIDEO", f, b, new RectangleF(0, th * 0.72f, tw, 22), sf);
                        }
                        _thumbs[path] = bmp;
                        return;
                    }

                    using var src = Image.FromFile(path);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        float scale = Math.Max((float)tw / src.Width, (float)th / src.Height);
                        float dw = src.Width * scale;
                        float dh = src.Height * scale;
                        g.DrawImage(src, (tw - dw) * 0.5f, (th - dh) * 0.5f, dw, dh);
                    }
                    _thumbs[path] = bmp;
                }
                catch { }
                finally { _loadingThumbs.TryRemove(path, out _); }
            });
        }

        private void RenderFrame()
        {
            if (!_renderer.BeginLayeredFrame(Width, Height, _dpiScale)) return;
            _renderer.ClearHitRegions();

            var g = _renderer.G;
            var theme = _state.CurrentTheme;
            float lw = Width / _dpiScale;
            float lh = Height / _dpiScale;
            float slideY = (1.0f - _openAnim) * 26.0f;
            g.TranslateTransform(0.0f, slideY);

            // NO solid window background box — pure transparent floating Matuwall-style carousel!
            var files = _state.WallpaperFiles;
            if (files.Count == 0)
            {
                var emptyPill = new RectangleF(lw * 0.5f - 230, lh * 0.5f - 24, 460, 44);
                _renderer.FillRoundedRect(emptyPill, 22, Color.FromArgb(215, 16, 17, 22));
                _renderer.DrawRoundedRect(emptyPill, 22, Color.FromArgb(55, 255, 255, 255), 1.0f);
                _renderer.DrawTextStr("No wallpapers in folder — click Folder below to choose one.",
                    emptyPill, 10.5f, false, Color.White, hAlign: StringAlignment.Center);
            }
            else
            {
                float centerX = lw * 0.5f;
                float centerY = 104.0f;
                const float baseW = 228.0f;
                const float baseH = 132.0f;
                const float stride = 246.0f;

                int centerIdx = Math.Clamp((int)MathF.Round(_selectedIndex), 0, files.Count - 1);
                int start = Math.Max(0, centerIdx - 3);
                int end = Math.Min(files.Count - 1, centerIdx + 3);

                var drawOrder = new List<int>();
                for (int i = start; i <= end; i++) drawOrder.Add(i);
                drawOrder.Sort((a, b) => MathF.Abs(b - _selectedIndex).CompareTo(MathF.Abs(a - _selectedIndex)));

                foreach (int i in drawOrder)
                {
                    float offset = i - _selectedIndex;
                    float absOff = MathF.Abs(offset);
                    float focus = Math.Clamp(1.0f - absOff * 0.52f, 0.0f, 1.0f);
                    float scale = 0.80f + 0.28f * focus;
                    float cw = baseW * scale;
                    float ch = baseH * scale;
                    float cx = centerX + offset * stride;
                    var cardRect = new RectangleF(cx - cw * 0.5f, centerY - ch * 0.5f, cw, ch);
                    if (cardRect.Right < 8 || cardRect.Left > lw - 8) continue;

                    string path = files[i];
                    EnsureThumbAsync(path);
                    bool isHovered = _renderer.IsHovered(cardRect, _mouseX, _mouseY);

                    // Soft floating drop shadow directly onto desktop
                    var shadowRect = new RectangleF(cardRect.X + 2, cardRect.Y + 8, cardRect.Width, cardRect.Height);
                    _renderer.FillRoundedRect(shadowRect, 14.0f, Color.FromArgb((int)(95 + 55 * focus), 0, 0, 0));

                    using var clipPath = BuildRounded(cardRect, 14.0f);
                    var st = g.Save();
                    g.SetClip(clipPath, CombineMode.Intersect);
                    if (_thumbs.TryGetValue(path, out Bitmap thumb) && thumb != null)
                    {
                        g.DrawImage(thumb, cardRect);
                    }
                    else
                    {
                        _renderer.FillRoundedRect(cardRect, 14.0f, Color.FromArgb(220, 24, 26, 34));
                        _renderer.DrawTextStr("Loading…", cardRect, 9.0f, false, Color.FromArgb(160, 210, 215, 225), hAlign: StringAlignment.Center);
                    }

                    // Subtle bottom filename caption only on focused/hovered card
                    if (focus > 0.55f || isHovered)
                    {
                        var capRect = new RectangleF(cardRect.X, cardRect.Bottom - 26.0f, cardRect.Width, 26.0f);
                        using (var scrim = new SolidBrush(Color.FromArgb(165, 8, 9, 12)))
                            g.FillRectangle(scrim, capRect);
                        string name = Path.GetFileNameWithoutExtension(path);
                        if (name.Length > 24) name = name.Substring(0, 23) + "…";
                        _renderer.DrawTextStr(name, new RectangleF(cardRect.X + 8, cardRect.Bottom - 22, cardRect.Width - 16, 18),
                            9.0f, true, Color.White, hAlign: StringAlignment.Center);
                    }
                    g.Restore(st);

                    Color border = focus > 0.65f
                        ? theme.Accent
                        : (isHovered ? Color.FromArgb(210, 255, 255, 255) : Color.FromArgb(80, 255, 255, 255));
                    _renderer.DrawRoundedRect(cardRect, 14.0f, border, focus > 0.65f ? 2.4f : 1.1f);

                    int capIdx = i;
                    _renderer.AddHitRegion("wp-card-" + capIdx, cardRect, () =>
                    {
                        if (MathF.Abs(_targetIndex - capIdx) > 0.35f)
                        {
                            // First click on an off-center card brings it smoothly into focus
                            MoveSelection(capIdx);
                        }
                        else
                        {
                            // Clicking the centered card applies it as your wallpaper
                            ApplySelectedAndClose();
                        }
                    });
                }
            }

            // Compact floating translucent control capsule at the bottom (no giant window box)
            int monCount = Math.Max(1, Screen.AllScreens.Length);
            if (_targetMonitorIndex >= monCount) _targetMonitorIndex = -1;
            float pillBarW = monCount > 1 ? 528.0f : 438.0f;
            var bar = new RectangleF((lw - pillBarW) * 0.5f, lh - 44.0f, pillBarW, 34.0f);
            _renderer.FillRoundedRect(bar, 17.0f, Color.FromArgb(212, 14, 15, 20));
            _renderer.DrawRoundedRect(bar, 17.0f, Color.FromArgb(52, 255, 255, 255), 1.0f);

            float bx = bar.X + 8.0f;
            float by = bar.Y + 5.0f;
            DrawPill("wp-apply", "Apply", bx, by, 58, 24, true, theme, ApplySelectedAndClose);
            bx += 64.0f;

            if (monCount > 1)
            {
                string monLbl = _targetMonitorIndex < 0 ? "Screen: All" : $"Screen: #{_targetMonitorIndex + 1}";
                DrawPill("wp-mon", monLbl, bx, by, 84, 24, _targetMonitorIndex >= 0, theme, () =>
                {
                    _targetMonitorIndex = (_targetMonitorIndex + 1 >= monCount) ? -1 : (_targetMonitorIndex + 1);
                });
                bx += 90.0f;
            }

            DrawPill("wp-random", "Random", bx, by, 66, 24, false, theme, () =>
            {
                if (_state.WallpaperFiles.Count > 0) MoveSelection(_rng.Next(_state.WallpaperFiles.Count));
            });
            bx += 72.0f;

            string curFit = string.IsNullOrWhiteSpace(_state.Settings.WallpaperFit) ? "Fill" : _state.Settings.WallpaperFit;
            DrawPill("wp-fit", "Fit: " + curFit, bx, by, 76, 24, false, theme, () =>
            {
                string[] fits = { "Fill", "Fit", "Stretch", "Center" };
                int fi = Array.FindIndex(fits, f => f.Equals(curFit, StringComparison.OrdinalIgnoreCase));
                WallpaperService.SetFit(_state, fits[(fi + 1) % fits.Length]);
            });
            bx += 82.0f;

            DrawPill("wp-folder", "Folder", bx, by, 62, 24, false, theme, () =>
            {
                FeatureActions.PickWallpaperFolder(_state);
                WallpaperService.EnsureFiles(_state, force: true);
                _targetIndex = 0;
            });
            bx += 68.0f;

            _renderer.DrawTextStr("←/→ · Enter · Esc", new RectangleF(bx, by, 108, 24), 8.2f, false,
                Color.FromArgb(160, 210, 215, 225), hAlign: StringAlignment.Center);

            DrawPill("wp-close", "✕", bar.Right - 32, by, 24, 24, false, theme, () => ClosePicker(revertIfUncommitted: true));

            _renderer.EndLayeredFrame(Handle, Location, (byte)Math.Clamp((int)(254 * _openAnim), 0, 254));
        }

        private void DrawPill(string id, string text, float x, float y, float w, float h, bool accent, ThemeSpec theme, Action onClick)
        {
            var rect = new RectangleF(x, y, w, h);
            bool hov = _renderer.IsHovered(rect, _mouseX, _mouseY);
            Color bg = accent
                ? Color.FromArgb(hov ? 245 : 210, theme.Accent.R, theme.Accent.G, theme.Accent.B)
                : Color.FromArgb(hov ? 48 : 26, 255, 255, 255);
            Color fg = accent ? ThemeSpec.AdaptiveInkForBackground(theme.Accent) : Color.White;
            _renderer.FillRoundedRect(rect, 10.0f, bg);
            _renderer.DrawTextStr(text, rect, 8.6f, true, fg, hAlign: StringAlignment.Center);
            _renderer.AddHitRegion(id, rect, onClick);
        }

        private static GraphicsPath BuildRounded(RectangleF r, float radius)
        {
            var gp = new GraphicsPath();
            float d = Math.Min(radius * 2.0f, Math.Min(r.Width, r.Height));
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Dispose();
                foreach (var kv in _thumbs) { try { kv.Value?.Dispose(); } catch { } }
                _thumbs.Clear();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
