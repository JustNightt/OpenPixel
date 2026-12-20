using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OpenPixel.Core;
using SkiaSharp;

namespace OpenPixel.Rendering
{
    public sealed class HitRegion
    {
        public string Id { get; init; } = "";
        public RectangleF Rect { get; init; }
        public Action OnClick { get; init; }
        public Action<float> OnDrag { get; init; }
        public bool VerticalDrag { get; init; }
    }

    // ========================================================================
    // Crash-Proof Per-Pixel Alpha Layered Window Renderer
    // - Uses UpdateLayeredWindow with a persistent 32-bpp ARGB DIB section
    // - Never recreates or disposes surfaces mid-frame on slider drags
    // - Liquid Glass & Candy Glass live background blur + cubic edge refraction
    //   with 64-point static background hash caching (0% CPU when static)
    // - Wrapped in try/catch fallbacks so if a glass surface fails on any
    //   display or GPU, it degrades gracefully to Black (#0B0B0C)
    // ========================================================================
    public sealed class LiquidGlassRenderer : IDisposable
    {
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _dibBitmap = IntPtr.Zero;
        private IntPtr _oldBitmap = IntPtr.Zero;
        private IntPtr _dibBits = IntPtr.Zero;
        private Bitmap _managedSurface;
        private Graphics _g;
        private int _surfaceW = 0;
        private int _surfaceH = 0;
        private float _dpiScale = 1.0f;

        // Full-resolution SkiaSharp (SKRuntimeEffect SkSL + SKImageFilter.CreateBlur) Liquid Glass
        private readonly SkiaLiquidGlass _skiaGlass = new();

        // Luma variance of the last blurred backdrop: 0 means a flat fill, so the
        // self-test can prove the glass is sampling real screen content.
        public double BackdropVariance { get; private set; }
        public ulong BackdropOutputHash { get; private set; }
        public float BackdropLuminance { get; private set; } = 0.15f;
        public bool GlassLegibilityShadow { get; set; } = false;

        private readonly List<HitRegion> _hitRegions = new();
        private string _activeDragId = "";

