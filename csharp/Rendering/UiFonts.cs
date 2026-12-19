using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace OpenPixel.Rendering
{
    // ========================================================================
    // Unified Typography for OpenPixel:
    // - All 6 selectable fonts are embedded directly inside the assembly:
    //   0: Geist (main default), 1: Inter, 2: Roboto, 3: Noto Sans, 4: Manrope, 5: Nunito
    // - Mono / tabular numbers always use embedded GeistMono-Medium / Regular.
    // - Day Clock weekday uses a picked display font (DisplayFontNames), Anurati by default.
    // ========================================================================
    public static class UiFonts
    {
        public static readonly string[] FontNames =
        {
            "Geist", "Inter", "Roboto", "Noto Sans", "Manrope", "Nunito"
        };

        // Fonts the Day Clock weekday can be drawn in (Settings.DayClockFont).
        // 0 and 1 are the dedicated display fonts; the rest are the bold cut of the UI fonts.
        public static readonly string[] DisplayFontNames =
        {
            "Anurati", "Quicksand", "Geist", "Inter", "Roboto", "Noto Sans", "Manrope", "Nunito"
        };
        public const int DisplayAnurati = 0;
        public const int DisplayQuicksand = 1;

        private static readonly object Sync = new();
        private static readonly string[] EmbeddedFonts =
        {
            "OpenPixel.Fonts.Geist-Regular.ttf",
            "OpenPixel.Fonts.Geist-Medium.ttf",
            "OpenPixel.Fonts.Geist-SemiBold.ttf",
            "OpenPixel.Fonts.Geist-Bold.ttf",
            "OpenPixel.Fonts.GeistMono-Regular.ttf",
            "OpenPixel.Fonts.GeistMono-Medium.ttf",
            "OpenPixel.Fonts.GeistPixel-Square.ttf",
            "OpenPixel.Fonts.Anurati-Regular.otf",
            "OpenPixel.Fonts.Quicksand-Bold.otf",
            "OpenPixel.Fonts.Inter-Regular.ttf",
            "OpenPixel.Fonts.Inter-Medium.ttf",
            "OpenPixel.Fonts.Inter-SemiBold.ttf",
            "OpenPixel.Fonts.Inter-Bold.ttf",
            "OpenPixel.Fonts.Roboto-Regular.ttf",
            "OpenPixel.Fonts.Roboto-Medium.ttf",
            "OpenPixel.Fonts.Roboto-SemiBold.ttf",
            "OpenPixel.Fonts.Roboto-Bold.ttf",
            "OpenPixel.Fonts.NotoSans-Regular.ttf",
            "OpenPixel.Fonts.NotoSans-Medium.ttf",
            "OpenPixel.Fonts.NotoSans-SemiBold.ttf",
            "OpenPixel.Fonts.NotoSans-Bold.ttf",
            "OpenPixel.Fonts.Manrope-Regular.ttf",
            "OpenPixel.Fonts.Manrope-Medium.ttf",
            "OpenPixel.Fonts.Manrope-SemiBold.ttf",
            "OpenPixel.Fonts.Manrope-Bold.ttf",
            "OpenPixel.Fonts.Nunito-Regular.ttf",
            "OpenPixel.Fonts.Nunito-Medium.ttf",
            "OpenPixel.Fonts.Nunito-SemiBold.ttf",
            "OpenPixel.Fonts.Nunito-Bold.ttf"
        };

        private static bool _initialized;
        private static PrivateFontCollection _collection;
        private static readonly FontFamily[] _regularByIdx = new FontFamily[6];
        private static readonly FontFamily[] _boldByIdx = new FontFamily[6];
        private static FontFamily _mono;
        private static FontFamily _anurati;
        private static FontFamily _quicksand;
        private static readonly SKTypeface[] _skDisplay = new SKTypeface[8];
        private static readonly Dictionary<string, Bitmap> _skTextCache = new();
        private static readonly object SkTextLock = new();

        public const string FamilyName = "Geist";

        public static bool IsGeist
        {
            get { EnsureInitialized(); return _regularByIdx[0] != null; }
        }

        public static float SizeScaleFactor
        {
            get { EnsureInitialized(); return _regularByIdx[0] != null ? 1.0f : 0.94f; }
        }

        public static bool IsAvailable
        {
            get { EnsureInitialized(); return _regularByIdx[0] != null || _regularByIdx[1] != null; }
        }

        public static string MonoFamilyName
        {
            get { EnsureInitialized(); return _mono?.Name ?? "(none)"; }
        }

        private static void EnsureInitialized()
        {
            if (_initialized) return;
            lock (Sync)
            {
                if (_initialized) return;
                _initialized = true;
                try
                {
                    var collection = new PrivateFontCollection();
                    Assembly assembly = typeof(UiFonts).Assembly;
                    foreach (string resource in EmbeddedFonts)
                    {
                        using Stream stream = assembly.GetManifestResourceStream(resource);
                        if (stream == null) continue;
                        byte[] bytes = new byte[stream.Length];
                        int offset = 0;
                        while (offset < bytes.Length)
                        {
                            int read = stream.Read(bytes, offset, bytes.Length - offset);
                            if (read <= 0) break;
                            offset += read;
                        }
                        if (offset < bytes.Length) Array.Resize(ref bytes, offset);

                        IntPtr memory = Marshal.AllocCoTaskMem(bytes.Length);
                        Marshal.Copy(bytes, 0, memory, bytes.Length);
                        try { collection.AddMemoryFont(memory, bytes.Length); } catch { }

                        // GDI+ PrivateFontCollection ignores OpenType CFF (.otf) fonts on Windows.
                        // Load Anurati-Regular.otf and Quicksand-Bold.otf via SkiaSharp so they render natively!
                        int displaySlot = DisplaySlotForResource(resource);
                        if (displaySlot >= 0)
                        {
                            try { _skDisplay[displaySlot] ??= SKTypeface.FromStream(new MemoryStream(bytes, writable: false)); } catch { }
                        }
                    }

                    _collection = collection;
                    foreach (FontFamily family in collection.Families)
                    {
                        string name = family.Name;
                        if (name.IndexOf("Mono", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _mono ??= family;
                            continue;
                        }
                        if (name.IndexOf("Anurati", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _anurati ??= family;
                            continue;
                        }
                        if (name.IndexOf("Quicksand", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _quicksand ??= family;
                            continue;
                        }
                        if (name.IndexOf("Pixel", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                        bool isBoldFam = name.IndexOf("SemiBold", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         name.IndexOf("Bold", StringComparison.OrdinalIgnoreCase) >= 0;

                        int slot = name.IndexOf("Geist", StringComparison.OrdinalIgnoreCase) >= 0 ? 0
                                 : name.IndexOf("Inter", StringComparison.OrdinalIgnoreCase) >= 0 ? 1
                                 : name.IndexOf("Roboto", StringComparison.OrdinalIgnoreCase) >= 0 ? 2
                                 : name.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0 ? 3
                                 : name.IndexOf("Manrope", StringComparison.OrdinalIgnoreCase) >= 0 ? 4
                                 : name.IndexOf("Nunito", StringComparison.OrdinalIgnoreCase) >= 0 ? 5
                                 : -1;

                        if (slot >= 0)
                        {
                            if (isBoldFam) _boldByIdx[slot] ??= family;
                            else _regularByIdx[slot] ??= family;
                        }
                    }

                    for (int i = 0; i < 6; ++i)
                    {
                        _regularByIdx[i] ??= _boldByIdx[i] ?? _regularByIdx[0];
                        _boldByIdx[i] ??= _regularByIdx[i] ?? _boldByIdx[0];
                    }
                }
                catch
                {
                    Array.Clear(_regularByIdx);
                    Array.Clear(_boldByIdx);
                    _mono = null;
                    _anurati = null;
                }
            }
        }

        private static int DisplaySlotForResource(string resource)
        {
            if (resource.EndsWith("Anurati-Regular.otf", StringComparison.OrdinalIgnoreCase)) return DisplayAnurati;
            if (resource.EndsWith("Quicksand-Bold.otf", StringComparison.OrdinalIgnoreCase)) return DisplayQuicksand;
            if (!resource.EndsWith("-Bold.ttf", StringComparison.OrdinalIgnoreCase)) return -1;
            string family = resource.Substring("OpenPixel.Fonts.".Length);
            family = family.Substring(0, family.Length - "-Bold.ttf".Length);
            return family switch
            {
                "Geist" => 2,
                "Inter" => 3,
                "Roboto" => 4,
                "NotoSans" => 5,
                "Manrope" => 6,
                "Nunito" => 7,
                _ => -1
            };
        }

        // A missing UI font falls back to Anurati; the two display fonts keep their own GDI fallback.
        private static SKTypeface DisplayTypeface(int displayFont)
        {
            int i = Math.Clamp(displayFont, 0, _skDisplay.Length - 1);
            return _skDisplay[i] ?? (i > DisplayQuicksand ? _skDisplay[DisplayAnurati] : null);
        }

        public static void EnsureFontAvailable(int fontIndex, Action onReady = null)
        {
            EnsureInitialized();
            onReady?.Invoke();
        }

        public static Font GetQuicksand(float sizePoints)
        {
            EnsureInitialized();
            float size = Math.Max(8.0f, sizePoints);
            if (_quicksand != null)
            {
                try
                {
                    FontStyle style = _quicksand.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
                    return new Font(_quicksand, size, style, GraphicsUnit.Pixel);
                }
                catch { }
            }
            return Get(sizePoints * 0.75f, true, false);
        }

        public static Font GetAnurati(float sizePoints)
        {
            EnsureInitialized();
            float size = Math.Max(8.0f, sizePoints);
            if (_anurati != null)
            {
                try { return new Font(_anurati, size, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch { }
            }
            return Get(sizePoints * 0.75f, false, false);
        }

        /// <summary>
        /// Measures the exact total width (including glyph side-bearings and tracking)
        /// of a tracked SkiaSharp text line so widgets can auto-fit long words like WEDNESDAY.
        /// </summary>
        public static float MeasureSkiaTrackedTextWidth(bool useAnurati, float sizePx, string text, float trackingPx) =>
            MeasureSkiaTrackedTextWidth(useAnurati ? DisplayAnurati : DisplayQuicksand, sizePx, text, trackingPx);

        public static float MeasureSkiaTrackedTextWidth(int displayFont, float sizePx, string text, float trackingPx)
        {
            if (string.IsNullOrEmpty(text)) return 0.0f;
            EnsureInitialized();
            SKTypeface tf = DisplayTypeface(displayFont);
            float sz = Math.Max(8.0f, sizePx);
            float tr = Math.Max(0.0f, trackingPx);
            if (tf == null) return text.Length * sz * 0.72f + Math.Max(0, text.Length - 1) * tr;
            using var skFont = new SKFont(tf, sz)
            {
                Edging = SKFontEdging.Antialias,
                Subpixel = true
            };
            float totalW = 0.0f;
            for (int i = 0; i < text.Length; ++i)
            {
                totalW += skFont.MeasureText(text[i].ToString());
                if (i + 1 < text.Length) totalW += tr;
            }
            return totalW + 20.0f;
        }

        /// <summary>
        /// Renders tracked text using the real embedded OpenType CFF fonts
        /// (Anurati-Regular.otf or Quicksand-Bold.otf) via SkiaSharp with bitmap caching.
        /// </summary>
        public static void DrawSkiaTrackedText(
            Graphics g, bool useAnurati, float sizePx, string text,
            float centerX, float topY, float trackingPx, Color color) =>
            DrawSkiaTrackedText(g, useAnurati ? DisplayAnurati : DisplayQuicksand, sizePx, text, centerX, topY, trackingPx, color);

        public static void DrawSkiaTrackedText(
            Graphics g, int displayFont, float sizePx, string text,
            float centerX, float topY, float trackingPx, Color color)
        {
            if (g == null || string.IsNullOrEmpty(text)) return;
            EnsureInitialized();
            displayFont = Math.Clamp(displayFont, 0, _skDisplay.Length - 1);
            SKTypeface tf = DisplayTypeface(displayFont);
            if (tf == null)
            {
                using var f = displayFont == DisplayAnurati ? GetAnurati(sizePx) : GetQuicksand(sizePx);
                using var br = new SolidBrush(color);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(text, f, br, centerX, topY, sf);
                return;
            }

            float sz = Math.Max(8.0f, sizePx);
            float tr = Math.Max(0.0f, trackingPx);
            string key = $"{displayFont}|{(int)MathF.Round(sz * 2)}|{(int)MathF.Round(tr * 2)}|{color.ToArgb()}|{text}";

            Bitmap bmp;
            lock (SkTextLock)
            {
                if (!_skTextCache.TryGetValue(key, out bmp))
                {
                    if (_skTextCache.Count >= 64)
                    {
                        foreach (var old in _skTextCache.Values) old.Dispose();
                        _skTextCache.Clear();
                    }

                    using var skFont = new SKFont(tf, sz)
                    {
                        Edging = SKFontEdging.Antialias,
                        Subpixel = true
                    };
                    using var paint = new SKPaint
                    {
                        Color = new SKColor(color.R, color.G, color.B, color.A),
                        IsAntialias = true
                    };

                    float[] widths = new float[text.Length];
                    float totalW = 0.0f;
                    for (int i = 0; i < text.Length; ++i)
                    {
                        widths[i] = skFont.MeasureText(text[i].ToString());
                        totalW += widths[i];
                        if (i + 1 < text.Length) totalW += tr;
                    }

                    var fm = skFont.Metrics;
                    float padX = 10.0f;
                    float padY = 4.0f;
                    int bmpW = Math.Clamp((int)MathF.Ceiling(totalW + padX * 2.0f), 4, 2048);
                    int bmpH = Math.Clamp((int)MathF.Ceiling((-fm.Ascent + fm.Descent) + padY * 2.0f), 4, 512);

                    var info = new SKImageInfo(bmpW, bmpH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);
                    BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmpW, bmpH), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                    try
                    {
                        using var surface = SKSurface.Create(info, bd.Scan0, bd.Stride);
                        var canvas = surface.Canvas;
                        canvas.Clear(SKColors.Transparent);
                        float x = padX;
                        float baselineY = padY - fm.Ascent;
                        for (int i = 0; i < text.Length; ++i)
                        {
                            canvas.DrawText(text[i].ToString(), x, baselineY, SKTextAlign.Left, skFont, paint);
                            x += widths[i] + tr;
                        }
                        canvas.Flush();
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }
                    _skTextCache[key] = bmp;
                }
            }

            g.DrawImageUnscaled(bmp, (int)MathF.Round(centerX - bmp.Width * 0.5f), (int)MathF.Round(topY - 4.0f));
        }

        /// <summary>
        /// Family name without its weight suffix: the embedded collection exposes each
        /// weight as its own family ("Geist SemiBold"), so "Geist" is the base typeface.
        /// </summary>
        public static string BaseFamilyName(FontFamily family)
        {
            if (family == null) return "";
            string name = family.Name ?? "";
            string[] suffixes = { " SemiBold", " Semi Bold", " Semibold", " Bold", " Medium", " Regular", " Light" };
            foreach (string suffix in suffixes)
            {
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return name.Substring(0, name.Length - suffix.Length);
            }
            return name;
        }

        public static Font Get(float sizePoints, bool bold, bool mono = false, float minPoints = 7.0f)
        {
            EnsureInitialized();
            int fontIndex = 0;
            try
            {
                var s = OpenPixel.Core.GlobalAppState.Instance.Settings;
                fontIndex = Math.Clamp(s.FontIndex, 0, FontNames.Length - 1);
            }
            catch { }

            // DrawTextStr already applies TextScale; avoid shrinking or double-scaling small text.
            // minPoints is lowered only when translated text has to fit a small label box.
            float size = Math.Max(minPoints, sizePoints);
            if (mono)
            {
                if (_mono != null) return new Font(_mono, size, FontStyle.Regular);
                return new Font("Consolas", size, bold ? FontStyle.Bold : FontStyle.Regular);
            }

            try
            {
                FontFamily reg = _regularByIdx[fontIndex] ?? _regularByIdx[0];
                FontFamily bld = _boldByIdx[fontIndex] ?? _boldByIdx[0] ?? reg;
                if (reg != null)
                {
                    FontFamily chosen = bold ? bld : reg;
                    FontStyle style = (bold && chosen == reg && chosen.IsStyleAvailable(FontStyle.Bold))
                        ? FontStyle.Bold : FontStyle.Regular;
                    return new Font(chosen, size, style);
                }
                return new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            }
            catch
            {
                return new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            }
        }

        public static void Release()
        {
            lock (Sync)
            {
                Array.Clear(_regularByIdx);
                Array.Clear(_boldByIdx);
                _mono = null;
                _anurati = null;
                _collection?.Dispose();
                _collection = null;
                _initialized = false;
            }
        }
    }
}
