using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Services;
using SkiaSharp;

namespace OpenPixel.Rendering
{
    // ========================================================================
    // Fast, Lightweight SkiaSharp Backdrop Blur Engine (matching the reference design)
    // - ZERO heavy per-pixel SDF shaders or refraction distortion.
    // - Downsampled Gaussian blur + saturation boost + clean theme tinting
    //   + crisp subtle top-edge sheen for minimal CPU/GPU usage.
    // - Low idle RAM: compact 960x540 wallpaper cache + zero-copy reusable DIB.
    // ========================================================================
    public sealed class SkiaLiquidGlass : IDisposable
    {
        // Fast, lightweight curved-edge optical glass refraction shader (no heavy SDF loops).
        // Runs ONLY when _zoneBitmap refreshes (cached for spring/hover frames -> 0ms hover cost).
        private const string OpticalGlassSksl = @"
uniform shader u_blur;
uniform float2 u_res;
uniform float u_mode;  // 0 = LiquidGlass, 1 = CandyGlass, 2 = Acrylic
uniform float u_sheen; // 0..1

half4 main(float2 fragCoord) {
    float2 uv = fragCoord / max(u_res, float2(1.0));
    float2 centered = (uv - 0.5) * 2.0;
    float edgeX = abs(centered.x);
    float edgeY = abs(centered.y);
    float rim = max(edgeX, edgeY);

    // Smooth curved-glass lens refraction concentrated along the rounded perimeter bezel
    // (wraps underlying wallpaper curves inward along the rim just like optical glass)
    float isAcrylic = step(1.5, u_mode);
    float isCandy = step(0.5, u_mode) * (1.0 - isAcrylic);
    float distortStrength = isAcrylic > 0.5 ? 0.015 : 0.088;
    float bend = pow(clamp(rim, 0.0, 1.0), 3.1) * distortStrength;
    float2 dir = centered / max(length(centered), 0.001);
    float2 refracted = fragCoord - dir * (bend * min(u_res.x, u_res.y));
    refracted = clamp(refracted, float2(0.5), u_res - float2(0.5));

    // Subtle prismatic warm/cool edge dispersion along the curved bezel
    half3 rgb;
    if (isAcrylic < 0.5) {
        float ca = bend * 3.4;
        float2 shift = dir * ca;
        half r = u_blur.eval(clamp(refracted + shift, float2(0.5), u_res - float2(0.5))).r;
        half g = u_blur.eval(refracted).g;
        half b = u_blur.eval(clamp(refracted - shift, float2(0.5), u_res - float2(0.5))).b;
        rgb = half3(r, g, b);
    } else {
        rgb = u_blur.eval(refracted).rgb;
    }

    // Adaptive specular sheen driven by actual backdrop luminance:
    // stays true deep black over black wallpapers (zero grey wash), while catching
    // crisp optical light over colored/lit windows and wallpaper curves.
    float lum = dot(rgb, half3(0.2126, 0.7152, 0.0722));
    float lumBoost = clamp(lum * 2.2 + 0.12, 0.12, 1.0);
    float topSheen = smoothstep(0.32, 0.0, uv.y) * 0.032 * lumBoost * u_sheen;
    float edgeSpec = smoothstep(0.91, 1.0, rim) * 0.14 * lumBoost * u_sheen;
    half3 spec = half3(topSheen + edgeSpec);

    half3 outCol;
    if (isAcrylic > 0.5) {
        outCol = rgb * half(0.66) + half3(0.02, 0.022, 0.028) * half(lumBoost) + spec * half(0.45);
    } else if (isCandy > 0.5) {
        outCol = rgb * half3(1.02, 0.86, 0.96) + half3(0.06, 0.015, 0.048) + spec * half3(1.0, 0.82, 0.94);
    } else {
        // Pure deep optical glass: true backdrop color + refracted rim, zero grey floor
        outCol = rgb * half(0.95) + half3(0.002, 0.002, 0.003) + spec;
    }

    return half4(clamp(outCol, half3(0.0), half3(1.0)), half(1.0));
}
";
        private static readonly object EffectSync = new();
        private static SKRuntimeEffect _opticalEffect;
        private static bool _opticalCompiled;

        private static SKRuntimeEffect GetOpticalEffect()
        {
            if (_opticalCompiled) return _opticalEffect;
            lock (EffectSync)
            {
                if (_opticalCompiled) return _opticalEffect;
                _opticalCompiled = true;
                try { _opticalEffect = SKRuntimeEffect.CreateShader(OpticalGlassSksl, out string err); LastEffectError = err ?? ""; }
                catch (Exception ex) { LastEffectError = ex.ToString(); _opticalEffect = null; }
                return _opticalEffect;
            }
        }

        // Vivid saturation boost matrix with zero black-level lift (pure black stays pure black)
        private static readonly float[] GlassSaturationMatrix =
        {
            1.36f, -0.32f, -0.04f, 0f, 0.0f,
           -0.10f,  1.14f, -0.04f, 0f, 0.0f,
           -0.10f, -0.32f,  1.42f, 0f, 0.0f,
            0f,     0f,     0f,    1f, 0.0f
        };

        // Compact shared Windows desktop wallpaper cache (max 960x540 -> ~2 MB RAM)
        private static readonly object WallpaperSync = new();
        private static Bitmap _wallpaperFullCache;
        private static string _wallpaperCachedPath = "";
        private static DateTime _wallpaperCachedMtime = DateTime.MinValue;
        private static Rectangle _wallpaperCachedBounds = Rectangle.Empty;
        private static long _lastWallpaperCheckMs;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetTopWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        private static bool IsWindowCloaked(IntPtr hwnd)
        {
            try
            {
                return DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
            }
            catch { return false; }
        }

        private readonly object _printLock = new();
        private Bitmap _printWinBmp;
        private Rectangle _printWinRect;
        private IntPtr _lastPrintHwnd;
        private long _lastPrintMs;
        private int _printInFlight;
        private int _printVersion;
        private int _lastRenderedPrintVersion;
        private IntPtr _cachedLiveWallHwnd;
        private Rectangle _cachedLiveWallRect;
        private long _lastLiveWallScanMs;