        // Per-frame caches. Creating a GDI+ Font per string (and a brush/pen per
        // primitive) every frame is what made theme/scroll animations stutter:
        // dozens of fonts per frame cost more than the drawing itself.
        private readonly Dictionary<(int FontIndex, bool Mono, float Size, bool Bold), Font> _fontCache = new();
        private readonly Dictionary<(StringAlignment H, StringAlignment V, bool NoWrap), StringFormat> _formatCache = new();
        private readonly SolidBrush _paintBrush = new(Color.White);
        private readonly Pen _paintPen = new(Color.White, 1.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly GraphicsPath _shapePath = new();

        public float DpiScale => _dpiScale;
        public Graphics G => _g;
        public float TextScaleMultiplier { get; set; } = 1.0f;
        public float Opacity { get; set; } = 1.0f;

        private Color ApplyOpacity(Color color)
        {
            float opacity = Math.Clamp(Opacity, 0.0f, 1.0f);
            return opacity >= 0.999f ? color : Color.FromArgb((int)MathF.Round(color.A * opacity), color.R, color.G, color.B);
        }

        public bool BeginLayeredFrame(int widthPx, int heightPx, float dpiScale)
        {
            if (widthPx <= 4 || heightPx <= 4 || widthPx > 4096 || heightPx > 4096) return false;
            _dpiScale = Math.Clamp(dpiScale, 0.5f, 4.0f);

            try
            {
                if (_memDc == IntPtr.Zero || widthPx != _surfaceW || heightPx != _surfaceH || _dibBits == IntPtr.Zero)
                {
                    ReleaseSurface();

                    IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
                    if (screenDc == IntPtr.Zero) return false;
                    _memDc = Win32Layered.CreateCompatibleDC(screenDc);

                    var bmi = new Win32Layered.BITMAPINFO();
                    bmi.bmiHeader.biSize = Marshal.SizeOf<Win32Layered.BITMAPINFOHEADER>();
                    bmi.bmiHeader.biWidth = widthPx;
                    bmi.bmiHeader.biHeight = -heightPx; // Top-down DIB
                    bmi.bmiHeader.biPlanes = 1;
                    bmi.bmiHeader.biBitCount = 32;
                    bmi.bmiHeader.biCompression = 0; // BI_RGB

                    _dibBitmap = Win32Layered.CreateDIBSection(screenDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
                    Win32Layered.ReleaseDC(IntPtr.Zero, screenDc);

                    if (_dibBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero)
                    {
                        ReleaseSurface();
                        return false;
                    }

                    _oldBitmap = Win32Layered.SelectObject(_memDc, _dibBitmap);
                    _managedSurface = new Bitmap(widthPx, heightPx, widthPx * 4, PixelFormat.Format32bppPArgb, _dibBits);
                    _g = Graphics.FromImage(_managedSurface);
                    _surfaceW = widthPx;
                    _surfaceH = heightPx;
                }

                _g.ResetTransform();
                _g.ResetClip();
                _g.Clear(Color.Transparent);
                _g.ScaleTransform(_dpiScale, _dpiScale);
                _g.SmoothingMode = SmoothingMode.AntiAlias;
                _g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                // Grid-fitted anti-aliasing keeps small secondary labels razor-sharp on
                // per-pixel-alpha layered DIBs without ClearType's colored subpixel fringes.
                _g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                _g.TextContrast = 0;
                _g.InterpolationMode = InterpolationMode.Bilinear;
                GlassLegibilityShadow = false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Copies the current layered surface to a destination bitmap (fast backdrop cache).
        // The backdrop cache bitmap is reused frame after frame, so its Graphics is
        // reused too: creating one per copy was pure garbage.
        private Bitmap _copyGraphicsFor;
        private Graphics _copyGraphics;

        public bool CopySurfaceTo(Bitmap dest)
        {
            if (_managedSurface == null || dest == null || dest.Width != _surfaceW || dest.Height != _surfaceH) return false;
            try
            {
                if (_copyGraphics == null || !ReferenceEquals(_copyGraphicsFor, dest))
                {
                    _copyGraphics?.Dispose();
                    _copyGraphicsFor = dest;
                    _copyGraphics = Graphics.FromImage(dest);
                    _copyGraphics.CompositingMode = CompositingMode.SourceCopy;
                }
                _copyGraphics.DrawImage(_managedSurface,
                    new Rectangle(0, 0, dest.Width, dest.Height),
                    new Rectangle(0, 0, _managedSurface.Width, _managedSurface.Height),
                    GraphicsUnit.Pixel);
                return true;
            }
            catch { return false; }
        }

        // Copies the current layered surface to a PNG (test/preview hook).
        public bool SaveSurfacePng(string path)
        {
            try
            {
                if (_managedSurface == null || _surfaceW <= 0 || _surfaceH <= 0) return false;
                using var copy = new Bitmap(_surfaceW, _surfaceH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(copy))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(_managedSurface, 0, 0);
                }
                copy.Save(path, ImageFormat.Png);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void EndLayeredFrame(IntPtr hwnd, Point windowScreenPos, byte globalAlpha = 255)
        {
            EndLayeredFrameChecked(hwnd, windowScreenPos, globalAlpha);
        }

        // Sub-pixel 256-level antialiased Skia DstIn alpha mask directly on the layered DIB bits.
        // Replaces GDI+ Graphics.SetClip(GraphicsPath) which is 1-bit aliased and creates jagged pixels on curves.
        public void ApplyAntialiasedSkiaPathMask(SKPath dipPath)
        {
            if (_g == null || _dibBits == IntPtr.Zero || dipPath == null || _surfaceW <= 0 || _surfaceH <= 0) return;
            try
            {
                _g.Flush(FlushIntention.Flush);
                var info = new SKImageInfo(_surfaceW, _surfaceH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info, _dibBits, _surfaceW * 4);
                if (surface == null) return;
                SKCanvas canvas = surface.Canvas;
                canvas.Save();
                canvas.Scale(_dpiScale, _dpiScale);
                // Invert the path and erase everything outside it with DstOut (dst * (1 - srcA)).
                // Pixels outside become 0x00000000 (no box!), pixels inside stay untouched, and
                // boundary pixels get exact 256-level sub-pixel antialiasing.
                using var invPath = new SKPath(dipPath) { FillType = SKPathFillType.InverseWinding };
                using var paint = new SKPaint
                {
                    Color = SKColors.White,
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    BlendMode = SKBlendMode.DstOut
                };
                canvas.DrawPath(invPath, paint);
                canvas.Restore();
                canvas.Flush();
            }
            catch { }
        }

        // Sub-pixel antialiased Skia gradient stroke directly on the layered DIB bits (for macOS specular glass rims).
        public void StrokeAntialiasedSkiaPath(SKPath dipPath, float strokeWidth, Color topColor, Color bottomColor, float gradTopY, float gradBottomY)
        {
            if (_g == null || _dibBits == IntPtr.Zero || dipPath == null || _surfaceW <= 0 || _surfaceH <= 0) return;
            try
            {
                _g.Flush(FlushIntention.Flush);
                var info = new SKImageInfo(_surfaceW, _surfaceH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info, _dibBits, _surfaceW * 4);
                if (surface == null) return;
                SKCanvas canvas = surface.Canvas;
                canvas.Save();
                canvas.Scale(_dpiScale, _dpiScale);
                var skTop = new SKColor(topColor.R, topColor.G, topColor.B, topColor.A);
                var skBot = new SKColor(bottomColor.R, bottomColor.G, bottomColor.B, bottomColor.A);
                using var shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, gradTopY),
                    new SKPoint(0, gradBottomY),
                    new[] { skTop, skBot },
                    SKShaderTileMode.Clamp);
                using var paint = new SKPaint
                {
                    Shader = shader,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = strokeWidth,
                    StrokeCap = SKStrokeCap.Round,
                    StrokeJoin = SKStrokeJoin.Round
                };
                canvas.DrawPath(dipPath, paint);
                canvas.Restore();
                canvas.Flush();
            }
            catch { }
        }

        public bool EndLayeredFrameChecked(IntPtr hwnd, Point windowScreenPos, byte globalAlpha = 255)
        {
            if (_g == null || _memDc == IntPtr.Zero) return false;
            try
            {
                _g.Flush(FlushIntention.Flush);
                if (hwnd != IntPtr.Zero && Win32Layered.IsWindow(hwnd))
                {
                    IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
                    if (screenDc != IntPtr.Zero)
                    {
                        var size = new Win32Layered.SIZE { cx = _surfaceW, cy = _surfaceH };
                        var srcPt = new Win32Layered.POINT { x = 0, y = 0 };
                        var dstPt = new Win32Layered.POINT { x = windowScreenPos.X, y = windowScreenPos.Y };
                        var blend = new Win32Layered.BLENDFUNCTION
                        {
                            BlendOp = 0, // AC_SRC_OVER
                            BlendFlags = 0,
                            SourceConstantAlpha = globalAlpha,
                            AlphaFormat = 1 // AC_SRC_ALPHA
                        };

                        bool ok = Win32Layered.UpdateLayeredWindow(hwnd, screenDc, ref dstPt, ref size, _memDc, ref srcPt, 0, ref blend, 2);
                        Win32Layered.ReleaseDC(IntPtr.Zero, screenDc);
                        return ok;
                    }
                }
            }
            catch { }
            return false;
        }

        // ====================================================================
        // Exact Notch & Floating Island GraphicsPath Builder
        // ====================================================================
        public GraphicsPath CreateIslandOrNotchPath(
            float left, float top, float width, float height,
            float cornerRadius, float notchFactor01, EdgePlacement edge)
        {
            left   = SpringPresets.SnapDipToWholePixel(left, _dpiScale);
            top    = SpringPresets.SnapDipToWholePixel(top, _dpiScale);
            width  = Math.Max(8.0f, SpringPresets.SnapDipToWholePixel(width, _dpiScale));
            height = Math.Max(8.0f, SpringPresets.SnapDipToWholePixel(height, _dpiScale));

            var path = new GraphicsPath();
            float r = Math.Clamp(cornerRadius, 2.0f, Math.Min(width * 0.5f, height * 0.5f));
            float d = r * 2.0f;
            float n = Math.Clamp(notchFactor01, 0.0f, 1.0f);

            if (edge == EdgePlacement.TopCenter && n > 0.5f)
            {
                float right = left + width;
                float bottom = top + height;

                // Slim idling strip (height <= 16 DIP): draw ONE single, silky-smooth flowing S-curve
                // contour from the top bezel into a gentle rounded bottom (zero self-intersecting double lines!).
                if (height <= 16.0f)
                {
                    float shoulder = Math.Clamp(height * 1.15f, 6.0f, 16.0f);
                    float curveIn = Math.Clamp(height * 0.65f, 3.5f, 10.0f);
                    float xL = left - shoulder;
                    float xR = right + shoulder;
                    path.StartFigure();
                    path.AddLine(xL, top, xR, top);
                    // Right flowing concave-to-convex S-curve down to bottom edge
                    path.AddBezier(
                        xR, top,
                        xR - shoulder * 0.45f, top,
                        right + curveIn * 0.2f, bottom,
                        right - curveIn, bottom);
                    // Smooth flat bottom span
                    path.AddLine(right - curveIn, bottom, left + curveIn, bottom);
                    // Left flowing convex-to-concave S-curve back up to top bezel
                    path.AddBezier(
                        left + curveIn, bottom,
                        left - curveIn * 0.2f, bottom,
                        xL + shoulder * 0.45f, top,
                        xL, top);
                    path.CloseFigure();
                }
                else
                {
                    // Clamp concave flare strictly to <= (height - r) so top ears never collide with bottom corners
                    float maxFlare = Math.Max(0.0f, height - r - 0.5f);
                    float flare = Math.Min(DipMetrics.FlareR * ((n - 0.5f) * 2.0f), maxFlare);
                    if (flare > 1.0f)
                    {
                        float fd = flare * 2.0f;
                        path.AddArc(left - fd, top, fd, fd, 270, 90);
                        path.AddArc(left, bottom - d, d, d, 180, -90);
                        path.AddArc(right - d, bottom - d, d, d, 90, -90);
                        path.AddArc(right, top, fd, fd, 180, 90);
                    }
                    else
                    {
                        path.AddLine(left, top, left, bottom - r);
                        path.AddArc(left, bottom - d, d, d, 180, -90);
                        path.AddArc(right - d, bottom - d, d, d, 90, -90);
                        path.AddLine(right, bottom - r, right, top);
                    }
                    path.CloseFigure();
                }
            }
            else
            {
                path.AddArc(left, top, d, d, 180, 90);
                path.AddArc(left + width - d, top, d, d, 270, 90);
                path.AddArc(left + width - d, top + height - d, d, d, 0, 90);
                path.AddArc(left, top + height - d, d, d, 90, 90);
                path.CloseFigure();
            }
            return path;
        }

        public GraphicsPath CreateBottomTaskbarNotchPath(
            float left, float top, float width, float height, float cornerRadius)
        {
            left   = SpringPresets.SnapDipToWholePixel(left, _dpiScale);
            top    = SpringPresets.SnapDipToWholePixel(top, _dpiScale);
            width  = Math.Max(16.0f, SpringPresets.SnapDipToWholePixel(width, _dpiScale));
            height = Math.Max(12.0f, SpringPresets.SnapDipToWholePixel(height, _dpiScale));

            var path = new GraphicsPath();
            float r = Math.Clamp(cornerRadius, 6.0f, Math.Min(width * 0.4f, height * 0.72f));
            float d = r * 2.0f;
            float flare = Math.Min(16.0f, left);
            float bottom = top + height;
            float right = left + width;

            if (flare >= 2.0f)
            {
                float fd = flare * 2.0f;
                path.AddArc(left - fd, bottom - fd, fd, fd, 90, -90);
                path.AddArc(left, top, d, d, 180, 90);
                path.AddArc(right - d, top, d, d, 270, 90);
                path.AddArc(right, bottom - fd, fd, fd, 180, -90);
            }
            else
            {
                path.AddArc(left, top, d, d, 180, 90);
                path.AddArc(right - d, top, d, d, 270, 90);
                path.AddLine(right, top + r, right, bottom);
                path.AddLine(right, bottom, left, bottom);
            }
            path.CloseFigure();
            return path;
        }

        // ====================================================================
        // SkiaSharp Liquid Glass Renderer (SKRuntimeEffect SkSL + SKImageFilter)
        // Delegates to SkiaLiquidGlass for full-resolution squircle SDF lens
        // refraction, chromatic rim dispersion, micro-grain, and Gaussian blur.
        // ====================================================================
        public bool RenderLiquidGlassBackdrop(
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx, bool isCandyGlass)
            => RenderLiquidGlassBackdrop(screenRect, dipX, dipY, dipW, dipH, blurRadiusPx,
                isCandyGlass ? SurfaceTheme.CandyGlass : SurfaceTheme.LiquidGlass, -1.0f);

        public bool RenderLiquidGlassBackdrop(
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx, SurfaceTheme surfaceTheme,
            float cornerRadiusPx = -1.0f,
            float topNotchFlarePx = 0.0f,
            float cornerSheen = 1.0f,
            float reuseWithoutCaptureMs = 0.0f,
            float minRefreshIntervalMs = 0.0f)
        {
            if (_g == null) return false;
            bool ok = _skiaGlass.Render(_g, screenRect, dipX, dipY, dipW, dipH, blurRadiusPx, surfaceTheme, cornerRadiusPx, topNotchFlarePx, cornerSheen, reuseWithoutCaptureMs, minRefreshIntervalMs);
            BackdropVariance = _skiaGlass.LastVariance;
            BackdropOutputHash = _skiaGlass.LastOutputHash;
            if (ok) BackdropLuminance = _skiaGlass.LastAverageLuminance;
            return ok;
        }

        public bool RenderWidgetGlassBackdrop(
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx, float cornerSheen = 1.0f)
        {
            if (_g == null) return false;
            bool ok = _skiaGlass.RenderWidgetGlass(_g, screenRect, dipX, dipY, dipW, dipH, blurRadiusPx, cornerSheen);
            if (ok) BackdropLuminance = _skiaGlass.LastAverageLuminance;
            return ok;
        }

        // Pure frosted blur backdrop (for Settings window: no LiquidGlass refraction or edge glow)
        public bool RenderBlurBackdrop(
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx, Color tintOverlay)
        {
            if (_g == null) return false;
            bool ok = _skiaGlass.RenderBlurOnly(_g, screenRect, dipX, dipY, dipW, dipH, blurRadiusPx, tintOverlay);
            if (ok) BackdropLuminance = _skiaGlass.LastAverageLuminance;
            return ok;
        }

        // Apple iOS 26 / macOS Liquid Glass adaptive legibility veil:
        // Keeps glass crystal clear over dark backgrounds, and smoothly increases a protective
        // dark frosted smoke layer as the background behind the glass gets lighter/white so
        // white text always hits high contrast without losing blur or refraction.
        public void ApplyAdaptiveGlassLegibilityScrim(RectangleF rect, float radius, SurfaceTheme surfaceTheme, int minAlpha = 26, int maxAlpha = 176)
        {
            if (_g == null) return;
            float lum = Math.Clamp(BackdropLuminance, 0.0f, 1.0f);
            // Smooth curve: stays ultra-clear on dark (<0.28), ramps up decisively on bright/white (>0.45)
            float t = Math.Clamp((lum - 0.22f) / 0.68f, 0.0f, 1.0f);
            float smooth = t * t * (3.0f - 2.0f * t);
            int alpha = (int)MathF.Round(minAlpha + (maxAlpha - minAlpha) * smooth);
            Color veil = surfaceTheme == SurfaceTheme.CandyGlass
                ? Color.FromArgb(alpha, 26, 10, 24)
                : Color.FromArgb(alpha, 10, 11, 15);
            FillRoundedRect(rect, radius, veil);
            GlassLegibilityShadow = true;
        }
        // ====================================================================
        // Soft Themes Particle Ambience (RosÃ©, Lavender, Peach, Sakura)
        // ====================================================================
        public void RenderThemeAmbience(SurfaceTheme theme, float left, float top, float width, float height, float timeSec, float intensity = 1.0f)
        {
            if (_g == null) return;
            intensity = Math.Clamp(intensity, 0.0f, 1.0f);
            if (intensity <= 0.02f) return;
            if (theme == SurfaceTheme.Rose)
            {
                for (int i = 0; i < 9; ++i)
                {
                    float seed = i * 1.37f;
                    float phase = (timeSec * (0.14f + (i % 3) * 0.04f) + seed) % 1.0f;
                    float hx = left + width * (0.10f + 0.80f * ((i * 0.6180339f) % 1.0f)) + MathF.Sin(timeSec * 1.4f + seed) * 5.0f;
                    float hy = top + height * (1.05f - phase * 1.10f);
                    int alpha = Math.Clamp((int)(MathF.Sin(phase * MathF.PI) * 110.0f * intensity), 0, 255);
                    if (alpha <= 1) continue;
                    FillCircle(hx, hy, 3.2f + (i % 3), Color.FromArgb(alpha, 255, 143, 177));
                }
            }
            else if (theme == SurfaceTheme.Lavender)
            {
                for (int i = 0; i < 16; ++i)
                {
                    float sx = left + width * (0.06f + 0.88f * ((i * 0.754877f) % 1.0f));
                    float sy = top + height * (0.12f + 0.78f * ((i * 0.569840f) % 1.0f));
                    float twinkle = 0.5f + 0.5f * MathF.Sin(timeSec * (2.2f + (i % 4) * 0.6f) + i * 1.9f);
                    int alpha = Math.Clamp((int)((0.12f + twinkle * 0.48f) * 255.0f * intensity), 0, 255);
                    if (alpha <= 1) continue;
                    float r = 2.0f + twinkle * 2.2f;
                    Color col = (i % 2 == 0) ? Color.FromArgb(alpha, 239, 237, 232) : Color.FromArgb(alpha, 195, 166, 255);
                    DrawLine(sx - r, sy, sx + r, sy, col, 1.2f);
                    DrawLine(sx, sy - r, sx, sy + r, col, 1.2f);
                }
            }
            else if (theme == SurfaceTheme.Peach)
            {
                for (int i = 0; i < 7; ++i)
                {
                    float seed = i * 2.1f;
                    float ox = left + width * (0.12f + 0.76f * ((i * 0.618f) % 1.0f)) + MathF.Sin(timeSec * 0.6f + seed) * 14.0f;
                    float oy = top + height * (0.20f + 0.60f * ((i * 0.414f) % 1.0f)) + MathF.Cos(timeSec * 0.5f + seed) * 9.0f;
                    float rad = 14.0f + (i % 3) * 8.0f;
                    Color col = (i % 2 == 0)
                        ? Color.FromArgb((int)(30 * intensity), 255, 179, 138)
                        : Color.FromArgb((int)(25 * intensity), 255, 214, 168);
                    FillCircle(ox, oy, rad, col);
                }
            }
            else if (theme == SurfaceTheme.Sakura)
            {
                for (int i = 0; i < 11; ++i)
                {
                    float seed = i * 1.19f;
                    float phase = (timeSec * (0.12f + (i % 4) * 0.03f) + seed) % 1.0f;
                    float px = left + width * (((i * 0.618f) + phase * 0.25f) % 1.0f) + MathF.Sin(timeSec * 1.5f + seed) * 6.0f;
                    float py = top + height * phase;
                    int alpha = Math.Clamp((int)(MathF.Sin(phase * MathF.PI) * 112.0f * intensity), 0, 255);
                    if (alpha <= 1) continue;
                    FillRoundedRect(new RectangleF(px - 3.5f, py - 2.0f, 7.0f, 4.0f), 2.0f, Color.FromArgb(alpha, 255, 196, 210));
                }
            }
        }

        // No session, no backdrop: the guard sits on the entry point so no caller
        // can paint an album gradient from empty media state.
        // The hero demo's music backdrop (IslandRenderer.Music.cs): the cover squeezed
        // Cached dominant + secondary vibrant colors extracted from the active album art.
        private Image _albumColorSource;
        private Color _albumDomColor = Color.FromArgb(255, 34, 62, 92);
        private Color _albumSecColor = Color.FromArgb(255, 14, 18, 26);

        private static (Color Dom, Color Sec) ExtractDominantVibrantColor(Image img, Color fallbackDom, Color fallbackSec)
        {
            if (img == null) return (fallbackDom, fallbackSec);
            try
            {
                using var thumb = new Bitmap(24, 24);
                using (var sg = Graphics.FromImage(thumb))
                {
                    sg.InterpolationMode = InterpolationMode.Bilinear;
                    sg.DrawImage(img, 0, 0, 24, 24);
                }

                // 12-hue-bucket weighted vote favoring saturated, mid-luminance pixels
                double[] rSum = new double[12], gSum = new double[12], bSum = new double[12], wSum = new double[12];
                double allR = 0, allG = 0, allB = 0, allW = 0;

                for (int y = 2; y < 22; y++)
                {
                    for (int x = 2; x < 22; x++)
                    {
                        Color c = thumb.GetPixel(x, y);
                        float rf = c.R / 255f, gf = c.G / 255f, bf = c.B / 255f;
                        float max = MathF.Max(rf, MathF.Max(gf, bf));
                        float min = MathF.Min(rf, MathF.Min(gf, bf));
                        float delta = max - min;
                        float lum = (max + min) * 0.5f;
                        float sat = delta < 0.001f ? 0f : delta / (1f - MathF.Abs(2f * lum - 1f));

                        double baseW = 0.25 + sat * sat * 3.0;
                        if (lum < 0.10f || lum > 0.92f) baseW *= 0.25;
                        allR += c.R * baseW; allG += c.G * baseW; allB += c.B * baseW; allW += baseW;

                        if (sat > 0.14f && lum >= 0.12f && lum <= 0.88f)
                        {
                            float hue;
                            if (max == rf) hue = ((gf - bf) / delta) % 6f;
                            else if (max == gf) hue = (bf - rf) / delta + 2f;
                            else hue = (rf - gf) / delta + 4f;
                            hue *= 60f;
                            if (hue < 0f) hue += 360f;
                            int bucket = Math.Clamp((int)(hue / 30f), 0, 11);
                            double w = sat * sat * (1.0 - Math.Abs(lum - 0.5) * 0.7);
                            rSum[bucket] += c.R * w;
                            gSum[bucket] += c.G * w;
                            bSum[bucket] += c.B * w;
                            wSum[bucket] += w;
                        }
                    }
                }

                int best = -1;
                double bestW = 0;
                for (int i = 0; i < 12; i++)
                {
                    if (wSum[i] > bestW) { bestW = wSum[i]; best = i; }
                }

                Color dom;
                if (best >= 0 && bestW > 0.05)
                {
                    dom = Color.FromArgb(255,
                        Math.Clamp((int)(rSum[best] / bestW), 0, 255),
                        Math.Clamp((int)(gSum[best] / bestW), 0, 255),
                        Math.Clamp((int)(bSum[best] / bestW), 0, 255));
                }
                else if (allW > 0.01)
                {
                    dom = Color.FromArgb(255,
                        Math.Clamp((int)(allR / allW), 0, 255),
                        Math.Clamp((int)(allG / allW), 0, 255),
                        Math.Clamp((int)(allB / allW), 0, 255));
                }
                else
                {
                    dom = fallbackDom;
                }

                // Deepened companion shade so the wash melts smoothly into the obsidian card
                Color sec = Color.FromArgb(255,
                    Math.Clamp((int)(dom.R * 0.24f) + 6, 8, 64),
                    Math.Clamp((int)(dom.G * 0.24f) + 6, 8, 64),
                    Math.Clamp((int)(dom.B * 0.24f) + 8, 10, 72));
                return (dom, sec);
            }
            catch
            {
                return (fallbackDom, fallbackSec);
            }
        }

        private Bitmap _albumBlurBitmap;
        private Image _albumBlurSource;

        private Bitmap GetOrBuildBlurredAlbumArt(Image src)
        {
            if (src == null) return null;
            if (ReferenceEquals(_albumBlurSource, src) && _albumBlurBitmap != null) return _albumBlurBitmap;
            _albumBlurSource = src;
            try
            {
                const int sz = 128;
                using var scaled = new Bitmap(sz, sz, PixelFormat.Format32bppPArgb);
                using (var sg = Graphics.FromImage(scaled))
                {
                    sg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    sg.DrawImage(src, 0, 0, sz, sz);
                }

                var outBmp = new Bitmap(sz, sz, PixelFormat.Format32bppPArgb);
                BitmapData srcBd = scaled.LockBits(new Rectangle(0, 0, sz, sz), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                BitmapData dstBd = outBmp.LockBits(new Rectangle(0, 0, sz, sz), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    var info = new SkiaSharp.SKImageInfo(sz, sz, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
                    using var skRaw = SkiaSharp.SKImage.FromPixels(info, srcBd.Scan0, srcBd.Stride);
                    using var skSurf = SkiaSharp.SKSurface.Create(info, dstBd.Scan0, dstBd.Stride);
                    // saturate(1.7) + smooth Gaussian blur matching the reference island.js
                    float[] sat17 =
                    {
                        1.55f, -0.50f, -0.05f, 0f, 0f,
                       -0.15f,  1.20f, -0.05f, 0f, 0f,
                       -0.15f, -0.50f,  1.65f, 0f, 0f,
                        0f,     0f,     0f,    1f, 0f
                    };
                    using var cf = SkiaSharp.SKColorFilter.CreateColorMatrix(sat17);
                    using var bf = SkiaSharp.SKImageFilter.CreateBlur(9.5f, 9.5f);
                    using var p = new SkiaSharp.SKPaint { ColorFilter = cf, ImageFilter = bf };
                    skSurf.Canvas.Clear(SkiaSharp.SKColors.Black);
                    skSurf.Canvas.DrawImage(skRaw, 0, 0, p);
                    skSurf.Flush();
                }
                finally
                {
                    scaled.UnlockBits(srcBd);
                    outBmp.UnlockBits(dstBd);
                }

                _albumBlurBitmap?.Dispose();
                _albumBlurBitmap = outBmp;
                return _albumBlurBitmap;
            }
            catch
            {
                return null;
            }
        }

        public void RenderAlbumBackdrop(
            MediaSessionState media, float left, float top, float width, float height,
            float bgK = 1.0f, float timeSec = 0.0f, bool expandedRibbed = true)
        {
            if (_g == null || media == null || !media.HasSession) return;
            float a = Math.Clamp(bgK, 0.0f, 1.0f);
            if (a <= 0.003f || width <= 2 || height <= 2) return;

            if (media.AlbumArt != null)
            {
                if (!ReferenceEquals(_albumColorSource, media.AlbumArt))
                {
                    var (d, s) = ExtractDominantVibrantColor(media.AlbumArt, media.DominantColor, media.SecondaryColor);
                    _albumDomColor = d;
                    _albumSecColor = s;
                    _albumColorSource = media.AlbumArt;
                }
            }
            else
            {
                _albumColorSource = null;
                _albumDomColor = media.DominantColor;
                _albumSecColor = media.SecondaryColor;
            }

            Bitmap blurArt = media.AlbumArt != null ? GetOrBuildBlurredAlbumArt(media.AlbumArt) : null;
            var prevInterp = _g.InterpolationMode;
            _g.InterpolationMode = InterpolationMode.HighQualityBilinear;

            if (blurArt != null && expandedRibbed)
            {
                // Exact reference island.js effect: 6 squeezed/distorted vertical ribbed cover strips
                // swaying gently across the music card background!
                const int cols = 6;
                float sway = MathF.Sin(timeSec / 2.6f) * 0.8f;
                float drawLeft = left - 18.0f;
                float drawTop = top - 10.0f;
                float drawW = width + 36.0f;
                float drawH = height + 20.0f;
                float colW = drawW / cols;
                float srcSliceW = blurArt.Width / (float)cols;

                using var ia = new ImageAttributes();
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = a });
                for (int c = 0; c < cols; ++c)
                {
                    // Each vertical rib squeezes and refracts a slightly shifted band of the album art
                    float ribShift = ((c % 2 == 0) ? 1.0f : -1.0f) * sway * 4.5f;
                    float sx = Math.Clamp(c * srcSliceW * 0.82f + (blurArt.Width * 0.09f) + ribShift, 0.0f, blurArt.Width - srcSliceW * 0.65f);
                    float sw = Math.Min(srcSliceW * 1.15f, blurArt.Width - sx);
                    var dest = new Rectangle(
                        (int)MathF.Floor(drawLeft + c * colW),
                        (int)MathF.Floor(drawTop),
                        (int)MathF.Ceiling(colW) + 1,
                        (int)MathF.Ceiling(drawH));
                    _g.DrawImage(blurArt, dest, sx, 0.0f, sw, blurArt.Height, GraphicsUnit.Pixel, ia);
                }

                // Soft blurred full-cover glow layer on top (alpha 0.42)
                using var iaGlow = new ImageAttributes();
                iaGlow.SetColorMatrix(new ColorMatrix { Matrix33 = 0.42f * a });
                _g.DrawImage(blurArt,
                    new Rectangle((int)drawLeft, (int)drawTop, (int)drawW, (int)drawH),
                    0, 0, blurArt.Width, blurArt.Height, GraphicsUnit.Pixel, iaGlow);

                // Smoothly animated flowing gradient wash + drifting aurora orbs across the Music tab
                Color dom = BoostMusicTint(_albumDomColor);
                Color sec = BoostMusicTint(_albumSecColor);
                float angle = (timeSec * 22.0f) % 360.0f;
                var gradRect = new RectangleF(drawLeft, drawTop, drawW, drawH);
                using (var animGrad = new LinearGradientBrush(
                    gradRect,
                    Color.FromArgb((int)(112 * a), dom.R, dom.G, dom.B),
                    Color.FromArgb((int)(96 * a), sec.R, sec.G, sec.B),
                    angle))
                {
                    _g.FillRectangle(animGrad, gradRect);
                }

                // Two softly drifting radial gradient orbs for living depth
                void DrawAuroraOrb(float cx, float cy, float rx, float ry, Color col, int alpha)
                {
                    var orbRect = new RectangleF(cx - rx, cy - ry, rx * 2.0f, ry * 2.0f);
                    using var path = new GraphicsPath();
                    path.AddEllipse(orbRect);
                    using var pgb = new PathGradientBrush(path)
                    {
                        CenterColor = Color.FromArgb(Math.Clamp((int)(alpha * a), 0, 255), col.R, col.G, col.B),
                        SurroundColors = new[] { Color.FromArgb(0, col.R, col.G, col.B) }
                    };
                    _g.FillPath(pgb, path);
                }
                float orb1X = left + width * (0.28f + 0.24f * MathF.Sin(timeSec * 0.55f));
                float orb1Y = top + height * (0.35f + 0.25f * MathF.Cos(timeSec * 0.43f));
                float orb2X = left + width * (0.72f + 0.22f * MathF.Cos(timeSec * 0.48f));
                float orb2Y = top + height * (0.65f + 0.24f * MathF.Sin(timeSec * 0.39f));
                DrawAuroraOrb(orb1X, orb1Y, width * 0.42f, height * 0.68f, dom, 108);
                DrawAuroraOrb(orb2X, orb2Y, width * 0.40f, height * 0.64f, sec, 96);
            }
            else if (blurArt != null)
            {
                // Resting notch: smooth soft blurred wash of the album art's real colors (NOT plain black!)
                float drawLeft = left - 16.0f;
                float drawTop = top - 8.0f;
                float drawW = width + 32.0f;
                float drawH = height + 16.0f;
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = 0.88f * a });
                _g.DrawImage(blurArt,
                    new Rectangle((int)drawLeft, (int)drawTop, (int)drawW, (int)drawH),
                    0, 0, blurArt.Width, blurArt.Height, GraphicsUnit.Pixel, ia);
            }
            else
            {
                // Fallback when no artwork bitmap exists: smoothly animated dominant-to-secondary gradient wash
                Color dom = BoostMusicTint(_albumDomColor);
                Color sec = BoostMusicTint(_albumSecColor);
                var washRect = new RectangleF(left - 12, top - 8, width + 24, height + 16);
                float angle = expandedRibbed ? ((timeSec * 24.0f) % 360.0f) : 18.0f;
                using var wash = new LinearGradientBrush(
                    washRect,
                    Color.FromArgb((int)(232 * a), dom.R, dom.G, dom.B),
                    Color.FromArgb((int)(224 * a), sec.R, sec.G, sec.B),
                    angle);
                _g.FillRectangle(wash, washRect);
            }
            _g.InterpolationMode = prevInterp;

            // Balanced legibility scrims (matching the reference island.js dark scrims so text & visualizer pop)
            int scrimL = expandedRibbed ? 115 : 88;
            int scrimM = expandedRibbed ? 62 : 52;
            int scrimR = expandedRibbed ? 96 : 82;
            using (var across = new LinearGradientBrush(
                new RectangleF(left - 14, top - 6, width + 28, height + 12), Color.Black, Color.Black, 0f))
            {
                across.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb((int)(scrimL * a), 0, 0, 0), Color.FromArgb((int)(scrimM * a), 0, 0, 0), Color.FromArgb((int)(scrimR * a), 0, 0, 0) },
                    Positions = new[] { 0f, 0.48f, 1f }
                };
                _g.FillRectangle(across, left - 14, top - 6, width + 28, height + 12);
            }
            using (var up = new LinearGradientBrush(
                new RectangleF(left - 14, top + height * 0.45f, width + 28, height * 0.55f + 8), Color.Black, Color.Black, 90f))
            {
                up.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb(0, 0, 0, 0), Color.FromArgb((int)((expandedRibbed ? 118 : 92) * a), 0, 0, 0) },
                    Positions = new[] { 0f, 1f }
                };
                _g.FillRectangle(up, left - 14, top + height * 0.45f, width + 28, height * 0.55f + 8);
            }
        }

        private static Color BoostMusicTint(Color c)
        {
            float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
            float avg = (r + g + b) / 3f;
            // Push saturation up ~1.35x and lift very dark covers so gradient always reads clearly
            r = Math.Clamp(avg + (r - avg) * 1.35f + 0.04f, 0f, 1f);
            g = Math.Clamp(avg + (g - avg) * 1.35f + 0.04f, 0f, 1f);
            b = Math.Clamp(avg + (b - avg) * 1.35f + 0.04f, 0f, 1f);
            return Color.FromArgb(255, (int)(r * 255), (int)(g * 255), (int)(b * 255));
        }

        // ====================================================================
        // Whole-Pixel Snapped Primitives & Typography
        // ====================================================================
        public void FillRoundedRect(RectangleF r, float radius, Color color)
        {
            if (_g == null || r.Width <= 0.5f || r.Height <= 0.5f) return;
            GraphicsPath path = BuildRoundedRectPath(r, radius);
            _paintBrush.Color = ApplyOpacity(color);
            _g.FillPath(_paintBrush, path);
        }

        public void DrawRoundedRect(RectangleF r, float radius, Color color, float strokeWidth = 1.0f)
        {
            if (_g == null || r.Width <= 0.5f || r.Height <= 0.5f) return;
            GraphicsPath path = BuildRoundedRectPath(r, radius);
            _paintPen.Color = ApplyOpacity(color);
            _paintPen.Width = strokeWidth;
            _g.DrawPath(_paintPen, path);
        }

        // Builds into the shared path (reset every call). Callers must finish drawing
        // before invoking another shape primitive - they all do, one shape at a time.
        private GraphicsPath BuildRoundedRectPath(RectangleF r, float radius)
        {
            float x = SpringPresets.SnapDipToWholePixel(r.X, _dpiScale);
            float y = SpringPresets.SnapDipToWholePixel(r.Y, _dpiScale);
            float w = Math.Max(1.0f, SpringPresets.SnapDipToWholePixel(r.Width, _dpiScale));
            float h = Math.Max(1.0f, SpringPresets.SnapDipToWholePixel(r.Height, _dpiScale));
            float rad = Math.Clamp(radius, 0.5f, Math.Min(w * 0.5f, h * 0.5f));
            float d = rad * 2.0f;

            GraphicsPath path = _shapePath;
            path.Reset();
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void FillCircle(float cx, float cy, float radius, Color color)
        {
            if (_g == null || radius <= 0.2f) return;
            _paintBrush.Color = ApplyOpacity(color);
            _g.FillEllipse(_paintBrush, cx - radius, cy - radius, radius * 2.0f, radius * 2.0f);
        }

        // Idle indicator: three dots that breathe and morph between circle,
        // squircle and diamond, exactly the kind of motion the site's HUD uses.
        public void DrawMorphingDots(float rightCenterX, float cy, float timeSec, Color color, int count = 3, float spacing = 6.4f)
        {
            if (_g == null || count <= 0) return;
            float startX = rightCenterX - spacing * (count - 1);
            for (int i = 0; i < count; ++i)
            {
                float phase = (timeSec * 0.9f + i * 0.33f) % 1.0f;
                float breathe = 0.5f - 0.5f * MathF.Cos(phase * MathF.PI * 2.0f);
                float shape = (timeSec * 0.55f + i * 0.21f) % 1.0f; // 0..1 morph cycle
                float radius = 2.0f + breathe * 1.1f;
                float x = startX + i * spacing;
                float y = cy + MathF.Sin(phase * MathF.PI * 2.0f) * 1.2f;
                int alpha = 120 + (int)(breathe * 110.0f);
                Color dot = Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);

                if (shape < 0.33f)
                {
                    FillCircle(x, y, radius, dot);
                }
                else if (shape < 0.66f)
                {
                    float roundness = 0.55f + 0.35f * breathe;
                    FillRoundedRect(new RectangleF(x - radius, y - radius, radius * 2.0f, radius * 2.0f), radius * roundness, dot);
                }
                else
                {
                    // Diamond: square rotated through four points
                    var p = new PointF[]
                    {
                        new PointF(x, y - radius * 1.05f),
                        new PointF(x + radius * 1.05f, y),
                        new PointF(x, y + radius * 1.05f),
                        new PointF(x - radius * 1.05f, y)
                    };
                    _paintBrush.Color = ApplyOpacity(dot);
                    _g.FillPolygon(_paintBrush, p);
                }
            }
        }

        public void DrawCircle(float cx, float cy, float radius, Color color, float strokeWidth = 1.5f)
        {
            if (_g == null || radius <= 0.2f) return;
            _paintPen.Color = ApplyOpacity(color);
            _paintPen.Width = strokeWidth;
            _g.DrawEllipse(_paintPen, cx - radius, cy - radius, radius * 2.0f, radius * 2.0f);
        }

        public void DrawLine(float x1, float y1, float x2, float y2, Color color, float strokeWidth = 1.5f)
        {
            if (_g == null) return;
            _paintPen.Color = ApplyOpacity(color);
            _paintPen.Width = strokeWidth;
            _g.DrawLine(_paintPen,
                SpringPresets.SnapDipToWholePixel(x1, _dpiScale),
                SpringPresets.SnapDipToWholePixel(y1, _dpiScale),
                SpringPresets.SnapDipToWholePixel(x2, _dpiScale),
                SpringPresets.SnapDipToWholePixel(y2, _dpiScale));
        }

        /// <summary>
        /// Width of one line of text in the current draw font, measured with the same GDI+
        /// engine and format that draws it, so a shrink-to-fit decision matches the pixels.
        /// </summary>
        private float MeasureLineWidth(string text, Font font, StringFormat format)
        {
            if (_g == null || string.IsNullOrEmpty(text) || font == null) return 0.0f;
            return _g.MeasureString(text, font, new PointF(0.0f, 0.0f), format).Width;
        }

        public float MeasureTextEndX(string text, RectangleF rect, float fontSizeDip, bool bold = false, bool mono = false)
        {
            if (_g == null || string.IsNullOrEmpty(text)) return rect.X;
            text = Localization.T(text);
            float scale = Math.Clamp(GlobalAppState.Instance.Settings.TextScale, 0.85f, 1.5f);
            float surfaceDpi = _g.DpiY > 1.0f ? _g.DpiY : 96.0f;
            float dipToPoints = UiFonts.IsGeist ? 0.77f : 0.80f;
            float effectiveDip = fontSizeDip < 11.0f ? (fontSizeDip * 1.08f) : fontSizeDip;
            float sz = Math.Max(7.5f, effectiveDip * scale * Math.Clamp(TextScaleMultiplier, 0.72f, 2.2f) * dipToPoints * (96.0f / surfaceDpi));
            int activeFontIdx = GlobalAppState.Instance.Settings.FontIndex;
            var fontKey = (FontIndex: activeFontIdx, Mono: mono, Size: MathF.Round(sz * 10.0f) / 10.0f, Bold: bold);
            if (!_fontCache.TryGetValue(fontKey, out Font font))
            {
                font = UiFonts.Get(fontKey.Size, bold, mono);
                _fontCache[fontKey] = font;
            }
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };
            float w = _g.MeasureString(text, font, int.MaxValue, sf).Width;
            return Math.Min(rect.Right - 2.0f, rect.X + w);
        }

        public void DrawTextStr(
            string text, RectangleF rect, float fontSizeDip, bool bold, Color color,
            bool mono = false, StringAlignment hAlign = StringAlignment.Near,
            StringAlignment vAlign = StringAlignment.Center, bool noWrap = true)
        {
            if (_g == null || string.IsNullOrEmpty(text) || rect.Width <= 1 || rect.Height <= 1) return;
            long textProbeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try { DrawTextStrCore(text, rect, fontSizeDip, bold, color, mono, hAlign, vAlign, noWrap); }
            finally { TextMs += System.Diagnostics.Stopwatch.GetElapsedTime(textProbeStart).TotalMilliseconds; }
        }

        public static double TextMs;

        // Measures rendered text width in DIPs using the EXACT same font/DPI formula as DrawTextStrCore.
        public float MeasureTextDip(string text, float fontSizeDip, bool bold, bool mono = false)
        {
            if (_g == null || string.IsNullOrEmpty(text)) return 0.0f;
            try
            {
                text = Localization.T(text);
                float scale = Math.Clamp(GlobalAppState.Instance.Settings.TextScale, 0.85f, 1.5f);
                float surfaceDpi = _g.DpiY > 1.0f ? _g.DpiY : 96.0f;
                float dipToPoints = UiFonts.IsGeist ? 0.77f : 0.80f;
                float effectiveDip = fontSizeDip < 11.0f ? (fontSizeDip * 1.08f) : fontSizeDip;
                float sz = Math.Max(7.5f, effectiveDip * scale * Math.Clamp(TextScaleMultiplier, 0.72f, 2.2f) * dipToPoints * (96.0f / surfaceDpi));
                using Font f = UiFonts.Get(MathF.Round(sz * 10.0f) / 10.0f, bold, mono, 6.0f);
                using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces };
                return _g.MeasureString(text, f, 2000, fmt).Width;
            }
            catch { return text.Length * fontSizeDip * 0.52f; }
        }

        private void DrawTextStrCore(
            string text, RectangleF rect, float fontSizeDip, bool bold, Color color,
            bool mono, StringAlignment hAlign, StringAlignment vAlign, bool noWrap)
        {
            // Display-language lookup. This is the single choke point for almost every
            // label the app draws, so changing the language shows on the next repaint.
            text = Localization.T(text);
            TextDrawnProbe.Record(text);
            rect = new RectangleF(
                SpringPresets.SnapDipToWholePixel(rect.X, _dpiScale),
                SpringPresets.SnapDipToWholePixel(rect.Y, _dpiScale),
                Math.Max(2.0f, SpringPresets.SnapDipToWholePixel(rect.Width, _dpiScale)),
                Math.Max(2.0f, SpringPresets.SnapDipToWholePixel(rect.Height, _dpiScale)));
            float scale = Math.Clamp(GlobalAppState.Instance.Settings.TextScale, 0.85f, 1.5f);
            // fontSizeDip is DIPs: at 96 DPI one DIP is one pixel, so convert through the
            // surface's real DPI. Without this, text renders 25% larger on a 125% display
            // and every label overflows the DIP box it was measured against.
            float surfaceDpi = _g.DpiY > 1.0f ? _g.DpiY : 96.0f;
            float dipToPoints = UiFonts.IsGeist ? 0.77f : 0.80f;
            // Ensure small secondary labels stay legible and crisp
            // Include active FontIndex in the cache key so switching fonts in Settings updates every surface immediately.
            int activeFontIdx = GlobalAppState.Instance.Settings.FontIndex;
            Font PickFont(float dipSize, float minPoints = 7.5f)
            {
                float effectiveDip = dipSize < 11.0f ? (dipSize * 1.08f) : dipSize;
                float sz = Math.Max(minPoints, effectiveDip * scale * Math.Clamp(TextScaleMultiplier, 0.72f, 2.2f) * dipToPoints * (96.0f / surfaceDpi));
                var key = (FontIndex: activeFontIdx, Mono: mono, Size: MathF.Round(sz * 10.0f) / 10.0f, Bold: bold);
                if (!_fontCache.TryGetValue(key, out Font cachedFont))
                {
                    if (_fontCache.Count >= 96)
                    {
                        foreach (Font cached in _fontCache.Values) cached.Dispose();
                        _fontCache.Clear();
                    }
                    cachedFont = UiFonts.Get(key.Size, bold, mono, 6.0f);
                    _fontCache[key] = cachedFont;
                }
                return cachedFont;
            }

            Font font = PickFont(fontSizeDip);

            var formatKey = (H: hAlign, V: vAlign, NoWrap: noWrap);
            if (!_formatCache.TryGetValue(formatKey, out StringFormat sf))
            {
                sf = new StringFormat
                {
                    Alignment = hAlign,
                    LineAlignment = vAlign,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = noWrap ? StringFormatFlags.NoWrap : 0
                };
                _formatCache[formatKey] = sf;
            }

            // A single-line label steps its size down until it fits its box, in every
            // language. Translated text runs longer than its English source, and some English
            // labels are cramped too (a long file name, a long path), so none of them may be
            // cut off. The measure uses the same StringFormat as the draw, or the two disagree
            // by a few pixels and the last word is clipped. The words themselves never change.
            if (noWrap && rect.Width > 10.0f)
            {
                float fitDip = fontSizeDip;
                float limit = Math.Max(8.0f, rect.Width - 6.0f);
                for (int pass = 0; pass < 6; ++pass)
                {
                    float measured = MeasureLineWidth(text, font, sf);
                    if (measured <= limit || measured < 1.0f) break;
                    // Scale by the real ratio, not a fixed step: Cyrillic width per point is
                    // not linear, so a few passes land on the size that fits.
                    float next = fitDip * (limit / measured) * 0.98f;
                    if (next >= fitDip - 0.15f || next < 5.5f) break;
                    fitDip = next;
                    // The shrink path may go below the normal 7.5 pt legibility floor, which
                    // keeps the base size of every other label unchanged.
                    font = PickFont(fitDip, 5.5f);
                }
            }

            // A self-test needs to know when a single-line label does not fit its box.
            if (TextFitProbe.Enabled && noWrap && rect.Width > 10.0f)
            {
                float measuredWidth = MeasureLineWidth(text, font, sf);
                if (measuredWidth > rect.Width) TextFitProbe.Record(text, rect.Width, measuredWidth);
            }

            Color finalColor = ApplyOpacity(color);
            // GDI+ PixelOffsetMode.HighQuality shifts glyphs by -0.5px, blurring small 8-12pt text
            // on the idle notch and taskbar clock. Use PixelOffsetMode.Default for razor-sharp text.
            var prevPixelOffset = _g.PixelOffsetMode;
            _g.PixelOffsetMode = PixelOffsetMode.Default;
            try
            {
                if (GlassLegibilityShadow && BackdropLuminance > 0.42f && finalColor.A > 20)
                {
                    float textLum = (0.2126f * finalColor.R + 0.7152f * finalColor.G + 0.0722f * finalColor.B) / 255.0f;
                    if (textLum > 0.42f)
                    {
                        // Boost overly faint muted text over bright/white glass backdrops
                        if (finalColor.A < 220)
                        {
                            float boost = Math.Clamp((BackdropLuminance - 0.42f) / 0.45f, 0.0f, 1.0f);
                            int boostedA = Math.Min(255, (int)(finalColor.A + (238 - finalColor.A) * boost * 0.75f));
                            finalColor = Color.FromArgb(boostedA, finalColor.R, finalColor.G, finalColor.B);
                        }
                        // Crisp whole-pixel 1px shadow ONLY on bright/white glass backgrounds
                        int shadowA = (int)Math.Clamp((90 + 100 * BackdropLuminance) * (finalColor.A / 255.0f), 0, 185);
                        if (shadowA > 14)
                        {
                            _paintBrush.Color = Color.FromArgb(shadowA, 0, 0, 0);
                            var shadowRect = new RectangleF(rect.X, rect.Y + 1.0f, rect.Width, rect.Height);
                            _g.DrawString(text, font, _paintBrush, shadowRect, sf);
                        }
                    }
                }
                _paintBrush.Color = finalColor;
                _g.DrawString(text, font, _paintBrush, rect, sf);
            }
            finally
            {
                _g.PixelOffsetMode = prevPixelOffset;
            }
        }

        // Wide letter-spaced uppercase typography (day name, date, "- 11:30 AM -").
        // Each glyph is placed individually because GDI+ has no tracking support.
        public void DrawTrackedText(
            string text, RectangleF rect, float fontSizeDip, bool bold, Color color,
            float trackingDip, StringAlignment hAlign = StringAlignment.Center, bool mono = true)
        {
            if (_g == null || string.IsNullOrEmpty(text) || rect.Width <= 1 || rect.Height <= 1) return;
            text = Localization.T(text);
            float scale = Math.Clamp(GlobalAppState.Instance.Settings.TextScale, 0.85f, 1.5f);
            // fontSizeDip is DIPs: at 96 DPI one DIP is one pixel, so convert through the
            // surface's real DPI. Without this, text renders 25% larger on a 125% display
            // and every label overflows the DIP box it was measured against.
            float surfaceDpi = _g.DpiY > 1.0f ? _g.DpiY : 96.0f;
            float dipToPoints = UiFonts.IsGeist ? 0.77f : 0.80f;
            // Ensure small secondary labels stay legible and crisp
            float effectiveDip = fontSizeDip < 11.0f ? (fontSizeDip * 1.08f) : fontSizeDip;
            float sz = Math.Max(7.5f, effectiveDip * scale * Math.Clamp(TextScaleMultiplier, 0.72f, 2.2f) * dipToPoints * (96.0f / surfaceDpi));
            float tracking = trackingDip * scale;

            int activeFontIdx = GlobalAppState.Instance.Settings.FontIndex;
            var fontKey = (FontIndex: activeFontIdx, Mono: mono, Size: MathF.Round(sz * 10.0f) / 10.0f, Bold: bold);
            if (!_fontCache.TryGetValue(fontKey, out Font font))
            {
                if (_fontCache.Count >= 96)
                {
                    foreach (Font cached in _fontCache.Values) cached.Dispose();
                    _fontCache.Clear();
                }
                font = UiFonts.Get(fontKey.Size, bold, mono);
                _fontCache[fontKey] = font;
            }

            StringFormat sf = StringFormat.GenericTypographic;
            float total = 0.0f;
            float[] widths = new float[text.Length];
            // Tracked text has no trimming of its own, so a label that is wider than its box
            // was simply cut (a date, a short header). Measure, and step the size down until
            // it fits, in every language.
            for (int pass = 0; pass < 4; ++pass)
            {
                // GenericTypographic trims trailing whitespace, so a space would
                // measure as zero and collapse tracked text ('21JANUARY,2023.').
                float spaceWidth = Math.Max(1.0f,
                    _g.MeasureString("i i", font, PointF.Empty, sf).Width -
                    2.0f * _g.MeasureString("i", font, PointF.Empty, sf).Width);
                widths = new float[text.Length];
                total = 0.0f;
                for (int i = 0; i < text.Length; ++i)
                {
                    float glyph = char.IsWhiteSpace(text[i])
                        ? spaceWidth
                        : _g.MeasureString(text[i].ToString(), font, PointF.Empty, sf).Width;
                    widths[i] = glyph + tracking;
                    total += widths[i];
                }
                if (text.Length > 0) total -= tracking;
                if (total <= rect.Width - 2.0f || rect.Width <= 10.0f || total < 1.0f) break;
                float nextSize = Math.Max(5.0f, sz * (rect.Width - 2.0f) / total * 0.98f);
                if (nextSize >= sz - 0.1f) break;
                sz = nextSize;
                fontKey = (FontIndex: activeFontIdx, Mono: mono, Size: MathF.Round(sz * 10.0f) / 10.0f, Bold: bold);
                if (!_fontCache.TryGetValue(fontKey, out font))
                {
                    font = UiFonts.Get(fontKey.Size, bold, mono);
                    _fontCache[fontKey] = font;
                }
            }

            if (TextFitProbe.Enabled && total > rect.Width + 0.5f)
                TextFitProbe.Record(text, rect.Width, total);

            float x = rect.Left + (hAlign switch
            {
                StringAlignment.Center => (rect.Width - total) * 0.5f,
                StringAlignment.Far => rect.Width - total,
                _ => 0.0f
            });
            float lineHeight = _g.MeasureString("Ag", font, PointF.Empty, sf).Height;
            float y = rect.Top + (rect.Height - lineHeight) * 0.5f;

            _paintBrush.Color = ApplyOpacity(color);
            for (int i = 0; i < text.Length; ++i)
            {
                if (text[i] != ' ') _g.DrawString(text[i].ToString(), font, _paintBrush, new PointF(x, y), sf);
                x += widths[i];
            }
        }

        public static double IconMs;

        public void DrawLucideIcon(string iconName, float cx, float cy, float sizeDip, Color color, float strokeWidth = 1.75f)
        {
            if (_g == null) return;
            long iconStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try { DrawLucideIconCore(iconName, cx, cy, sizeDip, color, strokeWidth); }
            finally { IconMs += System.Diagnostics.Stopwatch.GetElapsedTime(iconStart).TotalMilliseconds; }
        }

        private void DrawLucideIconCore(string iconName, float cx, float cy, float sizeDip, Color color, float strokeWidth = 1.75f)
        {
            if (_g == null) return;
            cx = SpringPresets.SnapDipToWholePixel(cx, _dpiScale);
            cy = SpringPresets.SnapDipToWholePixel(cy, _dpiScale);
            float r = sizeDip * 0.5f;
            switch (iconName)
            {
                case "search":
                    DrawCircle(cx - r * 0.12f, cy - r * 0.12f, r * 0.48f, color, strokeWidth);
                    DrawLine(cx + r * 0.22f, cy + r * 0.22f, cx + r * 0.70f, cy + r * 0.70f, color, strokeWidth);
                    break;
                case "music":
                    DrawLine(cx - r * 0.4f, cy + r * 0.4f, cx - r * 0.4f, cy - r * 0.6f, color, strokeWidth);
                    DrawLine(cx + r * 0.55f, cy + r * 0.25f, cx + r * 0.55f, cy - r * 0.75f, color, strokeWidth);
                    DrawLine(cx - r * 0.4f, cy - r * 0.6f, cx + r * 0.55f, cy - r * 0.75f, color, strokeWidth);
                    FillCircle(cx - r * 0.55f, cy + r * 0.45f, r * 0.25f, color);
                    FillCircle(cx + r * 0.36f, cy + r * 0.30f, r * 0.25f, color);
                    break;
                case "globe":
                    DrawCircle(cx, cy, r * 0.80f, color, strokeWidth);
                    DrawLine(cx - r * 0.78f, cy, cx + r * 0.78f, cy, color, strokeWidth * 0.85f);
                    DrawLine(cx, cy - r * 0.78f, cx, cy + r * 0.78f, color, strokeWidth * 0.85f);
                    break;
                case "bell":
                    DrawRoundedRect(new RectangleF(cx - r * 0.55f, cy - r * 0.65f, r * 1.10f, r * 1.0f), r * 0.45f, color, strokeWidth);
                    DrawLine(cx - r * 0.75f, cy + r * 0.35f, cx + r * 0.75f, cy + r * 0.35f, color, strokeWidth);
                    FillCircle(cx, cy + r * 0.68f, r * 0.16f, color);
                    break;
                case "message-circle":
                    DrawCircle(cx, cy - r * 0.05f, r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.35f, cy + r * 0.65f, cx - r * 0.72f, cy + r * 0.82f, color, strokeWidth);
                    break;
                case "folder":
                    DrawRoundedRect(new RectangleF(cx - r * 0.80f, cy - r * 0.40f, r * 1.60f, r * 1.10f), 2.5f, color, strokeWidth);
                    DrawLine(cx - r * 0.78f, cy - r * 0.62f, cx - r * 0.15f, cy - r * 0.62f, color, strokeWidth);
                    break;
                case "clipboard":
                    DrawRoundedRect(new RectangleF(cx - r * 0.60f, cy - r * 0.60f, r * 1.20f, r * 1.40f), 2.5f, color, strokeWidth);
                    FillRoundedRect(new RectangleF(cx - r * 0.30f, cy - r * 0.80f, r * 0.60f, r * 0.35f), 1.5f, color);
                    break;
                case "layout-grid":
                    float s = r * 0.66f, g = r * 0.14f;
                    DrawRoundedRect(new RectangleF(cx - s - g, cy - s - g, s, s), 2.0f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx + g, cy - s - g, s, s), 2.0f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx - s - g, cy + g, s, s), 2.0f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx + g, cy + g, s, s), 2.0f, color, strokeWidth);
                    break;
                case "sliders-horizontal":
                    DrawLine(cx - r * 0.80f, cy - r * 0.45f, cx + r * 0.80f, cy - r * 0.45f, color, strokeWidth);
                    FillCircle(cx - r * 0.25f, cy - r * 0.45f, r * 0.22f, color);
                    DrawLine(cx - r * 0.80f, cy + r * 0.45f, cx + r * 0.80f, cy + r * 0.45f, color, strokeWidth);
                    FillCircle(cx + r * 0.30f, cy + r * 0.45f, r * 0.22f, color);
                    break;
                case "grip-horizontal":
                    for (int row = -1; row <= 1; row += 2)
                        for (int col = -1; col <= 1; ++col)
                            FillCircle(cx + col * r * 0.55f, cy + row * r * 0.32f, r * 0.16f, color);
                    break;
                case "headphones":
                case "mic":
                {
                    // Real Lucide studio microphone: rounded capsule + U-cradle arc + stem + base
                    float capW = r * 0.56f;
                    float capH = r * 0.92f;
                    var capRect = new RectangleF(cx - capW * 0.5f, cy - r * 0.72f, capW, capH);
                    DrawRoundedRect(capRect, capW * 0.5f, color, strokeWidth);
                    using var uPen = new Pen(color, strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    G.DrawArc(uPen, cx - r * 0.52f, cy - r * 0.42f, r * 1.04f, r * 0.90f, 0, 180);
                    DrawLine(cx, cy + r * 0.48f, cx, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.34f, cy + r * 0.78f, cx + r * 0.34f, cy + r * 0.78f, color, strokeWidth);
                    break;
                }
                case "mic-off":
                {
                    float capW = r * 0.56f;
                    float capH = r * 0.92f;
                    var capRect = new RectangleF(cx - capW * 0.5f, cy - r * 0.72f, capW, capH);
                    DrawRoundedRect(capRect, capW * 0.5f, color, strokeWidth);
                    using var uPen = new Pen(color, strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    G.DrawArc(uPen, cx - r * 0.52f, cy - r * 0.42f, r * 1.04f, r * 0.90f, 0, 180);
                    DrawLine(cx, cy + r * 0.48f, cx, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.34f, cy + r * 0.78f, cx + r * 0.34f, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.72f, cy - r * 0.68f, cx + r * 0.72f, cy + r * 0.68f, color, strokeWidth * 1.15f);
                    break;
                }
                case "settings":
                    DrawCircle(cx, cy, r * 0.45f, color, strokeWidth);
                    for (int i = 0; i < 6; ++i)
                    {
                        float a = i * MathF.PI / 3.0f;
                        DrawLine(cx + MathF.Cos(a) * r * 0.50f, cy + MathF.Sin(a) * r * 0.50f,
                                 cx + MathF.Cos(a) * r * 0.84f, cy + MathF.Sin(a) * r * 0.84f, color, strokeWidth);
                    }
                    break;
                case "play":
                    using (var brush = new SolidBrush(color))
                    {
                        _g.FillPolygon(brush, new[]
                        {
                            new PointF(cx - r * 0.45f, cy - r * 0.65f),
                            new PointF(cx + r * 0.68f, cy),
                            new PointF(cx - r * 0.45f, cy + r * 0.65f)
                        });
                    }
                    break;
                case "pause":
                    FillRoundedRect(new RectangleF(cx - r * 0.55f, cy - r * 0.62f, r * 0.38f, r * 1.24f), 1.5f, color);
                    FillRoundedRect(new RectangleF(cx + r * 0.17f, cy - r * 0.62f, r * 0.38f, r * 1.24f), 1.5f, color);
                    break;
                case "skip-back":
                    DrawLine(cx - r * 0.55f, cy - r * 0.55f, cx - r * 0.55f, cy + r * 0.55f, color, strokeWidth);
                    DrawLine(cx + r * 0.55f, cy - r * 0.55f, cx - r * 0.35f, cy, color, strokeWidth);
                    DrawLine(cx - r * 0.35f, cy, cx + r * 0.55f, cy + r * 0.55f, color, strokeWidth);
                    break;
                case "skip-forward":
                    DrawLine(cx + r * 0.55f, cy - r * 0.55f, cx + r * 0.55f, cy + r * 0.55f, color, strokeWidth);
                    DrawLine(cx - r * 0.55f, cy - r * 0.55f, cx + r * 0.35f, cy, color, strokeWidth);
                    DrawLine(cx + r * 0.35f, cy, cx - r * 0.55f, cy + r * 0.55f, color, strokeWidth);
                    break;
                case "heart-filled":
                    FillCircle(cx - r * 0.30f, cy - r * 0.18f, r * 0.34f, color);
                    FillCircle(cx + r * 0.30f, cy - r * 0.18f, r * 0.34f, color);
                    using (var b = new SolidBrush(color))
                    {
                        _g.FillPolygon(b, new[]
                        {
                            new PointF(cx - r * 0.62f, cy - r * 0.05f),
                            new PointF(cx + r * 0.62f, cy - r * 0.05f),
                            new PointF(cx, cy + r * 0.70f)
                        });
                    }
                    break;
                case "heart":
                    DrawCircle(cx, cy, r * 0.55f, color, strokeWidth * 0.85f);
                    break;
                case "palette":
                    DrawCircle(cx, cy, r * 0.78f, color, strokeWidth);
                    FillCircle(cx - r * 0.26f, cy - r * 0.20f, r * 0.14f, color);
                    FillCircle(cx + r * 0.26f, cy - r * 0.20f, r * 0.14f, color);
                    FillCircle(cx, cy + r * 0.26f, r * 0.16f, color);
                    break;
                case "volume":
                case "volume-2":
                case "volume1":
                case "volume-x":
                {
                    using var spkPath = new GraphicsPath();
                    spkPath.AddPolygon(new[]
                    {
                        new PointF(cx - r * 0.72f, cy - r * 0.28f),
                        new PointF(cx - r * 0.36f, cy - r * 0.28f),
                        new PointF(cx - r * 0.04f, cy - r * 0.58f),
                        new PointF(cx - r * 0.04f, cy + r * 0.58f),
                        new PointF(cx - r * 0.36f, cy + r * 0.28f),
                        new PointF(cx - r * 0.72f, cy + r * 0.28f)
                    });
                    using var spkPen = new Pen(ApplyOpacity(color), strokeWidth)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };
                    _g.DrawPath(spkPen, spkPath);
                    if (iconName == "volume-x")
                    {
                        DrawLine(cx + r * 0.26f, cy - r * 0.26f, cx + r * 0.76f, cy + r * 0.26f, color, strokeWidth);
                        DrawLine(cx + r * 0.76f, cy - r * 0.26f, cx + r * 0.26f, cy + r * 0.26f, color, strokeWidth);
                    }
                    else
                    {
                        _g.DrawArc(spkPen, cx + r * 0.00f, cy - r * 0.34f, r * 0.42f, r * 0.68f, -52, 104);
                        if (iconName == "volume-2" || iconName == "volume")
                            _g.DrawArc(spkPen, cx + r * 0.10f, cy - r * 0.60f, r * 0.66f, r * 1.20f, -52, 104);
                    }
                    break;
                }
                case "wifi":
                    using (var wfPen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        float dotY = cy + r * 0.52f;
                        _g.DrawArc(wfPen, cx - r * 0.92f, dotY - r * 1.22f, r * 1.84f, r * 1.84f, 225, 90);
                        _g.DrawArc(wfPen, cx - r * 0.62f, dotY - r * 0.90f, r * 1.24f, r * 1.24f, 225, 90);
                        _g.DrawArc(wfPen, cx - r * 0.34f, dotY - r * 0.58f, r * 0.68f, r * 0.68f, 225, 90);
                    }
                    FillCircle(cx, cy + r * 0.54f, r * 0.13f, color);
                    break;
                case "bluetooth":
                    DrawLine(cx, cy - r * 0.78f, cx, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx, cy - r * 0.78f, cx + r * 0.48f, cy - r * 0.34f, color, strokeWidth);
                    DrawLine(cx + r * 0.48f, cy - r * 0.34f, cx - r * 0.42f, cy + r * 0.34f, color, strokeWidth);
                    DrawLine(cx - r * 0.42f, cy - r * 0.34f, cx + r * 0.48f, cy + r * 0.34f, color, strokeWidth);
                    DrawLine(cx + r * 0.48f, cy + r * 0.34f, cx, cy + r * 0.78f, color, strokeWidth);
                    break;
                case "moon":
                    using (var mnPen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        _g.DrawArc(mnPen, cx - r * 0.65f, cy - r * 0.65f, r * 1.30f, r * 1.30f, 35, 235);
                        _g.DrawArc(mnPen, cx - r * 0.25f, cy - r * 0.68f, r * 1.05f, r * 1.05f, 115, 130);
                    }
                    break;
                case "bell-off":
                    DrawCircle(cx, cy - r * 0.10f, r * 0.48f, color, strokeWidth);
                    DrawLine(cx - r * 0.65f, cy + r * 0.42f, cx + r * 0.65f, cy + r * 0.42f, color, strokeWidth);
                    DrawLine(cx - r * 0.72f, cy - r * 0.72f, cx + r * 0.72f, cy + r * 0.72f, color, strokeWidth);
                    break;
                case "sun":
                    DrawCircle(cx, cy, r * 0.42f, color, strokeWidth);
                    for (int i = 0; i < 8; ++i)
                    {
                        float a = i * MathF.PI / 4.0f;
                        DrawLine(cx + MathF.Cos(a) * r * 0.58f, cy + MathF.Sin(a) * r * 0.58f,
                                 cx + MathF.Cos(a) * r * 0.85f, cy + MathF.Sin(a) * r * 0.85f, color, strokeWidth);
                    }
                    break;
                case "calendar":
                    DrawRoundedRect(new RectangleF(cx - r * 0.75f, cy - r * 0.60f, r * 1.50f, r * 1.35f), 2.5f, color, strokeWidth);
                    DrawLine(cx - r * 0.75f, cy - r * 0.15f, cx + r * 0.75f, cy - r * 0.15f, color, strokeWidth);
                    break;
                case "smartphone":
                    DrawRoundedRect(new RectangleF(cx - r * 0.50f, cy - r * 0.80f, r * 1.00f, r * 1.60f), 2.5f, color, strokeWidth);
                    FillCircle(cx, cy + r * 0.54f, r * 0.12f, color);
                    break;
                case "eye":
                    DrawRoundedRect(new RectangleF(cx - r * 0.85f, cy - r * 0.45f, r * 1.70f, r * 0.90f), r * 0.45f, color, strokeWidth);
                    FillCircle(cx, cy, r * 0.25f, color);
                    break;
                case "maximize":
                {
                    // Diagonal corner-outward fullscreen icon
                    DrawLine(cx + r * 0.16f, cy - r * 0.72f, cx + r * 0.72f, cy - r * 0.72f, color, strokeWidth);
                    DrawLine(cx + r * 0.72f, cy - r * 0.72f, cx + r * 0.72f, cy - r * 0.16f, color, strokeWidth);
                    DrawLine(cx + r * 0.72f, cy - r * 0.72f, cx + r * 0.14f, cy - r * 0.14f, color, strokeWidth);
                    DrawLine(cx - r * 0.16f, cy + r * 0.72f, cx - r * 0.72f, cy + r * 0.72f, color, strokeWidth);
                    DrawLine(cx - r * 0.72f, cy + r * 0.72f, cx - r * 0.72f, cy + r * 0.16f, color, strokeWidth);
                    DrawLine(cx - r * 0.72f, cy + r * 0.72f, cx - r * 0.14f, cy + r * 0.14f, color, strokeWidth);
                    break;
                }
                case "usb":
                {
                    // Classic USB trident vector icon
                    DrawLine(cx, cy + r * 0.72f, cx, cy - r * 0.65f, color, strokeWidth);
                    // Top arrow head
                    DrawLine(cx, cy - r * 0.80f, cx - r * 0.24f, cy - r * 0.48f, color, strokeWidth);
                    DrawLine(cx, cy - r * 0.80f, cx + r * 0.24f, cy - r * 0.48f, color, strokeWidth);
                    // Left branch + circle node
                    DrawLine(cx, cy + r * 0.18f, cx - r * 0.46f, cy - r * 0.12f, color, strokeWidth);
                    DrawLine(cx - r * 0.46f, cy - r * 0.12f, cx - r * 0.46f, cy - r * 0.36f, color, strokeWidth);
                    FillCircle(cx - r * 0.46f, cy - r * 0.42f, r * 0.15f, color);
                    // Right branch + square node
                    DrawLine(cx, cy + r * 0.04f, cx + r * 0.46f, cy - r * 0.24f, color, strokeWidth);
                    FillRoundedRect(new RectangleF(cx + r * 0.32f, cy - r * 0.50f, r * 0.28f, r * 0.28f), 1.0f, color);
                    // Bottom origin circle
                    FillCircle(cx, cy + r * 0.72f, r * 0.18f, color);
                    break;
                }
                case "zap":
                {
                    // Crisp filled lightning bolt for Charging popup
                    var pts = new[]
                    {
                        new PointF(cx + r * 0.12f, cy - r * 0.82f),
                        new PointF(cx - r * 0.52f, cy + r * 0.08f),
                        new PointF(cx - r * 0.04f, cy + r * 0.08f),
                        new PointF(cx - r * 0.16f, cy + r * 0.82f),
                        new PointF(cx + r * 0.52f, cy - r * 0.10f),
                        new PointF(cx + r * 0.04f, cy - r * 0.10f)
                    };
                    using var zb = new SolidBrush(Color.FromArgb(Math.Clamp((int)(color.A * Opacity), 0, 255), color.R, color.G, color.B));
                    G.FillPolygon(zb, pts);
                    break;
                }
                case "discord":
                {
                    // Authentic Discord Clyde vector silhouette with cut-out circular eyes (FillMode.Alternate)
                    float sx = r / 54.0f;
                    float sy = r / 54.0f;
                    PointF P(float vx, float vy) => new PointF(cx + (vx - 63.57f) * sx, cy + (vy - 48.18f) * sy);
                    using var path = new GraphicsPath(FillMode.Alternate);
                    // Outer Clyde silhouette traced from official 127.14 x 96.36 proportions
                    path.StartFigure();
                    path.AddBezier(P(107.7f, 8.07f), P(99.5f, 4.3f), P(90.7f, 1.6f), P(81.5f, 0.0f));
                    path.AddBezier(P(81.5f, 0.0f), P(80.3f, 2.0f), P(79.0f, 4.7f), P(78.1f, 6.8f));
                    path.AddBezier(P(78.1f, 6.8f), P(68.4f, 5.4f), P(58.7f, 5.4f), P(49.1f, 6.8f));
                    path.AddBezier(P(49.1f, 6.8f), P(48.2f, 4.7f), P(46.8f, 2.0f), P(45.6f, 0.0f));
                    path.AddBezier(P(45.6f, 0.0f), P(36.4f, 1.6f), P(27.6f, 4.3f), P(19.4f, 8.1f));
                    path.AddBezier(P(19.4f, 8.1f), P(2.8f, 32.9f), P(-1.7f, 57.1f), P(0.5f, 81.0f));
                    path.AddBezier(P(0.5f, 81.0f), P(11.5f, 89.1f), P(22.1f, 94.0f), P(32.5f, 96.4f));
                    path.AddBezier(P(32.5f, 96.4f), P(35.0f, 92.9f), P(37.2f, 89.2f), P(39.1f, 85.2f));
                    path.AddBezier(P(39.1f, 85.2f), P(35.5f, 83.9f), P(32.0f, 82.2f), P(28.8f, 80.3f));
                    path.AddBezier(P(28.8f, 80.3f), P(29.7f, 79.6f), P(30.5f, 78.9f), P(31.4f, 78.2f));
                    path.AddBezier(P(31.4f, 78.2f), P(52.1f, 87.8f), P(75.0f, 87.8f), P(95.7f, 78.2f));
                    path.AddBezier(P(95.7f, 78.2f), P(96.6f, 78.9f), P(97.4f, 79.6f), P(98.3f, 80.3f));
                    path.AddBezier(P(98.3f, 80.3f), P(95.1f, 82.2f), P(91.6f, 83.9f), P(88.0f, 85.2f));
                    path.AddBezier(P(88.0f, 85.2f), P(89.9f, 89.2f), P(92.1f, 92.9f), P(94.6f, 96.4f));
                    path.AddBezier(P(94.6f, 96.4f), P(105.0f, 94.0f), P(115.6f, 89.1f), P(126.6f, 81.0f));
                    path.AddBezier(P(126.6f, 81.0f), P(129.2f, 53.3f), P(122.2f, 29.3f), P(107.7f, 8.07f));
                    path.CloseFigure();
                    // Left & right eye cutouts
                    float ew = 21.6f * sx;
                    float eh = 23.8f * sy;
                    var le = P(42.45f, 56.3f);
                    var re = P(84.72f, 56.3f);
                    path.AddEllipse(le.X - ew * 0.5f, le.Y - eh * 0.5f, ew, eh);
                    path.AddEllipse(re.X - ew * 0.5f, re.Y - eh * 0.5f, ew, eh);
                    using var discBrush = new SolidBrush(Color.FromArgb(Math.Clamp((int)(color.A * Opacity), 0, 255), color.R, color.G, color.B));
                    G.FillPath(discBrush, path);
                    break;
                }
                case "gamepad":
                    DrawRoundedRect(new RectangleF(cx - r * 0.85f, cy - r * 0.50f, r * 1.70f, r * 1.00f), r * 0.45f, color, strokeWidth);
                    DrawLine(cx - r * 0.45f, cy, cx - r * 0.15f, cy, color, strokeWidth);
                    DrawLine(cx - r * 0.30f, cy - r * 0.15f, cx - r * 0.30f, cy + r * 0.15f, color, strokeWidth);
                    FillCircle(cx + r * 0.38f, cy, r * 0.14f, color);
                    break;
                case "cpu":
                    DrawRoundedRect(new RectangleF(cx - r * 0.55f, cy - r * 0.55f, r * 1.10f, r * 1.10f), 2.0f, color, strokeWidth);
                    DrawLine(cx - r * 0.85f, cy - r * 0.25f, cx - r * 0.55f, cy - r * 0.25f, color, strokeWidth);
                    DrawLine(cx - r * 0.85f, cy + r * 0.25f, cx - r * 0.55f, cy + r * 0.25f, color, strokeWidth);
                    DrawLine(cx + r * 0.55f, cy - r * 0.25f, cx + r * 0.85f, cy - r * 0.25f, color, strokeWidth);
                    DrawLine(cx + r * 0.55f, cy + r * 0.25f, cx + r * 0.85f, cy + r * 0.25f, color, strokeWidth);
                    break;
                case "command":
                {
                    // Apple Command key (âŒ˜): central square + 4 corner loops
                    float lr = r * 0.28f;
                    float off = r * 0.50f;
                    DrawRoundedRect(new RectangleF(cx - off + lr, cy - off + lr, (off - lr) * 2f, (off - lr) * 2f), 0.5f, color, strokeWidth);
                    DrawCircle(cx - off, cy - off, lr, color, strokeWidth);
                    DrawCircle(cx + off, cy - off, lr, color, strokeWidth);
                    DrawCircle(cx - off, cy + off, lr, color, strokeWidth);
                    DrawCircle(cx + off, cy + off, lr, color, strokeWidth);
                    break;
                }
                case "key":
                    DrawCircle(cx - r * 0.35f, cy, r * 0.36f, color, strokeWidth);
                    DrawLine(cx, cy, cx + r * 0.80f, cy, color, strokeWidth);
                    DrawLine(cx + r * 0.55f, cy, cx + r * 0.55f, cy + r * 0.32f, color, strokeWidth);
                    break;
                case "video":
                    DrawRoundedRect(new RectangleF(cx - r * 0.80f, cy - r * 0.52f, r * 1.10f, r * 1.04f), 2.0f, color, strokeWidth);
                    DrawLine(cx + r * 0.30f, cy - r * 0.20f, cx + r * 0.80f, cy - r * 0.45f, color, strokeWidth);
                    DrawLine(cx + r * 0.80f, cy - r * 0.45f, cx + r * 0.80f, cy + r * 0.45f, color, strokeWidth);
                    DrawLine(cx + r * 0.80f, cy + r * 0.45f, cx + r * 0.30f, cy + r * 0.20f, color, strokeWidth);
                    break;
                case "info":
                    DrawCircle(cx, cy, r * 0.80f, color, strokeWidth);
                    FillCircle(cx, cy - r * 0.35f, r * 0.12f, color);
                    DrawLine(cx, cy - r * 0.08f, cx, cy + r * 0.44f, color, strokeWidth);
                    break;
                case "plus":
                    DrawLine(cx - r * 0.55f, cy, cx + r * 0.55f, cy, color, strokeWidth);
                    DrawLine(cx, cy - r * 0.55f, cx, cy + r * 0.55f, color, strokeWidth);
                    break;
                case "check":
                    DrawLine(cx - r * 0.5f, cy + r * 0.02f, cx - r * 0.1f, cy + r * 0.4f, color, strokeWidth);
                    DrawLine(cx - r * 0.1f, cy + r * 0.4f, cx + r * 0.55f, cy - r * 0.4f, color, strokeWidth);
                    break;
                case "chevron-right":
                    DrawLine(cx - r * 0.22f, cy - r * 0.5f, cx + r * 0.3f, cy, color, strokeWidth);
                    DrawLine(cx + r * 0.3f, cy, cx - r * 0.22f, cy + r * 0.5f, color, strokeWidth);
                    break;
                case "chevron-up":
                    DrawLine(cx - r * 0.5f, cy + r * 0.18f, cx, cy - r * 0.32f, color, strokeWidth);
                    DrawLine(cx, cy - r * 0.32f, cx + r * 0.5f, cy + r * 0.18f, color, strokeWidth);
                    break;
                case "shield":
                {
                    var pts = new PointF[]
                    {
                        new(cx, cy - r * 0.85f),
                        new(cx + r * 0.72f, cy - r * 0.52f),
                        new(cx + r * 0.64f, cy + r * 0.22f),
                        new(cx, cy + r * 0.88f),
                        new(cx - r * 0.64f, cy + r * 0.22f),
                        new(cx - r * 0.72f, cy - r * 0.52f)
                    };
                    using var pen = new Pen(color, strokeWidth) { LineJoin = LineJoin.Round };
                    _g.DrawPolygon(pen, pts);
                    break;
                }
                case "chevron-down":
                    DrawLine(cx - r * 0.5f, cy - r * 0.18f, cx, cy + r * 0.32f, color, strokeWidth);
                    DrawLine(cx, cy + r * 0.32f, cx + r * 0.5f, cy - r * 0.18f, color, strokeWidth);
                    break;
                case "camera":
                    DrawRoundedRect(new RectangleF(cx - r * 0.92f, cy - r * 0.55f, r * 1.84f, r * 1.28f), 2.6f, color, strokeWidth);
                    DrawCircle(cx, cy + r * 0.08f, r * 0.33f, color, strokeWidth);
                    DrawLine(cx - r * 0.4f, cy - r * 0.55f, cx - r * 0.24f, cy - r * 0.82f, color, strokeWidth);
                    DrawLine(cx - r * 0.24f, cy - r * 0.82f, cx + r * 0.24f, cy - r * 0.82f, color, strokeWidth);
                    DrawLine(cx + r * 0.24f, cy - r * 0.82f, cx + r * 0.4f, cy - r * 0.55f, color, strokeWidth);
                    break;
                case "scissors":
                    DrawCircle(cx - r * 0.42f, cy + r * 0.48f, r * 0.2f, color, strokeWidth);
                    DrawCircle(cx - r * 0.42f, cy - r * 0.48f, r * 0.2f, color, strokeWidth);
                    DrawLine(cx - r * 0.26f, cy + r * 0.36f, cx + r * 0.5f, cy - r * 0.55f, color, strokeWidth);
                    DrawLine(cx - r * 0.26f, cy - r * 0.36f, cx + r * 0.5f, cy + r * 0.55f, color, strokeWidth);
                    break;
                case "download":
                    DrawLine(cx, cy - r * 0.62f, cx, cy + r * 0.18f, color, strokeWidth);
                    DrawLine(cx - r * 0.36f, cy - r * 0.12f, cx, cy + r * 0.28f, color, strokeWidth);
                    DrawLine(cx + r * 0.36f, cy - r * 0.12f, cx, cy + r * 0.28f, color, strokeWidth);
                    DrawLine(cx - r * 0.55f, cy + r * 0.6f, cx + r * 0.55f, cy + r * 0.6f, color, strokeWidth);
                    break;
                case "upload":
                    DrawLine(cx, cy + r * 0.62f, cx, cy - r * 0.18f, color, strokeWidth);
                    DrawLine(cx - r * 0.36f, cy + r * 0.12f, cx, cy - r * 0.28f, color, strokeWidth);
                    DrawLine(cx + r * 0.36f, cy + r * 0.12f, cx, cy - r * 0.28f, color, strokeWidth);
                    DrawLine(cx - r * 0.55f, cy + r * 0.6f, cx + r * 0.55f, cy + r * 0.6f, color, strokeWidth);
                    break;
                case "trash":
                    DrawLine(cx - r * 0.6f, cy - r * 0.52f, cx + r * 0.6f, cy - r * 0.52f, color, strokeWidth);
                    DrawLine(cx - r * 0.18f, cy - r * 0.72f, cx + r * 0.18f, cy - r * 0.72f, color, strokeWidth);
                    DrawLine(cx - r * 0.45f, cy - r * 0.52f, cx - r * 0.38f, cy + r * 0.62f, color, strokeWidth);
                    DrawLine(cx + r * 0.45f, cy - r * 0.52f, cx + r * 0.38f, cy + r * 0.62f, color, strokeWidth);
                    DrawLine(cx - r * 0.38f, cy + r * 0.62f, cx + r * 0.38f, cy + r * 0.62f, color, strokeWidth);
                    break;
                case "file-text":
                    DrawRoundedRect(new RectangleF(cx - r * 0.45f, cy - r * 0.72f, r * 0.9f, r * 1.44f), 2f, color, strokeWidth);
                    DrawLine(cx - r * 0.2f, cy - r * 0.28f, cx + r * 0.2f, cy - r * 0.28f, color, strokeWidth);
                    DrawLine(cx - r * 0.2f, cy + r * 0.02f, cx + r * 0.2f, cy + r * 0.02f, color, strokeWidth);
                    break;
                case "image":
                    DrawRoundedRect(new RectangleF(cx - r * 0.8f, cy - r * 0.62f, r * 1.6f, r * 1.28f), 2.4f, color, strokeWidth);
                    DrawCircle(cx - r * 0.34f, cy - r * 0.2f, r * 0.16f, color, strokeWidth);
                    DrawLine(cx - r * 0.7f, cy + r * 0.52f, cx - r * 0.08f, cy - r * 0.08f, color, strokeWidth);
                    DrawLine(cx - r * 0.08f, cy - r * 0.08f, cx + r * 0.68f, cy + r * 0.52f, color, strokeWidth);
                    break;
                case "battery":
                    DrawRoundedRect(new RectangleF(cx - r * 0.82f, cy - r * 0.38f, r * 1.5f, r * 0.76f), 2f, color, strokeWidth);
                    DrawLine(cx + r * 0.72f, cy - r * 0.16f, cx + r * 0.72f, cy + r * 0.16f, color, strokeWidth * 1.6f);
                    break;
                case "terminal":
                    DrawRoundedRect(new RectangleF(cx - r * 0.82f, cy - r * 0.62f, r * 1.64f, r * 1.24f), 2.5f, color, strokeWidth);
                    DrawLine(cx - r * 0.46f, cy - r * 0.28f, cx - r * 0.14f, cy, color, strokeWidth);
                    DrawLine(cx - r * 0.14f, cy, cx - r * 0.46f, cy + r * 0.28f, color, strokeWidth);
                    DrawLine(cx + r * 0.08f, cy + r * 0.30f, cx + r * 0.46f, cy + r * 0.30f, color, strokeWidth);
                    break;
                case "github":
                    // GitHub Octocat silhouette (head, pointed ears, shoulders & curled tail)
                    using (var gp = new GraphicsPath())
                    {
                        // Rounded head + ears outline
                        gp.AddArc(cx - r * 0.68f, cy - r * 0.58f, r * 1.36f, r * 1.18f, 155, 230);
                        // Left & right cat ears
                        var earL = new PointF[]
                        {
                            new(cx - r * 0.54f, cy - r * 0.36f),
                            new(cx - r * 0.56f, cy - r * 0.80f),
                            new(cx - r * 0.18f, cy - r * 0.56f)
                        };
                        var earR = new PointF[]
                        {
                            new(cx + r * 0.18f, cy - r * 0.56f),
                            new(cx + r * 0.56f, cy - r * 0.80f),
                            new(cx + r * 0.54f, cy - r * 0.36f)
                        };
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, gp);
                        _g.DrawLines(pen, earL);
                        _g.DrawLines(pen, earR);
                        // Body legs & curled tail
                        DrawLine(cx - r * 0.24f, cy + r * 0.52f, cx - r * 0.24f, cy + r * 0.84f, color, strokeWidth);
                        DrawLine(cx + r * 0.24f, cy + r * 0.52f, cx + r * 0.24f, cy + r * 0.84f, color, strokeWidth);
                        var tail = new PointF[]
                        {
                            new(cx - r * 0.24f, cy + r * 0.68f),
                            new(cx - r * 0.58f, cy + r * 0.72f),
                            new(cx - r * 0.78f, cy + r * 0.44f)
                        };
                        _g.DrawCurve(pen, tail);
                    }
                    break;
                case "chatgpt":
                {
                    // Authentic OpenAI / ChatGPT hexagonal swirl knot icon (6 interlocking rounded petals)
                    float sw = Math.Max(1.05f, strokeWidth * 0.78f);
                    float petalR = r * 0.42f;
                    float dist = r * 0.34f;
                    using var knotPen = new Pen(ApplyOpacity(color), sw)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };
                    for (int k = 0; k < 6; ++k)
                    {
                        float ang = k * (MathF.PI / 3.0f) - MathF.PI / 6.0f;
                        float pcx = cx + MathF.Cos(ang) * dist;
                        float pcy = cy + MathF.Sin(ang) * dist;
                        float deg = ang * (180.0f / MathF.PI);
                        // Outer rounded arc of each interlocking lobe
                        _g.DrawArc(knotPen, pcx - petalR, pcy - petalR, petalR * 2.0f, petalR * 2.0f, deg - 105.0f, 195.0f);
                        // Straight inner chord connecting into the central hexagon
                        float a1 = (deg + 90.0f) * (MathF.PI / 180.0f);
                        float x1 = pcx + MathF.Cos(a1) * petalR;
                        float y1 = pcy + MathF.Sin(a1) * petalR;
                        float x2 = cx + MathF.Cos(ang + MathF.PI * 0.5f) * (r * 0.22f);
                        float y2 = cy + MathF.Sin(ang + MathF.PI * 0.5f) * (r * 0.22f);
                        _g.DrawLine(knotPen, x1, y1, x2, y2);
                    }
                    break;
                }
                case "sparkles":
                    DrawLine(cx - r * 0.22f, cy - r * 0.65f, cx - r * 0.22f, cy - r * 0.15f, color, strokeWidth);
                    DrawLine(cx - r * 0.47f, cy - r * 0.40f, cx + r * 0.03f, cy - r * 0.40f, color, strokeWidth);
                    DrawLine(cx + r * 0.42f, cy - r * 0.05f, cx + r * 0.42f, cy + r * 0.45f, color, strokeWidth);
                    DrawLine(cx + r * 0.17f, cy + r * 0.20f, cx + r * 0.67f, cy + r * 0.20f, color, strokeWidth);
                    DrawCircle(cx + r * 0.24f, cy + r * 0.62f, r * 0.10f, color, strokeWidth);
                    break;
                case "clock":
                    DrawCircle(cx, cy, r * 0.80f, color, strokeWidth);
                    DrawLine(cx, cy, cx, cy - r * 0.46f, color, strokeWidth);
                    DrawLine(cx, cy, cx + r * 0.34f, cy + r * 0.18f, color, strokeWidth);
                    break;
                case "timer":
                    DrawLine(cx - r * 0.24f, cy - r * 0.86f, cx + r * 0.24f, cy - r * 0.86f, color, strokeWidth);
                    DrawLine(cx, cy - r * 0.86f, cx, cy - r * 0.66f, color, strokeWidth);
                    DrawCircle(cx, cy + r * 0.08f, r * 0.72f, color, strokeWidth);
                    DrawLine(cx, cy + r * 0.08f, cx + r * 0.28f, cy - r * 0.22f, color, strokeWidth);
                    break;
                case "cloud-sun":
                    DrawCircle(cx - r * 0.28f, cy - r * 0.28f, r * 0.28f, color, strokeWidth);
                    DrawLine(cx - r * 0.28f, cy - r * 0.80f, cx - r * 0.28f, cy - r * 0.68f, color, strokeWidth);
                    DrawLine(cx - r * 0.80f, cy - r * 0.28f, cx - r * 0.68f, cy - r * 0.28f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx - r * 0.34f, cy - r * 0.04f, r * 1.18f, r * 0.70f), r * 0.35f, color, strokeWidth);
                    break;
                case "check-square":
                    DrawRoundedRect(new RectangleF(cx - r * 0.74f, cy - r * 0.74f, r * 1.48f, r * 1.48f), 2.5f, color, strokeWidth);
                    DrawLine(cx - r * 0.36f, cy + r * 0.02f, cx - r * 0.08f, cy + r * 0.32f, color, strokeWidth);
                    DrawLine(cx - r * 0.08f, cy + r * 0.32f, cx + r * 0.42f, cy - r * 0.28f, color, strokeWidth);
                    break;
                case "users":
                    DrawCircle(cx - r * 0.22f, cy - r * 0.32f, r * 0.28f, color, strokeWidth);
                    using (var ug = new GraphicsPath())
                    {
                        ug.AddArc(cx - r * 0.76f, cy + r * 0.14f, r * 1.08f, r * 0.82f, 180, 180);
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, ug);
                    }
                    DrawCircle(cx + r * 0.42f, cy - r * 0.24f, r * 0.20f, color, strokeWidth);
                    DrawLine(cx + r * 0.62f, cy + r * 0.22f, cx + r * 0.78f, cy + r * 0.56f, color, strokeWidth);
                    break;
                case "quote":
                    DrawRoundedRect(new RectangleF(cx - r * 0.70f, cy - r * 0.48f, r * 0.54f, r * 0.54f), 2.0f, color, strokeWidth);
                    DrawLine(cx - r * 0.16f, cy + r * 0.06f, cx - r * 0.42f, cy + r * 0.54f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx + r * 0.14f, cy - r * 0.48f, r * 0.54f, r * 0.54f), 2.0f, color, strokeWidth);
                    DrawLine(cx + r * 0.68f, cy + r * 0.06f, cx + r * 0.42f, cy + r * 0.54f, color, strokeWidth);
                    break;
                case "hourglass":
                    DrawLine(cx - r * 0.56f, cy - r * 0.78f, cx + r * 0.56f, cy - r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.56f, cy + r * 0.78f, cx + r * 0.56f, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.46f, cy - r * 0.78f, cx + r * 0.46f, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx + r * 0.46f, cy - r * 0.78f, cx - r * 0.46f, cy + r * 0.78f, color, strokeWidth);
                    break;
                case "trending-up":
                    DrawLine(cx - r * 0.78f, cy + r * 0.42f, cx - r * 0.18f, cy - r * 0.18f, color, strokeWidth);
                    DrawLine(cx - r * 0.18f, cy - r * 0.18f, cx + r * 0.18f, cy + r * 0.16f, color, strokeWidth);
                    DrawLine(cx + r * 0.18f, cy + r * 0.16f, cx + r * 0.76f, cy - r * 0.46f, color, strokeWidth);
                    DrawLine(cx + r * 0.36f, cy - r * 0.46f, cx + r * 0.76f, cy - r * 0.46f, color, strokeWidth);
                    DrawLine(cx + r * 0.76f, cy - r * 0.46f, cx + r * 0.76f, cy - r * 0.06f, color, strokeWidth);
                    break;
                case "lock":
                    DrawRoundedRect(new RectangleF(cx - r * 0.62f, cy - r * 0.08f, r * 1.24f, r * 0.90f), 2.5f, color, strokeWidth);
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddArc(cx - r * 0.38f, cy - r * 0.80f, r * 0.76f, r * 0.86f, 180, 180);
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, gp);
                    }
                    FillCircle(cx, cy + r * 0.34f, r * 0.11f, color);
                    break;
                case "island":
                    DrawRoundedRect(new RectangleF(cx - r * 0.88f, cy - r * 0.36f, r * 1.76f, r * 0.72f), r * 0.36f, color, strokeWidth);
                    FillCircle(cx - r * 0.42f, cy, r * 0.14f, color);
                    FillCircle(cx + r * 0.42f, cy, r * 0.12f, color);
                    break;
                case "taskbar":
                    DrawRoundedRect(new RectangleF(cx - r * 0.88f, cy - r * 0.62f, r * 1.76f, r * 1.24f), 2.5f, color, strokeWidth);
                    DrawLine(cx - r * 0.86f, cy + r * 0.24f, cx + r * 0.86f, cy + r * 0.24f, color, strokeWidth);
                    FillCircle(cx - r * 0.42f, cy + r * 0.43f, r * 0.09f, color);
                    FillCircle(cx, cy + r * 0.43f, r * 0.09f, color);
                    FillCircle(cx + r * 0.42f, cy + r * 0.43f, r * 0.09f, color);
                    break;
                case "gauge":
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddArc(cx - r * 0.82f, cy - r * 0.72f, r * 1.64f, r * 1.64f, 155, 230);
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, gp);
                    }
                    DrawLine(cx, cy + r * 0.10f, cx + r * 0.42f, cy - r * 0.34f, color, strokeWidth);
                    FillCircle(cx, cy + r * 0.10f, r * 0.14f, color);
                    break;
                case "radio":
                    FillCircle(cx, cy, r * 0.18f, color);
                    using (var gp = new GraphicsPath())
                    {
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        gp.AddArc(cx - r * 0.52f, cy - r * 0.52f, r * 1.04f, r * 1.04f, -45, 90);
                        _g.DrawPath(pen, gp);
                        gp.Reset();
                        gp.AddArc(cx - r * 0.52f, cy - r * 0.52f, r * 1.04f, r * 1.04f, 135, 90);
                        _g.DrawPath(pen, gp);
                        gp.Reset();
                        gp.AddArc(cx - r * 0.86f, cy - r * 0.86f, r * 1.72f, r * 1.72f, -45, 90);
                        _g.DrawPath(pen, gp);
                        gp.Reset();
                        gp.AddArc(cx - r * 0.86f, cy - r * 0.86f, r * 1.72f, r * 1.72f, 135, 90);
                        _g.DrawPath(pen, gp);
                    }
                    break;
                case "trash-2":
                    DrawLine(cx - r * 0.72f, cy - r * 0.46f, cx + r * 0.72f, cy - r * 0.46f, color, strokeWidth);
                    DrawLine(cx - r * 0.28f, cy - r * 0.74f, cx + r * 0.28f, cy - r * 0.74f, color, strokeWidth);
                    DrawLine(cx - r * 0.28f, cy - r * 0.74f, cx - r * 0.28f, cy - r * 0.46f, color, strokeWidth);
                    DrawLine(cx + r * 0.28f, cy - r * 0.74f, cx + r * 0.28f, cy - r * 0.46f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx - r * 0.54f, cy - r * 0.46f, r * 1.08f, r * 1.24f), 2.0f, color, strokeWidth);
                    DrawLine(cx - r * 0.18f, cy - r * 0.14f, cx - r * 0.18f, cy + r * 0.46f, color, strokeWidth * 0.9f);
                    DrawLine(cx + r * 0.18f, cy - r * 0.14f, cx + r * 0.18f, cy + r * 0.46f, color, strokeWidth * 0.9f);
                    break;
                case "pin":
                    DrawLine(cx, cy + r * 0.22f, cx, cy + r * 0.86f, color, strokeWidth);
                    DrawRoundedRect(new RectangleF(cx - r * 0.46f, cy - r * 0.24f, r * 0.92f, r * 0.46f), 2.0f, color, strokeWidth);
                    DrawLine(cx - r * 0.30f, cy - r * 0.72f, cx + r * 0.30f, cy - r * 0.72f, color, strokeWidth);
                    DrawLine(cx - r * 0.24f, cy - r * 0.72f, cx - r * 0.30f, cy - r * 0.24f, color, strokeWidth);
                    DrawLine(cx + r * 0.24f, cy - r * 0.72f, cx + r * 0.30f, cy - r * 0.24f, color, strokeWidth);
                    break;
                case "refresh-cw":
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddArc(cx - r * 0.72f, cy - r * 0.72f, r * 1.44f, r * 1.44f, -40, 290);
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, gp);
                    }
                    DrawLine(cx + r * 0.56f, cy - r * 0.82f, cx + r * 0.56f, cy - r * 0.34f, color, strokeWidth);
                    DrawLine(cx + r * 0.14f, cy - r * 0.34f, cx + r * 0.56f, cy - r * 0.34f, color, strokeWidth);
                    break;
                case "eye-off":
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddArc(cx - r * 0.84f, cy - r * 0.46f, r * 1.68f, r * 1.06f, 200, 140);
                        gp.AddArc(cx - r * 0.84f, cy - r * 0.60f, r * 1.68f, r * 1.06f, 20, 140);
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, gp);
                    }
                    DrawLine(cx - r * 0.68f, cy - r * 0.68f, cx + r * 0.68f, cy + r * 0.68f, color, strokeWidth);
                    break;
                case "activity":
                    DrawLine(cx - r * 0.86f, cy, cx - r * 0.46f, cy, color, strokeWidth);
                    DrawLine(cx - r * 0.46f, cy, cx - r * 0.20f, cy - r * 0.64f, color, strokeWidth);
                    DrawLine(cx - r * 0.20f, cy - r * 0.64f, cx + r * 0.20f, cy + r * 0.64f, color, strokeWidth);
                    DrawLine(cx + r * 0.20f, cy + r * 0.64f, cx + r * 0.46f, cy, color, strokeWidth);
                    DrawLine(cx + r * 0.46f, cy, cx + r * 0.86f, cy, color, strokeWidth);
                    break;
                case "monitor":
                    DrawRoundedRect(new RectangleF(cx - r * 0.84f, cy - r * 0.64f, r * 1.68f, r * 1.06f), 2.5f, color, strokeWidth);
                    DrawLine(cx, cy + r * 0.42f, cx, cy + r * 0.78f, color, strokeWidth);
                    DrawLine(cx - r * 0.42f, cy + r * 0.78f, cx + r * 0.42f, cy + r * 0.78f, color, strokeWidth);
                    break;
                case "external-link":
                    DrawLine(cx - r * 0.14f, cy - r * 0.56f, cx - r * 0.66f, cy - r * 0.56f, color, strokeWidth);
                    DrawLine(cx - r * 0.66f, cy - r * 0.56f, cx - r * 0.66f, cy + r * 0.66f, color, strokeWidth);
                    DrawLine(cx - r * 0.66f, cy + r * 0.66f, cx + r * 0.56f, cy + r * 0.66f, color, strokeWidth);
                    DrawLine(cx + r * 0.56f, cy + r * 0.66f, cx + r * 0.56f, cy + r * 0.14f, color, strokeWidth);
                    DrawLine(cx + r * 0.12f, cy - r * 0.74f, cx + r * 0.74f, cy - r * 0.74f, color, strokeWidth);
                    DrawLine(cx + r * 0.74f, cy - r * 0.74f, cx + r * 0.74f, cy - r * 0.12f, color, strokeWidth);
                    DrawLine(cx - r * 0.10f, cy + r * 0.10f, cx + r * 0.72f, cy - r * 0.72f, color, strokeWidth);
                    break;
                case "maximize-2":
                    DrawLine(cx + r * 0.22f, cy - r * 0.76f, cx + r * 0.76f, cy - r * 0.76f, color, strokeWidth);
                    DrawLine(cx + r * 0.76f, cy - r * 0.76f, cx + r * 0.76f, cy - r * 0.22f, color, strokeWidth);
                    DrawLine(cx + r * 0.14f, cy - r * 0.14f, cx + r * 0.74f, cy - r * 0.74f, color, strokeWidth);
                    DrawLine(cx - r * 0.22f, cy + r * 0.76f, cx - r * 0.76f, cy + r * 0.76f, color, strokeWidth);
                    DrawLine(cx - r * 0.76f, cy + r * 0.76f, cx - r * 0.76f, cy + r * 0.22f, color, strokeWidth);
                    DrawLine(cx - r * 0.14f, cy + r * 0.14f, cx - r * 0.74f, cy + r * 0.74f, color, strokeWidth);
                    break;
                case "power":
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddArc(cx - r * 0.70f, cy - r * 0.62f, r * 1.40f, r * 1.40f, -55, 290);
                        using var pen = new Pen(ApplyOpacity(color), strokeWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                        _g.DrawPath(pen, gp);
                    }
                    DrawLine(cx, cy - r * 0.84f, cx, cy - r * 0.04f, color, strokeWidth);
                    break;
                default:
                    DrawCircle(cx, cy, r * 0.65f, color, strokeWidth);
                    break;
            }
        }

        public void DrawQrCode(string payload, float left, float top, float sizeDip, Color fgColor, Color bgColor)
        {
            if (_g == null || sizeDip <= 16.0f) return;
            FillRoundedRect(new RectangleF(left, top, sizeDip, sizeDip), 8.0f, bgColor);

            string effectivePayload = string.IsNullOrEmpty(payload) ? "openpixel-deck://pair" : payload;
            QrMatrix qr;
            try
            {
                qr = GetCachedQrMatrix(effectivePayload);
            }
            catch
            {
                return;
            }

            // 4-module quiet zone is required for reliable camera scanning.
            int n = qr.Size;
            float cell = sizeDip / (n + 8.0f);
            using var brush = new SolidBrush(fgColor);
            for (int y = 0; y < n; ++y)
            {
                for (int x = 0; x < n; ++x)
                {
                    if (!qr.Modules[y, x]) continue;
                    float x0 = left + (x + 4) * cell;
                    float y0 = top + (y + 4) * cell;
                    float x1 = left + (x + 5) * cell;
                    float y1 = top + (y + 5) * cell;
                    float rx0 = MathF.Floor(x0), ry0 = MathF.Floor(y0);
                    float rx1 = MathF.Ceiling(x1), ry1 = MathF.Ceiling(y1);
                    _g.FillRectangle(brush, rx0, ry0, Math.Max(1.0f, rx1 - rx0), Math.Max(1.0f, ry1 - ry0));
                }
            }
        }

        // The regions of the frame that was on screen before this one. A click that
        // arrives while the layout is moving (the card grows, the tabs slide) can
        // miss the new regions by a few pixels; it must still reach the icon the
        // user aimed at, so the click falls back to what the user actually saw.
        private readonly List<HitRegion> _hitRegionsPrev = new();

        public void ClearHitRegions()
        {
            _hitRegionsPrev.Clear();
            _hitRegionsPrev.AddRange(_hitRegions);
            _hitRegions.Clear();
        }

        // Read-only view of the hit regions of the last presented frame. The
        // --perf-test benchmark aims its clicks at these exact rectangles, so it
        // clicks the icons the user sees, not a hard-coded guess.
        public IReadOnlyList<HitRegion> HitRegions => _hitRegions;

        public bool SuppressHitRegions { get; set; }

        public void AddHitRegion(string id, RectangleF r, Action onClick, Action<float> onDrag = null, bool verticalDrag = false)
        {
            if (SuppressHitRegions) return;
            _hitRegions.Add(new HitRegion { Id = id, Rect = r, OnClick = onClick, OnDrag = onDrag, VerticalDrag = verticalDrag });
        }

        public bool IsHovered(RectangleF r, float dipX, float dipY) => r.Contains(dipX, dipY);

        // Id of the hit region under the pointer, so a window can tell whether a
        // pointer move actually changed any hover state before repainting.
        public string HoverId(float dipX, float dipY)
        {
            for (int i = _hitRegions.Count - 1; i >= 0; --i)
            {
                if (_hitRegions[i].Rect.Contains(dipX, dipY)) return _hitRegions[i].Id;
            }
            return "";
        }

        public bool TryGetHoverRegion(float dipX, float dipY, out string id, out RectangleF rect)
        {
            for (int i = _hitRegions.Count - 1; i >= 0; --i)
            {
                if (_hitRegions[i].Rect.Contains(dipX, dipY))
                {
                    id = _hitRegions[i].Id;
                    rect = _hitRegions[i].Rect;
                    return true;
                }
            }
            id = "";
            rect = RectangleF.Empty;
            return false;
        }

        public bool DispatchClick(float dipX, float dipY)
        {
            if (DispatchClickIn(_hitRegions, dipX, dipY)) return true;
            // One frame of grace: the children moved under the pointer between the
            // paint and the click, so register it against what was on screen.
            if (DispatchClickIn(_hitRegionsPrev, dipX, dipY)) return true;
            _activeDragId = "";
            return false;
        }

        private bool DispatchClickIn(List<HitRegion> regions, float dipX, float dipY)
        {
            for (int i = regions.Count - 1; i >= 0; --i)
            {
                var hr = regions[i];
                if (!hr.Rect.Contains(dipX, dipY)) continue;
                if (hr.OnDrag != null)
                {
                    _activeDragId = hr.Id;
                    float norm = hr.VerticalDrag
                        ? Math.Clamp(1.0f - (dipY - hr.Rect.Top) / Math.Max(1.0f, hr.Rect.Height), 0.0f, 1.0f)
                        : Math.Clamp((dipX - hr.Rect.Left) / Math.Max(1.0f, hr.Rect.Width), 0.0f, 1.0f);
                    hr.OnDrag(norm);
                    return true;
                }
                if (hr.OnClick != null)
                {
                    hr.OnClick();
                    return true;
                }
            }
            return false;
        }

        public string ActiveDragId => _activeDragId;
        public void ClearActiveDrag() { _activeDragId = ""; }

        public bool DispatchDrag(float dipX, float dipY)
        {
            if (string.IsNullOrEmpty(_activeDragId)) return false;
            for (int i = _hitRegions.Count - 1; i >= 0; --i)
            {
                var hr = _hitRegions[i];
                if (hr.OnDrag != null && hr.Id == _activeDragId)
                {
                    float norm = hr.VerticalDrag
                        ? Math.Clamp(1.0f - (dipY - hr.Rect.Top) / Math.Max(1.0f, hr.Rect.Height), 0.0f, 1.0f)
                        : Math.Clamp((dipX - hr.Rect.Left) / Math.Max(1.0f, hr.Rect.Width), 0.0f, 1.0f);
                    hr.OnDrag(norm);
                    return true;
                }
            }
            return false;
        }

        // Cache the encoded pairing matrix: the Settings window redraws continuously
        // while sliders move and must not re-run Reed-Solomon encoding every frame.
        private static readonly object QrCacheLock = new();
        private static string _cachedQrPayload;
        private static QrMatrix _cachedQrMatrix;

        private static QrMatrix GetCachedQrMatrix(string payload)
        {
            lock (QrCacheLock)
            {
                if (_cachedQrMatrix != null && _cachedQrPayload == payload) return _cachedQrMatrix;
                QrMatrix matrix = QrCodeEncoder.Encode(payload);
                _cachedQrPayload = payload;
                _cachedQrMatrix = matrix;
                return matrix;
            }
        }

        private void ReleaseSurface()
        {
            _g?.Dispose();
            _g = null;
            _managedSurface?.Dispose();
            _managedSurface = null;
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBitmap != IntPtr.Zero) Win32Layered.SelectObject(_memDc, _oldBitmap);
                if (_dibBitmap != IntPtr.Zero) Win32Layered.DeleteObject(_dibBitmap);
                Win32Layered.DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
                _dibBitmap = IntPtr.Zero;
                _oldBitmap = IntPtr.Zero;
                _dibBits = IntPtr.Zero;
            }
            _surfaceW = 0;
            _surfaceH = 0;
        }

        /// <summary>
        /// Releases the layered DIB surface and Skia glass caches when a window is hidden.
        /// BeginLayeredFrame transparently recreates them on the next Show/Render.
        /// </summary>
        private long _lastSurfaceReleaseMs;

        public void TrimIdleMemory()
        {
            _skiaGlass.TrimIdleMemory();
            // Releasing the surface throws away a large buffer that the next frame
            // must build again, and the trimmer asked for it every four seconds.
            // The buffers come back once a minute of quiet, not on every trim.
            long now = Environment.TickCount64;
            if (now - _lastSurfaceReleaseMs < 60000) return;
            _lastSurfaceReleaseMs = now;
            ReleaseSurface();
        }

        public void Dispose()
        {
            _copyGraphics?.Dispose();
            _copyGraphics = null;
            _copyGraphicsFor = null;
            _skiaGlass.Dispose();
            _shapePath.Dispose();
            _paintBrush.Dispose();
            _paintPen.Dispose();
            foreach (Font font in _fontCache.Values) font.Dispose();
            _fontCache.Clear();
            foreach (StringFormat sf in _formatCache.Values) sf.Dispose();
            _formatCache.Clear();
            ReleaseSurface();
        }
    }

    public static class Win32Layered
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public int bmiColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        public const int CURSOR_SHOWING = 0x00000001;
        public const uint WDA_NONE = 0x00000000;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO pci);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] public static extern short GetKeyState(int nVirtKey);
        [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();

        // Taskbar mirroring: enumerate real app windows and focus them.
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);

        // Desktop layer (WorkerW) hosting for widgets and the live wallpaper.
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string windowName);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] public static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);
        [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr ho);
        [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);
        [DllImport("gdi32.dll")] public static extern uint GetPixel(IntPtr hdc, int x, int y);
        [DllImport("gdi32.dll")] public static extern unsafe bool SetDeviceGammaRamp(IntPtr hDC, void* lpRamp);

        // 1 ms multimedia timer resolution while animating: WM_TIMER otherwise
        // jitters by 5-20 ms, which is exactly what makes motion look choppy.
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint uPeriod);

        private static int _highResTimerRefs = 0;

        public static void BeginHighResolutionTimer()
        {
            if (Interlocked.Increment(ref _highResTimerRefs) == 1)
            {
                try { TimeBeginPeriod(1); } catch { }
            }
        }

        public static void EndHighResolutionTimer()
        {
            if (Interlocked.Decrement(ref _highResTimerRefs) <= 0)
            {
                Interlocked.Exchange(ref _highResTimerRefs, 0);
                try { TimeEndPeriod(1); } catch { }
            }
        }
    }

    // Records single-line strings that do not fit the box they were drawn into, so a
    // self-test can prove that no translated label is cut off. Off unless a test asks.
    // Records every string a surface draws, so a sweep can find text that stayed
    // English in a language other than English.
    public static class TextDrawnProbe
    {
        private static readonly object Sync = new();
        private static readonly List<string> Hits = new();

        public static bool Enabled { get; private set; }

        public static void Begin()
        {
            lock (Sync) Hits.Clear();
            Enabled = true;
        }

        public static List<string> End()
        {
            Enabled = false;
            lock (Sync) return new List<string>(Hits);
        }

        internal static void Record(string text)
        {
            if (!Enabled || string.IsNullOrEmpty(text)) return;
            lock (Sync) Hits.Add(text);
        }
    }

    public static class TextFitProbe
    {
        private static readonly object Sync = new();
        private static readonly List<(string Text, float Box, float Measured)> Hits = new();

        public static bool Enabled { get; private set; }

        public static void Begin()
        {
            lock (Sync) Hits.Clear();
            Enabled = true;
        }

        public static List<(string Text, float Box, float Measured)> End()
        {
            Enabled = false;
            lock (Sync) return new List<(string, float, float)>(Hits);
        }

        internal static void Record(string text, float box, float measured)
        {
            if (!Enabled || string.IsNullOrEmpty(text)) return;
            lock (Sync) Hits.Add((text, box, measured));
        }
    }
}
