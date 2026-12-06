using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;
using SkiaSharp;

namespace OpenPixel.UI
{
    // ========================================================================
    // macOS Quick Look-style Instant File Preview (Spacebar on Explorer/Desktop)
    // - Extension classification, text head reading, and aspect fitting run in
    //   native Rust (openpixel_native.dll).
    // - Zero-copy unsafe memory blit for instant image decode + live Media
    //   Foundation video playback across mp4/mkv/mov/webm/avi/wmv/m4v/flv/ts/mpg.
    // - macOS vibrancy header with traffic-light close button, centered title,
    //   snappy 120Hz pop-in animation, and instant close on outside click.
    // ========================================================================
    public sealed class QuickLookPreviewForm : Form
    {
        private const float HeaderH = 38.0f;
        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _popTimer;

        private float _uiScale = 1.0f;
        private float _popAnim = 1.0f;
        private long _popStartMs = 0;
        private string _filePath = "";
        private string _fileName = "";
        private string _metaText = "";
        private string _sizeStr = "";
        private int _kind = 0; // 1=Image, 2=Video, 3=Text, 4=Audio, 5=PDF
        private Bitmap _previewBitmap;
        private string _textContent = "";
        private int _textScroll = 0;
        private VideoWallpaperDecoder _videoDecoder;
        private System.Windows.Forms.Timer _videoTimer;
        private bool _videoAspectApplied = false;
        private bool _videoPaused = false;
        private long _lastVideoSeq = -1;
        private int _maxContentW = 800;
        private int _maxContentH = 540;
        private Rectangle _monitorWorkArea;
        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;
        private readonly System.Windows.Forms.Timer _outsideClickTimer;
        private long _openedAtMs = 0;
        private bool _wasMouseDown = false;
        private bool _rendering = false;
        private bool _isOpening = false;
        private bool _lastCloseHover = false;
        private bool _lastOpenHover = false;
        private bool _lastBodyHover = false;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public QuickLookPreviewForm(GlobalAppState state)
        {
            _state = state;
            Text = "OpenPixel Quick Look";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;

            _popTimer = new System.Windows.Forms.Timer { Interval = 10 };
            _popTimer.Tick += (_, _) =>
            {
                try
                {
                    if (!Visible || IsDisposed) { _popTimer.Stop(); return; }
                    float t = Math.Clamp((Environment.TickCount64 - _popStartMs) / 95.0f, 0.0f, 1.0f);
                    float inv = 1.0f - t;
                    _popAnim = 0.85f + 0.15f * (1.0f - inv * inv * inv); // Snappy macOS ease-out cubic pop
                    RenderNow();
                    if (t >= 1.0f) { _popAnim = 1.0f; _popTimer.Stop(); }
                }
                catch { _popTimer.Stop(); }
            };

            // Guarantees instant dismissal when clicking anywhere outside the preview box,
            // even if Windows prevented SetForegroundWindow over File Explorer (so OnDeactivate wouldn't fire).
            _outsideClickTimer = new System.Windows.Forms.Timer { Interval = 25 };
            _outsideClickTimer.Tick += (_, _) =>
            {
                try
                {
                    if (!Visible || IsDisposed) { _outsideClickTimer.Stop(); return; }
                    bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
                    if (down && !_wasMouseDown && Environment.TickCount64 - _openedAtMs >= 160)
                    {
                        Point cur = Cursor.Position;
                        if (!Bounds.Contains(cur))
                        {
                            ClosePreview();
                            return;
                        }
                    }
                    _wasMouseDown = down;
                }
                catch { }
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080; // WS_EX_LAYERED | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        public bool TryToggleForFile(string path)
        {
            if (_isOpening) return false;
            _isOpening = true;
            try
            {
                if (Visible && string.Equals(_filePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    ClosePreview();
                    return true;
                }
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

                string ext = Path.GetExtension(path);
                int kind = RustNativeBridge.ClassifyQuickLookExtension(ext);
                if (kind == 0) return false; // Strictly skip .iso, .apk, .exe, .msi, .zip, etc.

                CleanupMedia();
                _filePath = path;
                _fileName = Path.GetFileName(path);
                _kind = kind;
                _textScroll = 0;
                _textContent = "";
                _videoAspectApplied = false;
                _videoPaused = false;
                _lastVideoSeq = -1;
                _mouseX = -1000.0f;
                _mouseY = -1000.0f;
                _lastCloseHover = false;
                _lastOpenHover = false;
                _lastBodyHover = false;

                long fileBytes = 0;
                try { fileBytes = new FileInfo(path).Length; } catch { }
                _sizeStr = FormatSize(fileBytes);

                Screen scr = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
                _monitorWorkArea = scr.WorkingArea;
                float dpi = 1.0f;
                try
                {
                    if (DeviceDpi > 0 && Screen.FromControl(this)?.DeviceName == scr.DeviceName)
                        dpi = Math.Clamp(DeviceDpi / 96.0f, 1.0f, 2.5f);
                    else
                    {
                        using var g = Graphics.FromHwnd(IntPtr.Zero);
                        dpi = Math.Clamp(g.DpiX / 96.0f, 1.0f, 2.5f);
                    }
                }
                catch { }
                _uiScale = dpi;

                _maxContentW = Math.Max(340, (int)(_monitorWorkArea.Width * 0.72f / _uiScale));
                _maxContentH = Math.Max(220, (int)((_monitorWorkArea.Height * 0.76f / _uiScale) - HeaderH));
                Size contentSize = new Size(Math.Min(720, _maxContentW), Math.Min(450, _maxContentH));

                if (kind == 1) // Image (safe Skia premul decode + pre-downscale to display pixel budget)
                {
                    int maxPxW = Math.Max(340, (int)MathF.Ceiling(_maxContentW * _uiScale));
                    int maxPxH = Math.Max(220, (int)MathF.Ceiling(_maxContentH * _uiScale));
                    _previewBitmap = DecodeImageFast(path, maxPxW, maxPxH, out int imgW, out int imgH);
                    if (_previewBitmap == null) return false;
                    contentSize = RustNativeBridge.FitQuickLookAspect(imgW, imgH, _maxContentW, _maxContentH);
                    _metaText = $"{imgW} × {imgH}  ·  {_sizeStr}";
                }
                else if (kind == 2) // Video (live Media Foundation playback for mp4/mkv/mov/webm/avi/wmv/flv/m2ts/mpg...)
                {
                    _metaText = $"{ext.TrimStart('.').ToUpperInvariant()} Video  ·  {_sizeStr}";
                    try
                    {
                        _videoDecoder = new VideoWallpaperDecoder();
                        _videoDecoder.Start(path);
                        _videoTimer = new System.Windows.Forms.Timer { Interval = 16 };
                        _videoTimer.Tick += (_, _) =>
                        {
                            try
                            {
                                if (!Visible || IsDisposed || _videoDecoder == null) return;
                                bool resized = false;
                                if (!_videoAspectApplied && _videoDecoder.FrameWidth > 0 && _videoDecoder.FrameHeight > 0)
                                {
                                    _videoAspectApplied = true;
                                    int fw = _videoDecoder.FrameWidth;
                                    int fh = _videoDecoder.FrameHeight;
                                    _metaText = $"{fw} × {fh}  ·  {_sizeStr}";
                                    var fit = RustNativeBridge.FitQuickLookAspect(fw, fh, _maxContentW, _maxContentH);
                                    ApplyCenteredBounds(fit);
                                    Win32Layered.SetWindowPos(Handle, new IntPtr(-1), Left, Top, Width, Height, 0x0010);
                                    resized = true;
                                }
                                long seq = _videoDecoder.FrameSequence;
                                if (resized || seq != _lastVideoSeq)
                                {
                                    _lastVideoSeq = seq;
                                    RenderNow();
                                }
                            }
                            catch { }
                        };
                        _videoTimer.Start();
                    }
                    catch { }
                }
                else if (kind == 3) // Text / Code (Rust zero-GC head reader)
                {
                    if (!RustNativeBridge.TryReadQuickLookTextPreview(path, out _textContent))
                        return false;
                    contentSize = new Size(Math.Min(740, _maxContentW), Math.Min(500, _maxContentH));
                    _metaText = $"{ext.TrimStart('.').ToUpperInvariant()}  ·  {_sizeStr}";
                }
                else if (kind == 4) // Audio
                {
                    contentSize = new Size(420, 156);
                    _metaText = $"Audio  ·  {ext.TrimStart('.').ToUpperInvariant()}  ·  {_sizeStr}";
                }
                else // PDF
                {
                    contentSize = new Size(440, 170);
                    _metaText = $"PDF Document  ·  {_sizeStr}";
                }

                ApplyCenteredBounds(contentSize);
                _popAnim = _state.Settings.ReduceMotion ? 1.0f : 0.85f;
                _popStartMs = Environment.TickCount64;
                _openedAtMs = _popStartMs;
                _wasMouseDown = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;

                if (!Visible) Show();
                Win32Layered.SetWindowPos(Handle, new IntPtr(-1), Left, Top, Width, Height, 0x0040);
                try { SetForegroundWindow(Handle); } catch { }
                BringToFront();
                Activate();
                Focus();
                RenderNow();
                if (Visible)
                {
                    if (!_state.Settings.ReduceMotion) _popTimer.Start();
                    _outsideClickTimer.Start();
                }
                return true;
            }
            catch
            {
                ClosePreview();
                return false;
            }
            finally
            {
                _isOpening = false;
            }
        }

        private void ApplyCenteredBounds(Size contentSize)
        {
            int totalW = (int)MathF.Round(Math.Max(340, contentSize.Width) * _uiScale);
            int totalH = (int)MathF.Round((contentSize.Height + HeaderH) * _uiScale);
            Size = new Size(totalW, totalH);
            Location = new Point(
                _monitorWorkArea.Left + (_monitorWorkArea.Width - totalW) / 2,
                _monitorWorkArea.Top + (_monitorWorkArea.Height - totalH) / 2);
        }

        public void ClosePreview()
        {
            _popTimer.Stop();
            _outsideClickTimer.Stop();
            CleanupMedia();
            _filePath = "";
            _mouseX = -1000.0f;
            _mouseY = -1000.0f;
            if (Visible) Hide();
        }

        private void CleanupMedia()
        {
            try { _videoTimer?.Stop(); _videoTimer?.Dispose(); } catch { }
            _videoTimer = null;
            try { _videoDecoder?.Dispose(); } catch { }
            _videoDecoder = null;
            try { _previewBitmap?.Dispose(); } catch { }
            _previewBitmap = null;
        }

        // Instantly closes the moment you click anywhere outside the preview box!
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (_isOpening) return; // Never let focus handoff mid-open dispose _previewBitmap!
            if (Visible) ClosePreview();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape || keyData == Keys.Space)
            {
                ClosePreview();
                return true;
            }
            if (keyData == Keys.Enter && !string.IsNullOrEmpty(_filePath))
            {
                string p = _filePath;
                ClosePreview();
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); } catch { }
                });
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_kind == 3)
            {
                _textScroll = Math.Max(0, _textScroll + (e.Delta > 0 ? -3 : 3));
                RenderNow();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X / _uiScale;
            _mouseY = e.Y / _uiScale;
            float lw = Width / _uiScale;
            float lh = Height / _uiScale;
            bool cHov = new RectangleF(8.0f, 6.0f, 26.0f, 26.0f).Contains(_mouseX, _mouseY);
            bool oHov = new RectangleF(lw - 70.0f, 7.0f, 58.0f, 24.0f).Contains(_mouseX, _mouseY);
            bool bHov = _kind == 2 && new RectangleF(1.0f, HeaderH + 1.0f, lw - 2.0f, lh - HeaderH - 2.0f).Contains(_mouseX, _mouseY);
            if (cHov != _lastCloseHover || oHov != _lastOpenHover || bHov != _lastBodyHover)
            {
                _lastCloseHover = cHov;
                _lastOpenHover = oHov;
                _lastBodyHover = bHov;
                if (_kind != 2) RenderNow();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _mouseX = e.X / _uiScale;
            _mouseY = e.Y / _uiScale;
            // Always honor the top-left close button directly even if hit regions are mid-refresh
            if (new RectangleF(6.0f, 4.0f, 30.0f, 30.0f).Contains(_mouseX, _mouseY))
            {
                ClosePreview();
                return;
            }
            if (_renderer.DispatchClick(_mouseX, _mouseY) && Visible) RenderNow();
        }

        private void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated || !Visible || _rendering) return;
            _rendering = true;
            try
            {
                if (!_renderer.BeginLayeredFrame(Width, Height, _uiScale)) return;
                _renderer.ClearHitRegions();

                float lw = Width / _uiScale;
                float lh = Height / _uiScale;
                ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
                bool light = theme.IsLight;

                float scale = 0.94f + 0.06f * _popAnim;
                var frameState = _renderer.G.Save();
                if (scale < 0.999f)
                {
                    _renderer.G.TranslateTransform(lw * 0.5f, lh * 0.5f);
                    _renderer.G.ScaleTransform(scale, scale);
                    _renderer.G.TranslateTransform(-lw * 0.5f, -lh * 0.5f);
                }

                var shell = new RectangleF(0.5f, 0.5f, lw - 1.0f, lh - 1.0f);
                Color bg = light ? Color.FromArgb(248, 246, 246, 250) : Color.FromArgb(244, 22, 23, 27);
                Color hdrBg = light ? Color.FromArgb(245, 236, 237, 242) : Color.FromArgb(236, 30, 31, 36);
                Color border = light ? Color.FromArgb(52, 12, 12, 14) : Color.FromArgb(64, 255, 255, 255);
                Color textPrimary = light ? Color.FromArgb(255, 18, 18, 22) : Color.FromArgb(255, 244, 244, 248);
                Color textMuted = light ? Color.FromArgb(255, 96, 98, 106) : Color.FromArgb(255, 152, 154, 164);

                _renderer.FillRoundedRect(shell, 14.0f, bg);

                // macOS Quick Look header bar: traffic-light red close button (top-left), centered title + metadata, Open pill (top-right)
                using (var hdrClip = RoundedTopPath(new RectangleF(0.5f, 0.5f, lw - 1.0f, HeaderH), 14.0f))
                using (var hdrBr = new SolidBrush(hdrBg))
                    _renderer.G.FillPath(hdrBr, hdrClip);

                var closeDot = new RectangleF(14.0f, (HeaderH - 13.0f) * 0.5f, 13.0f, 13.0f);
                var closeHit = new RectangleF(8.0f, 6.0f, 26.0f, 26.0f);
                bool cHov = _renderer.IsHovered(closeHit, _mouseX, _mouseY);
                _renderer.FillCircle(closeDot.X + 6.5f, closeDot.Y + 6.5f, 6.5f,
                    cHov ? Color.FromArgb(255, 255, 95, 86) : Color.FromArgb(235, 255, 95, 86));
                if (cHov)
                    _renderer.DrawLucideIcon("x", closeDot.X + 6.5f, closeDot.Y + 6.5f, 7.5f, Color.FromArgb(220, 76, 12, 10), 1.8f);
                _renderer.AddHitRegion("ql-close", closeHit, ClosePreview);

                var openR = new RectangleF(lw - 70.0f, 7.0f, 58.0f, 24.0f);
                bool oHov = _renderer.IsHovered(openR, _mouseX, _mouseY);
                _renderer.FillRoundedRect(openR, 12.0f, Color.FromArgb(oHov ? 48 : 22, textPrimary.R, textPrimary.G, textPrimary.B));
                _renderer.DrawTextStr("Open", openR, 9.2f, true, textPrimary, hAlign: StringAlignment.Center);
                string capPath = _filePath;
                _renderer.AddHitRegion("ql-open", openR, () =>
                {
                    ClosePreview();
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { Process.Start(new ProcessStartInfo(capPath) { UseShellExecute = true }); } catch { }
                    });
                });

                // Centered macOS Quick Look filename + metadata subtitle
                float titleW = Math.Max(100.0f, lw - 168.0f);
                _renderer.DrawTextStr(_fileName, new RectangleF((lw - titleW) * 0.5f, 3.5f, titleW, 17.0f),
                    10.4f, true, textPrimary, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr(_metaText, new RectangleF((lw - titleW) * 0.5f, 20.0f, titleW, 14.0f),
                    8.2f, false, textMuted, hAlign: StringAlignment.Center);
                _renderer.DrawLine(1.0f, HeaderH, lw - 1.0f, HeaderH, Color.FromArgb(28, textPrimary.R, textPrimary.G, textPrimary.B), 1.0f);

                var body = new RectangleF(1.0f, HeaderH + 1.0f, lw - 2.0f, lh - HeaderH - 2.0f);
                if (_kind == 1)
                {
                    if (_previewBitmap == null) { ClosePreview(); return; }
                    using var bodyClip = RoundedBottomPath(body, 13.0f);
                    var clipState = _renderer.G.Save();
                    _renderer.G.SetClip(bodyClip, CombineMode.Intersect);
                    _renderer.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    _renderer.G.DrawImage(_previewBitmap, body);
                    _renderer.G.Restore(clipState);
                }
                else if (_kind == 2 && _videoDecoder != null)
                {
                    using var bodyClip = RoundedBottomPath(body, 13.0f);
                    var clipState = _renderer.G.Save();
                    _renderer.G.SetClip(bodyClip, CombineMode.Intersect);
                    RectangleF drawRect = body;
                    int fw = _videoDecoder.FrameWidth;
                    int fh = _videoDecoder.FrameHeight;
                    if (fw > 0 && fh > 0 && body.Width > 1 && body.Height > 1)
                    {
                        float scaleFit = Math.Min(body.Width / fw, body.Height / fh);
                        float dw = fw * scaleFit;
                        float dh = fh * scaleFit;
                        drawRect = new RectangleF(
                            body.X + (body.Width - dw) * 0.5f,
                            body.Y + (body.Height - dh) * 0.5f,
                            dw, dh);
                        if (MathF.Abs(dw - body.Width) > 1.5f || MathF.Abs(dh - body.Height) > 1.5f)
                        {
                            using var blackBr = new SolidBrush(Color.FromArgb(255, 10, 10, 12));
                            _renderer.G.FillRectangle(blackBr, body);
                        }
                    }
                    var prevComp = _renderer.G.CompositingMode;
                    _renderer.G.CompositingMode = CompositingMode.SourceCopy;
                    bool drew = _videoDecoder.DrawFrame(_renderer.G, Rectangle.Round(drawRect));
                    _renderer.G.CompositingMode = prevComp;
                    if (!drew)
                    {
                        _renderer.DrawTextStr("Loading video preview…", body, 10.5f, false, textMuted, hAlign: StringAlignment.Center);
                    }
                    // Floating macOS-style play/pause pill on hover or pause
                    if (_videoPaused || _renderer.IsHovered(body, _mouseX, _mouseY))
                    {
                        var ppPill = new RectangleF(body.X + (body.Width - 78.0f) * 0.5f, body.Bottom - 40.0f, 78.0f, 26.0f);
                        _renderer.FillRoundedRect(ppPill, 13.0f, Color.FromArgb(190, 16, 17, 22));
                        _renderer.DrawRoundedRect(ppPill, 13.0f, Color.FromArgb(80, 255, 255, 255), 1.0f);
                        _renderer.DrawTextStr(_videoPaused ? "Play" : "Pause", ppPill, 9.4f, true, Color.White, hAlign: StringAlignment.Center);
                    }
                    _renderer.AddHitRegion("ql-vid-toggle", body, () =>
                    {
                        _videoPaused = !_videoPaused;
                        if (_videoPaused) _videoDecoder?.Pause();
                        else _videoDecoder?.Resume();
                    });
                    _renderer.G.Restore(clipState);
                }
                else if (_kind == 3)
                {
                    string[] lines = _textContent.Split('\n');
                    int start = Math.Clamp(_textScroll, 0, Math.Max(0, lines.Length - 1));
                    float ty = body.Y + 10.0f;
                    float lineH = 16.5f;
                    for (int i = start; i < lines.Length && ty + lineH <= body.Bottom - 8.0f; ++i)
                    {
                        _renderer.DrawTextStr(lines[i], new RectangleF(14.0f, ty, lw - 28.0f, lineH), 9.4f, false, textPrimary, mono: true);
                        ty += lineH;
                    }
                }
                else
                {
                    string icon = _kind == 4 ? "music" : "file-text";
                    _renderer.DrawLucideIcon(icon, lw * 0.5f, body.Y + body.Height * 0.38f, 34.0f, theme.Accent, 1.7f);
                    _renderer.DrawTextStr(_fileName, new RectangleF(20.0f, body.Y + body.Height * 0.62f, lw - 40.0f, 22.0f), 11.4f, true, textPrimary, hAlign: StringAlignment.Center);
                    _renderer.DrawTextStr("Press Enter to open  ·  Click outside to close", new RectangleF(20.0f, body.Y + body.Height * 0.78f, lw - 40.0f, 18.0f), 9.0f, false, textMuted, hAlign: StringAlignment.Center);
                }

                _renderer.DrawRoundedRect(shell, 14.0f, border, 1.0f);
                _renderer.G.Restore(frameState);
                _renderer.EndLayeredFrame(Handle, Location, (byte)Math.Clamp((int)(255 * _popAnim), 215, 255));
            }
            catch { /* Never let a bad preview frame crash the app */ }
            finally { _rendering = false; }
        }

        // Safe zero-unsafe-copy Skia decode: reads via FileShare.ReadWrite (never fails on Explorer locks),
        // converts ANY color format & unpremultiplied alpha cleanly into Format32bppPArgb,
        // and pre-downscales huge 4K/8K images once to display resolution.
        private static Bitmap DecodeImageFast(string path, int maxPxW, int maxPxH, out int w, out int h)
        {
            w = 0; h = 0;
            byte[] fileBytes = null;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length <= 0 || fs.Length > 128L * 1024 * 1024) return null;
                fileBytes = new byte[fs.Length];
                int read = 0;
                while (read < fileBytes.Length)
                {
                    int n = fs.Read(fileBytes, read, fileBytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            catch { return null; }

            try
            {
                using var skBmp = SKBitmap.Decode(fileBytes);
                if (skBmp != null && skBmp.Width > 0 && skBmp.Height > 0)
                {
                    w = skBmp.Width;
                    h = skBmp.Height;
                    float ratio = Math.Min(1.0f, Math.Min((float)maxPxW / w, (float)maxPxH / h));
                    int dstW = Math.Max(1, (int)MathF.Round(w * ratio));
                    int dstH = Math.Max(1, (int)MathF.Round(h * ratio));

                    var bmp = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
                    var data = bmp.LockBits(new Rectangle(0, 0, dstW, dstH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        var outInfo = new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul);
                        using var surf = SKSurface.Create(outInfo, data.Scan0, data.Stride);
                        if (surf != null)
                        {
                            surf.Canvas.Clear(SKColors.Transparent);
                            using var img = SKImage.FromBitmap(skBmp);
                            if (img != null)
                            {
                                surf.Canvas.DrawImage(img, new SKRect(0, 0, dstW, dstH),
                                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                            }
                            surf.Flush();
                            return bmp;
                        }
                    }
                    finally { bmp.UnlockBits(data); }
                    bmp.Dispose();
                }
            }
            catch { }
            try
            {
                using var ms = new MemoryStream(fileBytes, writable: false);
                using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
                w = img.Width;
                h = img.Height;
                float ratio = Math.Min(1.0f, Math.Min((float)maxPxW / w, (float)maxPxH / h));
                int dstW = Math.Max(1, (int)MathF.Round(w * ratio));
                int dstH = Math.Max(1, (int)MathF.Round(h * ratio));
                var bmp = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, 0, 0, dstW, dstH);
                }
                return bmp;
            }
            catch { return null; }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        }

        private static GraphicsPath RoundedTopPath(RectangleF r, float rad)
        {
            float d = Math.Min(rad * 2.0f, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
            p.CloseFigure();
            return p;
        }

        private static GraphicsPath RoundedBottomPath(RectangleF r, float rad)
        {
            float d = Math.Min(rad * 2.0f, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddLine(r.Left, r.Top, r.Right, r.Top);
            p.AddLine(r.Right, r.Top, r.Right, r.Bottom - rad);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _popTimer?.Stop();
                _popTimer?.Dispose();
                _outsideClickTimer?.Stop();
                _outsideClickTimer?.Dispose();
                CleanupMedia();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