        /// <summary>
        /// Locates a live wallpaper renderer window (Wallpaper Engine, Lively Wallpaper, Sucrose, etc.)
        /// hosted as a visible child of WorkerW or Progman behind desktop icons.
        /// </summary>
        private IntPtr FindLiveWallpaperHwnd(Rectangle targetRect, out Rectangle liveRect)
        {
            long now = Environment.TickCount64;
            if (_cachedLiveWallHwnd != IntPtr.Zero && (now - _lastLiveWallScanMs) < 1500)
            {
                if (Win32Layered.IsWindowVisible(_cachedLiveWallHwnd) &&
                    Win32Layered.GetWindowRect(_cachedLiveWallHwnd, out var cachedWr))
                {
                    var cr = Rectangle.FromLTRB(cachedWr.left, cachedWr.top, cachedWr.right, cachedWr.bottom);
                    if (cr.Width >= 400 && cr.Height >= 300 && cr.IntersectsWith(targetRect))
                    {
                        liveRect = cr;
                        return _cachedLiveWallHwnd;
                    }
                }
                _cachedLiveWallHwnd = IntPtr.Zero;
            }

            _lastLiveWallScanMs = now;
            liveRect = Rectangle.Empty;
            uint ownPid = (uint)Environment.ProcessId;

            // 1. Direct instant lookup on Progman first (Windows 11 24H2+ hosts live wallpapers as direct children of Progman,
            //    which sits at the very bottom of the Z-order past window #200+ so GetTopWindow loops miss it!).
            IntPtr progman = Win32Layered.FindWindowW("Progman", null);
            if (progman != IntPtr.Zero)
            {
                IntPtr pChild = Win32Layered.GetWindow(progman, 5); // GW_CHILD
                int pGuard = 0;
                while (pChild != IntPtr.Zero && ++pGuard < 32)
                {
                    if (Win32Layered.IsWindowVisible(pChild))
                    {
                        Win32Layered.GetWindowThreadProcessId(pChild, out uint cPid);
                        if (cPid != ownPid && cPid != 0)
                        {
                            var cCls = new StringBuilder(64);
                            Win32Layered.GetClassNameW(pChild, cCls, cCls.Capacity);
                            string cc = cCls.ToString();
                            if (!cc.Equals("SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase) &&
                                !cc.Equals("SysListView32", StringComparison.OrdinalIgnoreCase) &&
                                !cc.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
                            {
                                if (Win32Layered.GetWindowRect(pChild, out var wr))
                                {
                                    var r = Rectangle.FromLTRB(wr.left, wr.top, wr.right, wr.bottom);
                                    if (r.Width >= 400 && r.Height >= 300 && r.IntersectsWith(targetRect))
                                    {
                                        _cachedLiveWallHwnd = pChild;
                                        _cachedLiveWallRect = r;
                                        liveRect = r;
                                        return pChild;
                                    }
                                }
                            }
                        }
                    }
                    pChild = Win32Layered.GetWindow(pChild, 2); // GW_HWNDNEXT
                }
            }

            // 2. Classic WorkerW scan (Windows 10 / 11 23H2 Wallpaper Engine & Lively)
            IntPtr cur = GetTopWindow(IntPtr.Zero);
            int guard = 0;
            while (cur != IntPtr.Zero && ++guard < 600)
            {
                var cls = new StringBuilder(64);
                Win32Layered.GetClassNameW(cur, cls, cls.Capacity);
                string cName = cls.ToString();
                if (cName.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                    cName.Equals("Progman", StringComparison.OrdinalIgnoreCase))
                {
                    IntPtr child = Win32Layered.GetWindow(cur, 5); // GW_CHILD
                    int cGuard = 0;
                    while (child != IntPtr.Zero && ++cGuard < 24)
                    {
                        if (Win32Layered.IsWindowVisible(child))
                        {
                            Win32Layered.GetWindowThreadProcessId(child, out uint cPid);
                            if (cPid != ownPid && cPid != 0)
                            {
                                var cCls = new StringBuilder(64);
                                Win32Layered.GetClassNameW(child, cCls, cCls.Capacity);
                                string cc = cCls.ToString();
                                if (!cc.Equals("SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase) &&
                                    !cc.Equals("SysListView32", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Win32Layered.GetWindowRect(child, out var wr))
                                    {
                                        var r = Rectangle.FromLTRB(wr.left, wr.top, wr.right, wr.bottom);
                                        if (r.Width >= 400 && r.Height >= 300 && r.IntersectsWith(targetRect))
                                        {
                                            _cachedLiveWallHwnd = child;
                                            _cachedLiveWallRect = r;
                                            liveRect = r;
                                            return child;
                                        }
                                    }
                                }
                            }
                        }
                        child = Win32Layered.GetWindow(child, 2); // GW_HWNDNEXT
                    }
                }
                cur = Win32Layered.GetWindow(cur, 2); // GW_HWNDNEXT
            }

            _cachedLiveWallHwnd = IntPtr.Zero;
            return IntPtr.Zero;
        }

        private void KickAsyncPrintWindow(IntPtr targetHwnd, Rectangle targetBounds)
        {
            if (Interlocked.CompareExchange(ref _printInFlight, 1, 0) != 0)
                return;

            int capW = Math.Clamp(targetBounds.Width, 16, 3840);
            int capH = Math.Clamp(targetBounds.Height, 16, 2160);
            Task.Run(() =>
            {
                Bitmap compact = null;
                try
                {
                    using (var raw = new Bitmap(capW, capH, PixelFormat.Format32bppPArgb))
                    {
                        bool printed;
                        using (var wg = Graphics.FromImage(raw))
                        {
                            IntPtr wHdc = wg.GetHdc();
                            try
                            {
                                printed = PrintWindow(targetHwnd, wHdc, 0x00000002); // PW_RENDERFULLCONTENT
                            }
                            finally { wg.ReleaseHdc(wHdc); }
                        }
                        if (!printed) return;

                        // Downscale immediately to max 960x540 (~2 MB instead of 15-33 MB)
                        // since the glass backdrop is blurred anyway — cuts RAM by ~90%.
                        float scale = MathF.Min(1.0f, MathF.Min(960.0f / capW, 540.0f / capH));
                        int dw = Math.Max(16, (int)MathF.Round(capW * scale));
                        int dh = Math.Max(16, (int)MathF.Round(capH * scale));
                        compact = new Bitmap(dw, dh, PixelFormat.Format32bppPArgb);
                        using (var dg = Graphics.FromImage(compact))
                        {
                            dg.InterpolationMode = InterpolationMode.Bilinear;
                            dg.DrawImage(raw, 0, 0, dw, dh);
                        }
                    }

                    Bitmap oldBmp;
                    lock (_printLock)
                    {
                        oldBmp = _printWinBmp;
                        _printWinBmp = compact;
                        _printWinRect = targetBounds;
                        _lastPrintHwnd = targetHwnd;
                        _lastPrintMs = Environment.TickCount64;
                        compact = null;
                    }
                    oldBmp?.Dispose();
                    Interlocked.Increment(ref _printVersion);
                    // Wake UI thread immediately so Liquid Glass / Acrylic repaints with the fresh
                    // window capture instead of staying stuck on the wallpaper fallback.
                    try { WindowsSystemHooks.RequestUiWake(); } catch { }
                }
                catch { }
                finally
                {
                    compact?.Dispose();
                    Volatile.Write(ref _printInFlight, 0);
                }
            });
        }

        /// <summary>
        /// Captures the exact live pixels behind targetRect while our window stays WDA_NONE
        /// (100% visible in screenshots, OBS, and Discord): starts with the clean desktop wallpaper,
        /// then composites whatever is directly behind the notch — whether a foreground app window
        /// (Opera, Chrome, VS Code, etc.) OR a live wallpaper renderer (Wallpaper Engine, Lively Wallpaper) —
        /// using non-blocking background PrintWindow(PW_RENDERFULLCONTENT) so the UI thread never stutters.
        /// </summary>
        private bool CaptureWindowSync(IntPtr targetHwnd, Rectangle targetBounds)
        {
            int capW = Math.Clamp(targetBounds.Width, 16, 3840);
            int capH = Math.Clamp(targetBounds.Height, 16, 2160);
            Bitmap compact = null;
            try
            {
                using (var raw = new Bitmap(capW, capH, PixelFormat.Format32bppPArgb))
                {
                    bool printed;
                    using (var wg = Graphics.FromImage(raw))
                    {
                        IntPtr wHdc = wg.GetHdc();
                        try
                        {
                            printed = PrintWindow(targetHwnd, wHdc, 0x00000002); // PW_RENDERFULLCONTENT
                        }
                        finally { wg.ReleaseHdc(wHdc); }
                    }
                    if (!printed) return false;

                    float scale = MathF.Min(1.0f, MathF.Min(960.0f / capW, 540.0f / capH));
                    int dw = Math.Max(16, (int)MathF.Round(capW * scale));
                    int dh = Math.Max(16, (int)MathF.Round(capH * scale));
                    compact = new Bitmap(dw, dh, PixelFormat.Format32bppPArgb);
                    using (var dg = Graphics.FromImage(compact))
                    {
                        dg.InterpolationMode = InterpolationMode.Bilinear;
                        dg.DrawImage(raw, 0, 0, dw, dh);
                    }
                }

                Bitmap oldBmp;
                lock (_printLock)
                {
                    oldBmp = _printWinBmp;
                    _printWinBmp = compact;
                    _printWinRect = targetBounds;
                    _lastPrintHwnd = targetHwnd;
                    _lastPrintMs = Environment.TickCount64;
                    compact = null;
                }
                oldBmp?.Dispose();
                Interlocked.Increment(ref _printVersion);
                return true;
            }
            catch { return false; }
            finally { compact?.Dispose(); }
        }

        private bool TryCaptureLiveBehindToCapBits(Rectangle targetRect, int capW, int capH, bool isCandy, Rectangle? hitCheckRect = null)
        {
            if (_capDc == IntPtr.Zero || targetRect.Width <= 0 || targetRect.Height <= 0) return false;

            try
            {
                uint ownPid = (uint)Environment.ProcessId;
                IntPtr behindHwnd = IntPtr.Zero;
                Rectangle behindRect = Rectangle.Empty;
                bool fullyCoveredByWindow = false;
                // Match against the ACTUAL notch/window rect (e.g. 154x20 when idling), NOT the giant 960x560 pre-blur zone,
                // so a smaller floating app (like Files or Task Manager) in the middle of the screen never hijacks the backdrop
                // away from a maximized browser sitting behind the top notch!
                Rectangle probeRect = hitCheckRect ?? targetRect;

                // Fast native Rust multi-window Z-order scanner & back-to-front compositor:
                // Captures ALL overlapping visible windows behind targetRect (e.g. Task Manager over Opera over Desktop)
                // in exact Z-order so audio animations, hovers, and collapse-to-idle NEVER flash the desktop wallpaper!
                if (!TryCropWallpaperToCapBits(targetRect, capW, capH))
                    FillAmbientFallbackToCapBits(capW, capH, isCandy);

                if (RustNativeBridge.TryCaptureBehindRect(
                        targetRect, probeRect, ownPid, _capDc, capW, capH,
                        out int rustFound, out int rustDrawn, out bool rustFullCover))
                {
                    if (rustFound > 0)
                    {
                        // Real app window(s) are behind the notch: if capture failed momentarily,
                        // return false so the caller keeps its previous valid blurred frame instead of flashing wallpaper!
                        return rustDrawn > 0;
                    }
                    // No normal app window behind probeRect: fall through to check live wallpaper (Wallpaper Engine / Lively)
                    IntPtr liveHwnd = FindLiveWallpaperHwnd(targetRect, out Rectangle liveRect);
                    if (liveHwnd == IntPtr.Zero) return true;
                    behindHwnd = liveHwnd;
                    behindRect = liveRect;
                    goto CompositeSingleFallback;
                }

                // Pure-C# fallback if openpixel_native.dll is unavailable
                IntPtr cur = GetTopWindow(IntPtr.Zero);
                int guard = 0;
                while (cur != IntPtr.Zero && ++guard < 600)
                {
                    if (Win32Layered.IsWindowVisible(cur) && !IsIconic(cur) && !IsWindowCloaked(cur))
                    {
                        Win32Layered.GetWindowThreadProcessId(cur, out uint pid);
                        if (pid != ownPid && pid != 0)
                        {
                            // Skip transient floating tooltips, drop shadows, and tool-window popups
                            long exSt = Win32Layered.GetWindowLongPtr(cur, -20).ToInt64();
                            if ((exSt & 0x00000080L) == 0) // not WS_EX_TOOLWINDOW
                            {
                                var cls = new StringBuilder(64);
                                Win32Layered.GetClassNameW(cur, cls, cls.Capacity);
                                string cName = cls.ToString();
                                if (!cName.Equals("Progman", StringComparison.OrdinalIgnoreCase) &&
                                    !cName.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) &&
                                    !cName.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) &&
                                    !cName.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) &&
                                    !cName.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) &&
                                    !cName.Equals("SysShadow", StringComparison.OrdinalIgnoreCase) &&
                                    !cName.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Win32Layered.GetWindowRect(cur, out var wr))
                                    {
                                        var r = Rectangle.FromLTRB(wr.left, wr.top, wr.right, wr.bottom);
                                        if (r.Width >= 200 && r.Height >= 120 && r.IntersectsWith(probeRect))
                                        {
                                            behindHwnd = cur;
                                            behindRect = r;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    cur = Win32Layered.GetWindow(cur, 2); // GW_HWNDNEXT
                }

                // If desktop is visible behind the notch, check for Wallpaper Engine / Lively Wallpaper
                if (behindHwnd == IntPtr.Zero)
                {
                    behindHwnd = FindLiveWallpaperHwnd(targetRect, out behindRect);
                }

                // Only paint desktop wallpaper underneath if no opaque window completely covers targetRect
                fullyCoveredByWindow = behindHwnd != IntPtr.Zero && behindRect.Contains(targetRect);
                if (!fullyCoveredByWindow)
                {
                    if (!TryCropWallpaperToCapBits(targetRect, capW, capH))
                        FillAmbientFallbackToCapBits(capW, capH, isCandy);
                }

                if (behindHwnd == IntPtr.Zero) return true;

                CompositeSingleFallback:
                long now = Environment.TickCount64;
                bool missingOrNewWindow;
                bool stale;
                lock (_printLock)
                {
                    missingOrNewWindow = _printWinBmp == null || _lastPrintHwnd != behindHwnd;
                    stale = Math.Abs(_printWinRect.Width - behindRect.Width) > 2 ||
                            Math.Abs(_printWinRect.Height - behindRect.Height) > 2 ||
                            (now - _lastPrintMs) >= 240;
                }

                // Critical anti-flicker & Settings-click-1 fix: on a brand-new window behind the notch OR Settings,
                // capture synchronously ONCE so frame 1 ALWAYS shows the real browser/app behind it instead of flashing
                // the desktop wallpaper! All subsequent 240ms refreshes run 100% asynchronously on the background thread.
                if (missingOrNewWindow)
                {
                    if (!CaptureWindowSync(behindHwnd, behindRect) && fullyCoveredByWindow)
                    {
                        if (!TryCropWallpaperToCapBits(targetRect, capW, capH))
                            FillAmbientFallbackToCapBits(capW, capH, isCandy);
                    }
                }
                else if (stale)
                {
                    KickAsyncPrintWindow(behindHwnd, behindRect);
                }

                lock (_printLock)
                {
                    if (_printWinBmp == null || _lastPrintHwnd != behindHwnd)
                    {
                        if (fullyCoveredByWindow)
                        {
                            if (!TryCropWallpaperToCapBits(targetRect, capW, capH))
                                FillAmbientFallbackToCapBits(capW, capH, isCandy);
                        }
                        return true;
                    }

                    Rectangle useRect = _printWinRect.IsEmpty ? behindRect : _printWinRect;
                    Rectangle inter = Rectangle.Intersect(targetRect, useRect);
                    if (inter.Width <= 0 || inter.Height <= 0) return true;

                    float bx = (float)_printWinBmp.Width / Math.Max(1, useRect.Width);
                    float by = (float)_printWinBmp.Height / Math.Max(1, useRect.Height);
                    int srcX = Math.Clamp((int)MathF.Round((inter.Left - useRect.Left) * bx), 0, Math.Max(0, _printWinBmp.Width - 1));
                    int srcY = Math.Clamp((int)MathF.Round((inter.Top - useRect.Top) * by), 0, Math.Max(0, _printWinBmp.Height - 1));
                    int srcW = Math.Clamp((int)MathF.Ceiling(inter.Width * bx), 1, Math.Max(1, _printWinBmp.Width - srcX));
                    int srcH = Math.Clamp((int)MathF.Ceiling(inter.Height * by), 1, Math.Max(1, _printWinBmp.Height - srcY));

                    float sx = (float)capW / Math.Max(1, targetRect.Width);
                    float sy = (float)capH / Math.Max(1, targetRect.Height);
                    int dstX = (int)MathF.Round((inter.Left - targetRect.Left) * sx);
                    int dstY = (int)MathF.Round((inter.Top - targetRect.Top) * sy);
                    int dstW = Math.Max(1, (int)MathF.Ceiling(inter.Width * sx));
                    int dstH = Math.Max(1, (int)MathF.Ceiling(inter.Height * sy));

                    using var cg = Graphics.FromHdc(_capDc);
                    cg.InterpolationMode = InterpolationMode.Bilinear;
                    cg.DrawImage(_printWinBmp, new Rectangle(dstX, dstY, dstW, dstH), new Rectangle(srcX, srcY, srcW, srcH), GraphicsUnit.Pixel);
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        // Reusable zero-copy GDI DIB capture surface
        private IntPtr _capDc;
        private IntPtr _capBmp;
        private IntPtr _capOldBmp;
        private IntPtr _capBits;
        private int _capBufW;
        private int _capBufH;

        // Gaussian pre-blur target, kept across frames: allocating and clearing a
        // surface per frame was pure overhead while the glass animates.
        private SKSurface _blurSurface;
        private int _blurSurfW;
        private int _blurSurfH;

        private Bitmap _outputBitmap;
        private Bitmap _zoneBitmap;
        private Rectangle _zoneRect;
        private ulong _lastHash;
        private int _lastW;
        private int _lastH;
        private float _lastBlur = -1.0f;
        private float _lastRadius = -1.0f;
        private float _lastFlare = -1.0f;
        private float _lastSheen = 1.0f;
        private Rectangle _lastScreenRect;
        private float _lastDipW;
        private float _lastDipH;
        private int _lastTintKey;
        private SurfaceTheme _lastTheme;
        private long _lastRecomputeMs;

        public double LastVariance { get; private set; }
        public ulong LastOutputHash { get; private set; }
        public float LastAverageLuminance { get; private set; } = 0.15f;
        // Profiling: how much CPU the lens itself costs (capture + blur + shader),
        // ignoring frames that reuse a cached lens. Surfaced by --idle-test.
        public static double LensComputeMs { get; private set; }
        public static long LensComputeCount { get; private set; }
        public static string LastEffectError { get; private set; } = "";
        public static string LastRenderError { get; private set; } = "";
        // Set while a screen capture tool (e.g. Snipping Tool) is active so glass
        // surfaces reuse their last clean backdrop instead of capturing themselves.
        public static volatile bool FreezeBackdropCapture;

        private static SKColor GetBackdropTint(SurfaceTheme theme) => theme switch
        {
            SurfaceTheme.LiquidGlass => new SKColor(14, 18, 28, 36),     // Crystal-clear glass (never muddy grey)
            SurfaceTheme.CandyGlass => new SKColor(58, 22, 52, 64),
            SurfaceTheme.Acrylic => new SKColor(22, 22, 28, 152),
            SurfaceTheme.Rose => new SKColor(58, 23, 43, 196),
            SurfaceTheme.Lavender => new SKColor(39, 29, 64, 196),
            SurfaceTheme.Peach => new SKColor(58, 34, 28, 196),
            SurfaceTheme.Sakura => new SKColor(44, 21, 34, 196),
            _ => new SKColor(14, 18, 28, 36)
        };

        private bool EnsureCaptureBuffer(IntPtr screenDc, int w, int h)
        {
            if (_capDc != IntPtr.Zero && _capBmp != IntPtr.Zero && _capBits != IntPtr.Zero && _capBufW == w && _capBufH == h)
                return true;

            ReleaseCaptureBuffer();
            _capDc = Win32Layered.CreateCompatibleDC(screenDc);
            if (_capDc == IntPtr.Zero) return false;

            var bmi = new Win32Layered.BITMAPINFO();
            bmi.bmiHeader.biSize = Marshal.SizeOf<Win32Layered.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;

            _capBmp = Win32Layered.CreateDIBSection(screenDc, ref bmi, 0, out _capBits, IntPtr.Zero, 0);
            if (_capBmp == IntPtr.Zero || _capBits == IntPtr.Zero)
            {
                ReleaseCaptureBuffer();
                return false;
            }
            _capOldBmp = Win32Layered.SelectObject(_capDc, _capBmp);
            Win32Layered.SetStretchBltMode(_capDc, 4); // HALFTONE (smooth, zero pixelation!)
            _capBufW = w;
            _capBufH = h;
            return true;
        }

        private SKSurface EnsureBlurSurface(SKImageInfo info)
        {
            if (_blurSurface != null && _blurSurfW == info.Width && _blurSurfH == info.Height)
                return _blurSurface;

            _blurSurface?.Dispose();
            _blurSurface = null;
            _blurSurfW = 0;
            _blurSurfH = 0;
            try
            {
                _blurSurface = SKSurface.Create(info);
            }
            catch
            {
                return null;
            }
            if (_blurSurface != null)
            {
                _blurSurfW = info.Width;
                _blurSurfH = info.Height;
            }
            return _blurSurface;
        }

        private void ReleaseCaptureBuffer()
        {
            if (_capDc != IntPtr.Zero)
            {
                if (_capOldBmp != IntPtr.Zero) Win32Layered.SelectObject(_capDc, _capOldBmp);
                if (_capBmp != IntPtr.Zero) Win32Layered.DeleteObject(_capBmp);
                Win32Layered.DeleteDC(_capDc);
            }
            _capDc = IntPtr.Zero;
            _capBmp = IntPtr.Zero;
            _capOldBmp = IntPtr.Zero;
            _capBits = IntPtr.Zero;
            _capBufW = 0;
            _capBufH = 0;
        }

        private static long _wallpaperGeneration = 1;
        private long _lastWallpaperGen = -1;

        public static void InvalidateWallpaperCache()
        {
            lock (WallpaperSync)
            {
                _lastWallpaperCheckMs = 0;
                _wallpaperCachedPath = "";
                _wallpaperCachedMtime = DateTime.MinValue;
            }
            System.Threading.Interlocked.Increment(ref _wallpaperGeneration);
        }

        private static Bitmap GetCachedWallpaperBitmap(Rectangle monitorBounds)
        {
            long now = Environment.TickCount64;
            bool liveWpOn = OpenPixel.Core.GlobalAppState.Instance.Settings.LiveVideoWallpaperEnabled;
            long checkIntervalMs = liveWpOn ? 1000 : 4000;
            lock (WallpaperSync)
            {
                if (_wallpaperFullCache != null &&
                    _wallpaperCachedBounds == monitorBounds &&
                    now - _lastWallpaperCheckMs < checkIntervalMs)
                {
                    return _wallpaperFullCache;
                }
                _lastWallpaperCheckMs = now;

                try
                {
                    string path = "";
                    // When OpenPlayer live video wallpaper is active, prefer its live GPU-captured frame
                    // so EVERY widget, the Notch, Settings, and Taskbar blur the real live video!
                    if (liveWpOn)
                    {
                        string liveFrame = Path.Combine(ConfigManager.GetAppDataDirectory(), "live_wallpaper_frame.jpg");
                        if (File.Exists(liveFrame))
                            path = liveFrame;
                    }
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        var sb = new StringBuilder(520);
                        if (SystemParametersInfoW(0x0073, (uint)sb.Capacity, sb, 0))
                            path = sb.ToString().TrimEnd('\0');
                    }
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    {
                        string transcoded = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                        if (File.Exists(transcoded)) path = transcoded;
                    }
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return _wallpaperFullCache;

                    DateTime mtime = File.GetLastWriteTimeUtc(path);
                    if (_wallpaperFullCache != null &&
                        string.Equals(_wallpaperCachedPath, path, StringComparison.OrdinalIgnoreCase) &&
                        _wallpaperCachedMtime == mtime &&
                        _wallpaperCachedBounds == monitorBounds)
                    {
                        return _wallpaperFullCache;
                    }

                    byte[] bytes = File.ReadAllBytes(path);
                    using var ms = new MemoryStream(bytes);
                    using var raw = Image.FromStream(ms);
                    // Cap wallpaper cache at 960x540 to keep idle RAM low (~2 MB instead of 16-32 MB)
                    float down = MathF.Min(1.0f, MathF.Min(960.0f / Math.Max(1, monitorBounds.Width), 540.0f / Math.Max(1, monitorBounds.Height)));
                    int w = Math.Max(64, (int)MathF.Round(monitorBounds.Width * down));
                    int h = Math.Max(64, (int)MathF.Round(monitorBounds.Height * down));
                    var scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(scaled))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        float scale = MathF.Max((float)w / Math.Max(1, raw.Width), (float)h / Math.Max(1, raw.Height));
                        float dw = raw.Width * scale;
                        float dh = raw.Height * scale;
                        g.DrawImage(raw, (w - dw) * 0.5f, (h - dh) * 0.5f, dw, dh);
                    }
                    _wallpaperFullCache?.Dispose();
                    _wallpaperFullCache = scaled;
                    _wallpaperCachedPath = path;
                    _wallpaperCachedMtime = mtime;
                    _wallpaperCachedBounds = monitorBounds;
                    System.Threading.Interlocked.Increment(ref _wallpaperGeneration);
                    return _wallpaperFullCache;
                }
                catch
                {
                    return _wallpaperFullCache;
                }
            }
        }

        private bool TryCropWallpaperToCapBits(Rectangle screenRect, int capW, int capH)
        {
            try
            {
                Rectangle mon = Screen.FromPoint(new Point(screenRect.Left + screenRect.Width / 2, screenRect.Top + screenRect.Height / 2)).Bounds;
                Bitmap wp = GetCachedWallpaperBitmap(mon);
                if (wp == null || _capDc == IntPtr.Zero) return false;

                float sx = (float)wp.Width / Math.Max(1, mon.Width);
                float sy = (float)wp.Height / Math.Max(1, mon.Height);
                int relX = Math.Clamp((int)((screenRect.Left - mon.Left) * sx), 0, Math.Max(0, wp.Width - 1));
                int relY = Math.Clamp((int)((screenRect.Top - mon.Top) * sy), 0, Math.Max(0, wp.Height - 1));
                int relW = Math.Clamp((int)MathF.Ceiling(screenRect.Width * sx), 1, Math.Max(1, wp.Width - relX));
                int relH = Math.Clamp((int)MathF.Ceiling(screenRect.Height * sy), 1, Math.Max(1, wp.Height - relY));

                using var g = Graphics.FromHdc(_capDc);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(wp, new Rectangle(0, 0, capW, capH), new Rectangle(relX, relY, relW, relH), GraphicsUnit.Pixel);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void FillAmbientFallbackToCapBits(int capW, int capH, bool isCandy)
        {
            if (_capDc == IntPtr.Zero) return;
            using var g = Graphics.FromHdc(_capDc);
            using var br = new LinearGradientBrush(
                new Rectangle(0, 0, Math.Max(1, capW), Math.Max(1, capH)),
                isCandy ? Color.FromArgb(255, 68, 28, 62) : Color.FromArgb(255, 6, 7, 10),
                isCandy ? Color.FromArgb(255, 36, 20, 56) : Color.FromArgb(255, 2, 2, 4),
                LinearGradientMode.ForwardDiagonal);
            g.FillRectangle(br, 0, 0, capW, capH);
        }

        private bool CaptureBackdropZeroCopy(Rectangle screenRect, int capW, int capH, bool isCandy, out ulong inputHash)
        {
            inputHash = 0;
            IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;
            try
            {
                if (!EnsureCaptureBuffer(screenDc, capW, capH)) return false;

                bool bltOk = Win32Layered.StretchBlt(
                    _capDc, 0, 0, capW, capH,
                    screenDc, screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height,
                    0x00CC0020);

                // Trust genuine dark/black desktop captures whenever StretchBlt succeeds!
                // Previously, meanL < 6 rejected pure black wallpapers and replaced them with a grey fallback.
                if (!bltOk)
                {
                    if (!TryCropWallpaperToCapBits(screenRect, capW, capH))
                        FillAmbientFallbackToCapBits(capW, capH, isCandy);
                }

                inputHash = ComputeCapHashAndLuminance(capW, capH);
                return true;
            }
            finally
            {
                Win32Layered.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private ulong ComputeCapHashAndLuminance(int capW, int capH)
        {
            if (RustNativeBridge.TrySampleHashAndLuminance(_capBits, capW, capH, out ulong rustHash, out float rustLum))
            {
                LastAverageLuminance = rustLum;
                return rustHash;
            }

            int totalPixels = capW * capH;
            int step = Math.Max(1, totalPixels / 48);

            ulong hash = 14695981039346656037UL;
            double lumSum = 0.0;
            double lumMax = 0.0;
            int lumCount = 0;
            for (int i = 0; i < totalPixels; i += step)
            {
                uint px = unchecked((uint)Marshal.ReadInt32(_capBits, i * 4));
                hash ^= px;
                hash *= 1099511628211UL;
                double b = px & 0xFFu;
                double g = (px >> 8) & 0xFFu;
                double r = (px >> 16) & 0xFFu;
                double lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                lumSum += lum;
                if (lum > lumMax) lumMax = lum;
                lumCount++;
            }
            if (lumCount > 0)
            {
                double meanLum = lumSum / lumCount;
                LastAverageLuminance = Math.Clamp((float)(meanLum * 0.70 + lumMax * 0.30), 0.0f, 1.0f);
            }
            return hash;
        }

        // Pure frosted blur backdrop (for Settings window: NO LiquidGlass refraction or edge glow)
        public bool RenderBlurOnly(
            Graphics targetGraphics,
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx, Color tintOverlay)
        {
            if (targetGraphics == null || dipW <= 4.0f || dipH <= 4.0f) return false;
            if (screenRect.Width <= 8 || screenRect.Height <= 8 || screenRect.Width > 4096 || screenRect.Height > 4096)
                return false;

            try
            {
                float safeBlur = Math.Clamp(blurRadiusPx, 2.0f, 40.0f);
                // Half-res capture for large panels (like Settings) gives 4x faster Gaussian blur with identical frosted look
                float scale = (screenRect.Width * screenRect.Height > 300000) ? 0.5f : 1.0f;
                int capW = Math.Clamp((int)MathF.Round(screenRect.Width * scale), 16, 1280);
                int capH = Math.Clamp((int)MathF.Round(screenRect.Height * scale), 12, 720);
                bool isPinkTint = tintOverlay.R > tintOverlay.G + 14;
                int tintKey = tintOverlay.ToArgb();

                long now = Environment.TickCount64;
                if (FreezeBackdropCapture)
                {
                    // Screenshot mode switches every OpenPixel window to WDA_NONE so
                    // the notch/widgets can be captured. A fresh screen capture here
                    // therefore also includes our own glass rims, which then bake a
                    // white edge into the backdrop. Reuse only the pre-freeze cache;
                    // otherwise report no glass and let the caller draw its solid fill.
                    if (_outputBitmap != null && screenRect == _lastScreenRect)
                    {
                        DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                        return true;
                    }
                    return false;
                }

                // When the panel hasn't moved or resized, hold the cached frosted backdrop
                // for 1.2s so hovering/scrolling in Settings runs at zero blur CPU cost.
                int curPrintVer = Volatile.Read(ref _printVersion);
                bool moved = screenRect != _lastScreenRect;
                long reuseMs = 1200;
                if (!moved &&
                    _outputBitmap != null &&
                    curPrintVer == _lastRenderedPrintVersion &&
                    tintKey == _lastTintKey &&
                    MathF.Abs(safeBlur - _lastBlur) < 0.4f &&
                    _lastRadius < 0.0f &&
                    now - _lastRecomputeMs < reuseMs)
                {
                    DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                    return true;
                }
                _lastRenderedPrintVersion = curPrintVer;

                bool selfCapturable = !OpenPixel.Services.WindowsSystemHooks.ShouldExcludeFromCapture(OpenPixel.Core.GlobalAppState.Instance);
                ulong hash;
                if (selfCapturable)
                {
                    // WDA_NONE (visible in screenshots/OBS/Discord): capture live window behind screenRect
                    // (e.g. Opera/Chrome/VS Code) over clean wallpaper — exact 1:1 alignment, zero self-capture!
                    IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
                    if (screenDc == IntPtr.Zero) return false;
                    try
                    {
                        if (!EnsureCaptureBuffer(screenDc, capW, capH)) return false;
                        TryCaptureLiveBehindToCapBits(screenRect, capW, capH, isPinkTint);
                        hash = ComputeCapHashAndLuminance(capW, capH);
                    }
                    finally { Win32Layered.ReleaseDC(IntPtr.Zero, screenDc); }
                }
                else
                {
                    if (!CaptureBackdropZeroCopy(screenRect, capW, capH, isPinkTint, out hash))
                        return false;
                }

                bool cacheHit = (hash == _lastHash &&
                                 capW == _lastW &&
                                 capH == _lastH &&
                                 MathF.Abs(safeBlur - _lastBlur) < 0.4f &&
                                 tintKey == _lastTintKey &&
                                 _lastRadius < 0.0f &&
                                 _outputBitmap != null);

                if (!cacheHit)
                {
                    _lastHash = hash;
                    _lastW = capW;
                    _lastH = capH;
                    _lastBlur = safeBlur;
                    _lastRadius = -1.0f;
                    _lastScreenRect = screenRect;
                    _lastTintKey = tintKey;
                    _lastRecomputeMs = now;

                    if (_outputBitmap == null || _outputBitmap.Width != capW || _outputBitmap.Height != capH)
                    {
                        _outputBitmap?.Dispose();
                        _outputBitmap = new Bitmap(capW, capH, PixelFormat.Format32bppPArgb);
                    }

                    float sigma = Math.Clamp(safeBlur * 0.34f, 1.2f, 16.0f);
                    BitmapData bd = _outputBitmap.LockBits(new Rectangle(0, 0, capW, capH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        // Fast native Rust 3-pass separable blur + premultiplied tint; automatically falls back to SkiaSharp if DLL absent
                        if (bd.Stride != capW * 4 || !RustNativeBridge.TryGlassBlurAndTint(_capBits, bd.Scan0, capW, capH, sigma, tintOverlay))
                        {
                            var rawInfo = new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Opaque);
                            var outInfo = new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Premul);
                            using SKImage rawImg = SKImage.FromPixels(rawInfo, _capBits, capW * 4);
                            if (rawImg == null) return false;

                            // Blur into a scratch surface first, then composite the snapshot
                            // normally. Drawing an ImageFilter directly onto the output surface
                            // makes Skia replace the opaque backdrop with the filter's
                            // transparent output, which turned the Settings glass into a clear
                            // tint with no blur at all.
                            SKSurface blurSurf = EnsureBlurSurface(outInfo);
                            if (blurSurf == null) return false;
                            blurSurf.Canvas.Clear(SKColors.Transparent);
                            using (SKImageFilter blurFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp))
                            using (var blurPaint = new SKPaint { ImageFilter = blurFilter })
                            {
                                blurSurf.Canvas.DrawImage(rawImg, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), blurPaint);
                            }
                            blurSurf.Flush();
                            using SKImage blurred = blurSurf.Snapshot();

                            using SKSurface outSurf = SKSurface.Create(outInfo, bd.Scan0, bd.Stride);
                            outSurf.Canvas.Clear(SKColors.Black);
                            using (var compositePaint = new SKPaint())
                            {
                                outSurf.Canvas.DrawImage(blurred, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), compositePaint);
                            }
                            using (var tintPaint = new SKPaint { Color = new SKColor(tintOverlay.R, tintOverlay.G, tintOverlay.B, tintOverlay.A) })
                            {
                                outSurf.Canvas.DrawRect(0, 0, capW, capH, tintPaint);
                            }
                            outSurf.Flush();
                        }
                    }
                    finally
                    {
                        _outputBitmap.UnlockBits(bd);
                    }
                }

                DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                return true;
            }
            catch (Exception ex)
            {
                LastRenderError = ex.ToString();
                return false;
            }
        }

        private void DrawZoneSlice(Graphics targetGraphics, Rectangle screenRect, float dipX, float dipY, float dipW, float dipH)
        {
            if (_zoneBitmap == null || _zoneRect.Width <= 0 || _zoneRect.Height <= 0) return;
            float sx = (float)_zoneBitmap.Width / _zoneRect.Width;
            float sy = (float)_zoneBitmap.Height / _zoneRect.Height;
            float srcX = Math.Clamp((screenRect.Left - _zoneRect.Left) * sx, 0.0f, Math.Max(0.0f, _zoneBitmap.Width - 1.0f));
            float srcY = Math.Clamp((screenRect.Top - _zoneRect.Top) * sy, 0.0f, Math.Max(0.0f, _zoneBitmap.Height - 1.0f));
            float srcW = Math.Clamp(screenRect.Width * sx, 1.0f, _zoneBitmap.Width - srcX);
            float srcH = Math.Clamp(screenRect.Height * sy, 1.0f, _zoneBitmap.Height - srcY);
            var prevInterp = targetGraphics.InterpolationMode;
            var prevOffset = targetGraphics.PixelOffsetMode;
            targetGraphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            targetGraphics.PixelOffsetMode = PixelOffsetMode.Half;
            try
            {
                targetGraphics.DrawImage(
                    _zoneBitmap,
                    new RectangleF(dipX, dipY, dipW, dipH),
                    new RectangleF(srcX, srcY, srcW, srcH),
                    GraphicsUnit.Pixel);
            }
            finally
            {
                targetGraphics.InterpolationMode = prevInterp;
                targetGraphics.PixelOffsetMode = prevOffset;
            }
        }

        public bool Render(
            Graphics targetGraphics,
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx, SurfaceTheme surfaceTheme,
            float cornerRadiusPx = -1.0f,
            float topNotchFlarePx = 0.0f,
            float cornerSheen = 1.0f,
            float reuseWithoutCaptureMs = 0.0f,
            float minRefreshIntervalMs = 0.0f)
        {
            if (targetGraphics == null || dipW <= 4.0f || dipH <= 0.5f) return false;
            if (screenRect.Width <= 8 || screenRect.Height <= 2 || screenRect.Width > 4096 || screenRect.Height > 4096)
                return false;

            try
            {
                float safeBlur = Math.Clamp(blurRadiusPx, 0.0f, 40.0f);
                long now = Environment.TickCount64;

                bool zoneCovers = _zoneBitmap != null &&
                                  _zoneRect.Left <= screenRect.Left &&
                                  _zoneRect.Top <= screenRect.Top &&
                                  _zoneRect.Right >= screenRect.Right &&
                                  _zoneRect.Bottom >= screenRect.Bottom;

                if (FreezeBackdropCapture)
                {
                    // Never take a new capture while frozen (screenshot mode). The
                    // WDA_NONE windows would capture their own white rim/refraction.
                    if (zoneCovers)
                    {
                        DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH);
                        return true;
                    }
                    return false;
                }

                float refreshMs = minRefreshIntervalMs > 0.0f
                    ? Math.Clamp(minRefreshIntervalMs, 16.0f, 2000.0f)
                    : 140.0f;
                float windowMs = MathF.Max(refreshMs, reuseWithoutCaptureMs);

                // Zero-cooldown fast path: slice directly from the persistent pre-blurred
                // full-zone backdrop during hover-on / hover-off / spring motion!
                int curZonePrintVer = Volatile.Read(ref _printVersion);
                if (zoneCovers &&
                    curZonePrintVer == _lastRenderedPrintVersion &&
                    surfaceTheme == _lastTheme &&
                    MathF.Abs(safeBlur - _lastBlur) < 0.4f &&
                    MathF.Abs(cornerSheen - _lastSheen) < 0.01f &&
                    now - _lastRecomputeMs < windowMs)
                {
                    DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH);
                    return true;
                }
                _lastRenderedPrintVersion = curZonePrintVer;

                // Compute a persistent full-zone capture rect covering both collapsed pill and ALL expanded notch panels
                // (including wide/tall panels like Terminal 640x390, GitHub 680x296, AI Chat 456x344 even at 125-140% DPI)
                // so switching tabs never triggers mid-spring zone re-allocation or refraction UV flicker.
                int rawCenterX = screenRect.Left + screenRect.Width / 2;
                Rectangle mon = Screen.FromPoint(new Point(rawCenterX, Math.Max(0, screenRect.Top))).Bounds;
                // Anchor top-center notch zone strictly to monitor center so ±1px odd/even width
                // transitions on first open NEVER shift _zoneRect and shake the blurred text behind the notch!
                int monCenterX = mon.Left + mon.Width / 2;
                int centerX = Math.Abs(rawCenterX - monCenterX) <= 64 ? monCenterX : rawCenterX;
                int zoneW = Math.Clamp(Math.Max(screenRect.Width + 64, 960), 64, 1920);
                int zoneH = Math.Clamp(Math.Max(screenRect.Height + 48, 560), 32, 1080);
                if (_zoneBitmap != null && _zoneRect.Width > zoneW) zoneW = Math.Min(_zoneRect.Width, 1920);
                if (_zoneBitmap != null && _zoneRect.Height > zoneH) zoneH = Math.Min(_zoneRect.Height, 1080);
                int zx = Math.Clamp(centerX - zoneW / 2, mon.Left, Math.Max(mon.Left, mon.Right - zoneW));
                int zy = Math.Clamp(screenRect.Top, mon.Top, Math.Max(mon.Top, mon.Bottom - zoneH));
                zoneW = Math.Min(zoneW, mon.Right - zx);
                zoneH = Math.Min(zoneH, mon.Bottom - zy);
                var targetZone = new Rectangle(zx, zy, zoneW, zoneH);

                // Crisp 0.65x internal blur/refraction scale (2.4x faster instant response, visually identical under Gaussian blur + HighQualityBilinear)
                int capW = Math.Clamp((int)MathF.Round(targetZone.Width * 0.65f), 48, 1280);
                int capH = Math.Clamp((int)MathF.Round(targetZone.Height * 0.65f), 24, 720);
                int totalPixels = capW * capH;

                bool notchSelfCapturable = !OpenPixel.Services.WindowsSystemHooks.ShouldExcludeFromCapture(OpenPixel.Core.GlobalAppState.Instance);
                ulong hash;
                if (notchSelfCapturable)
                {
                    // WDA_NONE (visible in screenshots/OBS/Discord): capture the REAL live window behind targetZone
                    // (Opera, Chrome, VS Code, etc.) on top of clean wallpaper — exact 1:1 alignment, zero self-capture!
                    IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
                    if (screenDc == IntPtr.Zero) return false;
                    try
                    {
                        if (!EnsureCaptureBuffer(screenDc, capW, capH)) return false;
                        if (!TryCaptureLiveBehindToCapBits(targetZone, capW, capH, surfaceTheme == SurfaceTheme.CandyGlass, screenRect))
                        {
                            // A real window is behind the notch but momentarily unavailable: reuse cached zone to prevent wallpaper flash!
                            if (_zoneBitmap != null)
                            {
                                DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH);
                                return true;
                            }
                            return false;
                        }
                        hash = ComputeCapHashAndLuminance(capW, capH);
                    }
                    finally { Win32Layered.ReleaseDC(IntPtr.Zero, screenDc); }
                }
                else if (!CaptureBackdropZeroCopy(targetZone, capW, capH, surfaceTheme == SurfaceTheme.CandyGlass, out hash))
                {
                    // Never flash black: reuse last valid zone bitmap if capture momentarily fails
                    if (_zoneBitmap != null)
                    {
                        DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH);
                        return true;
                    }
                    return false;
                }
                hash ^= (ulong)((int)surfaceTheme + 1) * 0x9E3779B97F4A7C15UL;

                bool cacheHit = (hash == _lastHash &&
                                 targetZone == _zoneRect &&
                                 MathF.Abs(safeBlur - _lastBlur) < 0.4f &&
                                 MathF.Abs(cornerSheen - _lastSheen) < 0.01f &&
                                 surfaceTheme == _lastTheme &&
                                 _zoneBitmap != null);

                if (!cacheHit)
                {
                    long lensStart = Stopwatch.GetTimestamp();
                    _lastHash = hash;
                    _lastW = capW;
                    _lastH = capH;
                    _lastBlur = safeBlur;
                    _lastRadius = Math.Max(0.0f, cornerRadiusPx);
                    _lastFlare = topNotchFlarePx;
                    _lastSheen = cornerSheen;
                    _lastScreenRect = screenRect;
                    _zoneRect = targetZone;
                    _lastDipW = dipW;
                    _lastDipH = dipH;
                    _lastTheme = surfaceTheme;
                    _lastTintKey = 0;
                    _lastRecomputeMs = now;

                    var rawInfo = new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    var premulInfo = new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using SKImage rawImg = SKImage.FromPixels(rawInfo, _capBits, capW * 4);
                    if (rawImg == null)
                    {
                        if (_zoneBitmap != null) { DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH); return true; }
                        return false;
                    }

                    float sigma = surfaceTheme == SurfaceTheme.Acrylic
                        ? Math.Clamp(safeBlur * 0.38f, 1.5f, 16.0f)
                        : (surfaceTheme == SurfaceTheme.CandyGlass
                            ? Math.Clamp(safeBlur * 0.24f, 0.8f, 10.5f)
                            : Math.Clamp(safeBlur * 0.20f, 0.6f, 9.0f));

                    var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
                    SKImage blurImg = null;
                    SKShader blurShader = null;
                    try
                    {
                        if (_zoneBitmap == null || _zoneBitmap.Width != capW || _zoneBitmap.Height != capH)
                        {
                            var nextBmp = new Bitmap(capW, capH, PixelFormat.Format32bppPArgb);
                            _zoneBitmap?.Dispose();
                            _zoneBitmap = nextBmp;
                        }

                        // Step 1: Simple, silky Gaussian blur with Clamp tile mode (NEVER turns black even at max 40px blur!)
                        SKSurface blurSurf = EnsureBlurSurface(premulInfo);
                        using (SKColorFilter satFilter = SKColorFilter.CreateColorMatrix(GlassSaturationMatrix))
                        using (SKImageFilter blurFilter = sigma > 0.2f ? SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp) : null)
                        using (var blurPaint = new SKPaint { ImageFilter = blurFilter, ColorFilter = satFilter, IsAntialias = false })
                        {
                            if (blurSurf != null)
                            {
                                blurSurf.Canvas.Clear(SKColors.Transparent);
                                blurSurf.Canvas.DrawImage(rawImg, 0, 0, sampling, blurPaint);
                                blurSurf.Flush();
                                blurImg = blurSurf.Snapshot();
                            }
                        }

                        BitmapData bd = _zoneBitmap.LockBits(new Rectangle(0, 0, capW, capH), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                        try
                        {
                            using SKSurface outSurf = SKSurface.Create(premulInfo, bd.Scan0, bd.Stride);
                            SKCanvas canvas = outSurf.Canvas;

                            // Clean frosted Gaussian blur (no heavy distortion shader, ultra-low CPU/GPU, exact alignment)
                            if (blurImg != null)
                            {
                                canvas.DrawImage(blurImg, 0, 0, sampling);
                            }
                            else
                            {
                                canvas.DrawImage(rawImg, 0, 0, sampling);
                            }
                            using (var tintPaint = new SKPaint { Color = GetBackdropTint(surfaceTheme) })
                            {
                                canvas.DrawRect(0, 0, capW, capH, tintPaint);
                            }

                            outSurf.Flush();

                            double lumaSum = 0, lumaSqSum = 0;
                            int sampleCount = 0;
                            ulong outHash = 14695981039346656037UL;
                            int sampleStep = Math.Max(1, totalPixels / 32);
                            for (int idx = 0; idx < totalPixels; idx += sampleStep)
                            {
                                uint px = unchecked((uint)Marshal.ReadInt32(bd.Scan0, idx * 4));
                                double luma = 0.2126 * ((px >> 16) & 0xFF) + 0.7152 * ((px >> 8) & 0xFF) + 0.0722 * (px & 0xFF);
                                lumaSum += luma;
                                lumaSqSum += luma * luma;
                                ++sampleCount;
                                outHash ^= px;
                                outHash *= 1099511628211UL;
                            }
                            if (sampleCount > 0)
                            {
                                double mean = lumaSum / sampleCount;
                                LastVariance = Math.Max(0.0, lumaSqSum / sampleCount - mean * mean);
                            }
                            LastOutputHash = outHash;
                        }
                        finally
                        {
                            _zoneBitmap.UnlockBits(bd);
                        }
                    }
                    finally
                    {
                        LensComputeMs += Stopwatch.GetElapsedTime(lensStart).TotalMilliseconds;
                        ++LensComputeCount;
                        blurShader?.Dispose();
                        blurImg?.Dispose();
                    }
                }
                else
                {
                    _lastRecomputeMs = now;
                }

                DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH);
                return true;
            }
            catch (Exception ex)
            {
                LastRenderError = ex.ToString();
                if (_zoneBitmap != null)
                {
                    try { DrawZoneSlice(targetGraphics, screenRect, dipX, dipY, dipW, dipH); return true; } catch { }
                }
                return false;
            }
        }

        private void DrawOutput(Graphics targetGraphics, float dipX, float dipY, float dipW, float dipH)
        {
            if (_outputBitmap == null) return;
            var prevInterp = targetGraphics.InterpolationMode;
            // The source is already blurred, so plain bilinear is indistinguishable from
            // HighQualityBilinear but cheaper — and this draw now happens on every frame.
            targetGraphics.InterpolationMode = InterpolationMode.Bilinear;
            targetGraphics.DrawImage(_outputBitmap, new RectangleF(dipX, dipY, dipW, dipH));
            targetGraphics.InterpolationMode = prevInterp;
        }

        /// <summary>
        /// Dedicated crystal-clear optical glass renderer for desktop widgets (WorkerW layer).
        /// Samples the real desktop wallpaper directly (so floating app windows never turn
        /// desktop widgets grey) and runs curved-bezel refraction over the exact widget bounds.
        /// Leaves the notch's Render() pipeline 100% untouched.
        /// </summary>
        public bool RenderWidgetGlass(
            Graphics targetGraphics,
            Rectangle screenRect,
            float dipX, float dipY, float dipW, float dipH,
            float blurRadiusPx,
            float cornerSheen = 1.0f)
        {
            if (targetGraphics == null || dipW <= 4.0f || dipH <= 4.0f) return false;
            if (screenRect.Width <= 8 || screenRect.Height <= 8 || screenRect.Width > 4096 || screenRect.Height > 4096)
                return false;

            try
            {
                int capW = Math.Clamp(screenRect.Width, 32, 1024);
                int capH = Math.Clamp(screenRect.Height, 32, 1024);
                float safeBlur = Math.Clamp(blurRadiusPx, 0.0f, 40.0f);

                if (FreezeBackdropCapture)
                {
                    // Same rule as the island/settings glass: a widget must never
                    // capture itself while screenshot mode has WDA_NONE applied.
                    if (_outputBitmap != null && _lastScreenRect == screenRect)
                    {
                        DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                        return true;
                    }
                    return false;
                }

                long wpGen = System.Threading.Volatile.Read(ref _wallpaperGeneration);
                bool openPlayerLive = OpenPixel.Core.GlobalAppState.Instance.Settings.LiveVideoWallpaperEnabled;
                Rectangle liveWallRect = Rectangle.Empty;
                IntPtr liveWallHwnd = openPlayerLive ? IntPtr.Zero : FindLiveWallpaperHwnd(screenRect, out liveWallRect);
                long nowWidgetMs = Environment.TickCount64;
                if (!openPlayerLive && liveWallHwnd == IntPtr.Zero &&
                    _outputBitmap != null &&
                    _lastWallpaperGen == wpGen &&
                    _lastScreenRect == screenRect &&
                    _lastW == capW && _lastH == capH &&
                    MathF.Abs(safeBlur - _lastBlur) < 0.4f &&
                    _lastTheme == SurfaceTheme.LiquidGlass)
                {
                    DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                    return true;
                }
                if ((openPlayerLive || liveWallHwnd != IntPtr.Zero) &&
                    _outputBitmap != null &&
                    _lastScreenRect == screenRect &&
                    _lastW == capW && _lastH == capH &&
                    MathF.Abs(safeBlur - _lastBlur) < 0.4f &&
                    (nowWidgetMs - _lastRecomputeMs) < (openPlayerLive ? 1050 : 350))
                {
                    DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                    return true;
                }

                IntPtr screenDc = Win32Layered.GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return false;
                bool captured;
                try
                {
                    if (!EnsureCaptureBuffer(screenDc, capW, capH)) return false;
                    // Prefer live video wallpaper (OpenPixel wallpaper process, Wallpaper Engine, Lively)
                    // when active, falling back cleanly to the static desktop wallpaper.
                    captured = TryCropWallpaperToCapBits(screenRect, capW, capH);
                    if (liveWallHwnd != IntPtr.Zero)
                    {
                        bool needLivePrint;
                        lock (_printLock)
                        {
                            needLivePrint = _printWinBmp == null || _lastPrintHwnd != liveWallHwnd || (nowWidgetMs - _lastPrintMs) >= 350;
                        }
                        if (needLivePrint) KickAsyncPrintWindow(liveWallHwnd, liveWallRect);
                        lock (_printLock)
                        {
                            if (_printWinBmp != null && _lastPrintHwnd == liveWallHwnd)
                            {
                                Rectangle useR = _printWinRect.IsEmpty ? liveWallRect : _printWinRect;
                                Rectangle inter = Rectangle.Intersect(screenRect, useR);
                                if (inter.Width > 0 && inter.Height > 0)
                                {
                                    float bx = (float)_printWinBmp.Width / Math.Max(1, useR.Width);
                                    float by = (float)_printWinBmp.Height / Math.Max(1, useR.Height);
                                    int srcX = Math.Clamp((int)MathF.Round((inter.Left - useR.Left) * bx), 0, Math.Max(0, _printWinBmp.Width - 1));
                                    int srcY = Math.Clamp((int)MathF.Round((inter.Top - useR.Top) * by), 0, Math.Max(0, _printWinBmp.Height - 1));
                                    int srcW = Math.Clamp((int)MathF.Ceiling(inter.Width * bx), 1, Math.Max(1, _printWinBmp.Width - srcX));
                                    int srcH = Math.Clamp((int)MathF.Ceiling(inter.Height * by), 1, Math.Max(1, _printWinBmp.Height - srcY));
                                    using var cg = Graphics.FromHdc(_capDc);
                                    cg.InterpolationMode = InterpolationMode.Bilinear;
                                    cg.DrawImage(_printWinBmp, new Rectangle(0, 0, capW, capH), new Rectangle(srcX, srcY, srcW, srcH), GraphicsUnit.Pixel);
                                    captured = true;
                                }
                            }
                        }
                    }
                    if (!captured)
                    {
                        captured = Win32Layered.StretchBlt(
                            _capDc, 0, 0, capW, capH,
                            screenDc, screenRect.Left, screenRect.Top, screenRect.Width, screenRect.Height,
                            0x00CC0020);
                    }
                }
                finally
                {
                    Win32Layered.ReleaseDC(IntPtr.Zero, screenDc);
                }

                if (!captured) return false;

                _lastScreenRect = screenRect;
                _lastW = capW;
                _lastH = capH;
                _lastBlur = safeBlur;
                _lastTheme = SurfaceTheme.LiquidGlass;
                _lastWallpaperGen = System.Threading.Volatile.Read(ref _wallpaperGeneration);
                _lastRecomputeMs = nowWidgetMs;

                var rawInfo = new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var premulInfo = new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using SKImage rawImg = SKImage.FromPixels(rawInfo, _capBits, capW * 4);
                if (rawImg == null) return false;

                // Crystal-clear optical glass blur (wallpaper curves refract visibly around all 4 edges, never muddy grey)
                float sigma = Math.Clamp(safeBlur * 0.14f, 0.8f, 4.5f);
                var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
                SKImage blurImg = null;
                SKShader blurShader = null;
                try
                {
                    if (_outputBitmap == null || _outputBitmap.Width != capW || _outputBitmap.Height != capH)
                    {
                        var nextBmp = new Bitmap(capW, capH, PixelFormat.Format32bppPArgb);
                        _outputBitmap?.Dispose();
                        _outputBitmap = nextBmp;
                    }

                    SKSurface blurSurf = EnsureBlurSurface(premulInfo);
                    using (SKColorFilter satFilter = SKColorFilter.CreateColorMatrix(GlassSaturationMatrix))
                    using (SKImageFilter blurFilter = sigma > 0.2f ? SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp) : null)
                    using (var blurPaint = new SKPaint { ImageFilter = blurFilter, ColorFilter = satFilter, IsAntialias = false })
                    {
                        if (blurSurf != null)
                        {
                            blurSurf.Canvas.Clear(SKColors.Transparent);
                            blurSurf.Canvas.DrawImage(rawImg, 0, 0, sampling, blurPaint);
                            blurSurf.Flush();
                            blurImg = blurSurf.Snapshot();
                        }
                    }

                    BitmapData bd = _outputBitmap.LockBits(new Rectangle(0, 0, capW, capH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        using var outSurface = SKSurface.Create(premulInfo, bd.Scan0, bd.Stride);
                        var canvas = outSurface.Canvas;
                        canvas.Clear(SKColors.Transparent);
                        if (blurImg != null)
                        {
                            canvas.DrawImage(blurImg, 0, 0, sampling);
                        }
                        using (var tintPaint = new SKPaint { Color = GetBackdropTint(SurfaceTheme.LiquidGlass) })
                        {
                            canvas.DrawRect(0, 0, capW, capH, tintPaint);
                        }
                        canvas.Flush();
                    }
                    finally
                    {
                        _outputBitmap.UnlockBits(bd);
                    }
                }
                finally
                {
                    blurShader?.Dispose();
                    blurImg?.Dispose();
                }

                DrawOutput(targetGraphics, dipX, dipY, dipW, dipH);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Releases cached capture/blur/output buffers while a window is hidden.
        /// They are lazily recreated on the next Render call with zero visual change.
        /// </summary>
        public void TrimIdleMemory()
        {
            ReleaseCaptureBuffer();
            _blurSurface?.Dispose();
            _blurSurface = null;
            _blurSurfW = 0;
            _blurSurfH = 0;
            _outputBitmap?.Dispose();
            _outputBitmap = null;
            _zoneBitmap?.Dispose();
            _zoneBitmap = null;
            // Keep compact <=960x540 (~2 MB) _printWinBmp warm across idle trims so hovering
            // over the idling notch NEVER flashes the desktop wallpaper before re-capturing!
            lock (WallpaperSync)
            {
                _wallpaperFullCache?.Dispose();
                _wallpaperFullCache = null;
                _wallpaperCachedPath = "";
                _lastWallpaperCheckMs = 0;
            }
            _lastHash = 0;
            _lastW = 0;
            _lastH = 0;
        }

        public void Dispose()
        {
            ReleaseCaptureBuffer();
            _blurSurface?.Dispose();
            _blurSurface = null;
            _blurSurfW = 0;
            _blurSurfH = 0;
            _outputBitmap?.Dispose();
            _outputBitmap = null;
            _zoneBitmap?.Dispose();
            _zoneBitmap = null;
            lock (_printLock)
            {
                _printWinBmp?.Dispose();
                _printWinBmp = null;
                _lastPrintHwnd = IntPtr.Zero;
            }
            lock (WallpaperSync)
            {
                _wallpaperFullCache?.Dispose();
                _wallpaperFullCache = null;
                _wallpaperCachedPath = "";
                _lastWallpaperCheckMs = 0;
            }
        }
    }
}
