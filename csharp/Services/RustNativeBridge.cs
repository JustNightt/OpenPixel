using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenPixel.Services
{
    // ========================================================================
    // Optional Native Rust Accelerator Bridge (openpixel_native.dll)
    // Automatically accelerates backdrop luminance sampling, frosted glass
    // 3-pass sliding-window Gaussian blur, and JSONL AI token scanning.
    // Falls back seamlessly to pure C# if the DLL is absent or disabled.
    // ========================================================================
    public static class RustNativeBridge
    {
        private const string DllName = "openpixel_native.dll";
        private static readonly bool _available = ProbeAvailability();

        public static bool IsAvailable => _available;

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_native_version();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_sample_hash_and_luminance(
            IntPtr bgra, int width, int height, out ulong outHash, out float outLum);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_glass_blur_and_tint(
            IntPtr srcBgra, IntPtr dstPargb, int width, int height,
            float blurRadius, byte tintR, byte tintG, byte tintB, byte tintA);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_scan_jsonl_tokens(
            byte[] pathUtf8, int pathLen, out long outIn, out long outOut, out long outCache);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_extract_jsonl_last_prompt(
            byte[] pathUtf8, int pathLen, byte[] outBuf, int outCap);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_easysnap_compute_zones(
            int workX, int workY, int workW, int workH, int preset, int gapPx,
            float[] customNormXywh, int customCount, int[] outRectsXywh, int maxZones);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_easysnap_hit_test(
            int cursorX, int cursorY, int[] rectsXywh, int count);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_qs_scan_start_menu(byte[] outBuf, int outCap);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_qs_fuzzy_rank(
            byte[] queryUtf8, int queryLen,
            byte[] itemsUtf8, int itemsLen,
            int[] outIndices, int[] outScores, int maxResults);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_qs_eval_expr(
            byte[] exprUtf8, int exprLen,
            byte[] outResult, int resCap,
            byte[] outLabel, int labelCap);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_ql_classify_ext(byte[] extUtf8, int extLen);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_ql_read_text_preview(
            byte[] pathUtf8, int pathLen, byte[] outBuf, int outCap);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_ql_fit_aspect(
            int srcW, int srcH, int maxW, int maxH, out int outW, out int outH);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_radial_hit_test(
            float dx, float dy, float innerR, float outerR, int sliceCount);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_radial_step_springs(
            float dt, ref float openAnim, float[] wedgePops, int count, int hoveredIdx);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int op_capture_behind_rect(
            int targetX, int targetY, int targetW, int targetH,
            int probeX, int probeY, int probeW, int probeH,
            uint ownPid, IntPtr dstHdc, int dstW, int dstH,
            out int outFound, out int outDrawn, out int outFullyCovered);

        private static bool ProbeAvailability()
        {
            try
            {
                return op_native_version() == 1;
            }
            catch
            {
                return false;
            }
        }

        public static bool TrySampleHashAndLuminance(IntPtr bgra, int width, int height, out ulong hash, out float lum)
        {
            hash = 0;
            lum = 0.15f;
            if (!_available || bgra == IntPtr.Zero || width <= 0 || height <= 0) return false;
            try
            {
                return op_sample_hash_and_luminance(bgra, width, height, out hash, out lum) == 1;
            }
            catch { return false; }
        }

        public static bool TryGlassBlurAndTint(
            IntPtr srcBgra, IntPtr dstPargb, int width, int height, float blurRadius, Color tint)
        {
            if (!_available || srcBgra == IntPtr.Zero || dstPargb == IntPtr.Zero || width <= 2 || height <= 2) return false;
            try
            {
                return op_glass_blur_and_tint(srcBgra, dstPargb, width, height, blurRadius, tint.R, tint.G, tint.B, tint.A) == 1;
            }
            catch { return false; }
        }

        public static bool TryScanJsonlTokens(string filePath, out long inputTokens, out long outputTokens, out long cacheReadTokens)
        {
            inputTokens = 0;
            outputTokens = 0;
            cacheReadTokens = 0;
            if (!_available || string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
            try
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(filePath);
                return op_scan_jsonl_tokens(utf8, utf8.Length, out inputTokens, out outputTokens, out cacheReadTokens) == 1;
            }
            catch { return false; }
        }

        public static bool TryExtractJsonlLastPrompt(string filePath, out string prompt)
        {
            prompt = "";
            if (!_available || string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
            try
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(filePath);
                byte[] outBuf = new byte[512];
                int n = op_extract_jsonl_last_prompt(utf8, utf8.Length, outBuf, outBuf.Length);
                if (n > 0)
                {
                    prompt = Encoding.UTF8.GetString(outBuf, 0, Math.Min(n, outBuf.Length));
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryComputeEasySnapZones(
            Rectangle workArea, int preset, int gapPx, float[] customNormXywh, int customCount,
            out Rectangle[] zones)
        {
            zones = Array.Empty<Rectangle>();
            if (!_available) return false;
            try
            {
                const int maxZones = 16;
                int[] buf = new int[maxZones * 4];
                int n = op_easysnap_compute_zones(
                    workArea.X, workArea.Y, workArea.Width, workArea.Height,
                    preset, gapPx, customNormXywh, customCount, buf, maxZones);
                if (n <= 0) return false;
                zones = new Rectangle[n];
                for (int i = 0; i < n; ++i)
                    zones[i] = new Rectangle(buf[i * 4], buf[i * 4 + 1], buf[i * 4 + 2], buf[i * 4 + 3]);
                return true;
            }
            catch { return false; }
        }

        public static int TryHitTestEasySnapZone(Point cursor, Rectangle[] zones)
        {
            if (!_available || zones == null || zones.Length == 0) return -2;
            try
            {
                int[] buf = new int[zones.Length * 4];
                for (int i = 0; i < zones.Length; ++i)
                {
                    buf[i * 4] = zones[i].X;
                    buf[i * 4 + 1] = zones[i].Y;
                    buf[i * 4 + 2] = zones[i].Width;
                    buf[i * 4 + 3] = zones[i].Height;
                }
                return op_easysnap_hit_test(cursor.X, cursor.Y, buf, zones.Length);
            }
            catch { return -2; }
        }

        public static bool TryQuickStartScanApps(out (string Name, string Path)[] apps)
        {
            apps = Array.Empty<(string, string)>();
            if (!_available) return false;
            try
            {
                byte[] buf = new byte[256 * 1024];
                int n = op_qs_scan_start_menu(buf, buf.Length);
                if (n <= 0) return false;
                string raw = Encoding.UTF8.GetString(buf, 0, Math.Min(n, buf.Length));
                var list = new System.Collections.Generic.List<(string, string)>(256);
                foreach (string line in raw.Split('\n'))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0 || tab >= line.Length - 1) continue;
                    list.Add((line.Substring(0, tab), line.Substring(tab + 1).Trim()));
                }
                apps = list.ToArray();
                return true;
            }
            catch { return false; }
        }

        public static bool TryQuickStartFuzzyRank(
            string query, byte[] itemsUtf8, int maxResults, out int[] indices)
        {
            indices = Array.Empty<int>();
            if (!_available || itemsUtf8 == null || itemsUtf8.Length == 0 || maxResults <= 0) return false;
            try
            {
                byte[] q = string.IsNullOrEmpty(query) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(query);
                int[] idxBuf = new int[maxResults];
                int[] scBuf = new int[maxResults];
                int count = op_qs_fuzzy_rank(q, q.Length, itemsUtf8, itemsUtf8.Length, idxBuf, scBuf, maxResults);
                if (count < 0) return false;
                indices = new int[count];
                Array.Copy(idxBuf, indices, count);
                return true;
            }
            catch { return false; }
        }

        public static bool TryQuickStartEvalExpr(string expr, out string result, out string label)
        {
            result = "";
            label = "";
            if (!_available || string.IsNullOrWhiteSpace(expr)) return false;
            try
            {
                byte[] e = Encoding.UTF8.GetBytes(expr.Trim());
                byte[] rBuf = new byte[128];
                byte[] lBuf = new byte[64];
                if (op_qs_eval_expr(e, e.Length, rBuf, rBuf.Length, lBuf, lBuf.Length) != 1) return false;
                int rEnd = Array.IndexOf<byte>(rBuf, 0);
                int lEnd = Array.IndexOf<byte>(lBuf, 0);
                result = Encoding.UTF8.GetString(rBuf, 0, rEnd >= 0 ? rEnd : rBuf.Length);
                label = Encoding.UTF8.GetString(lBuf, 0, lEnd >= 0 ? lEnd : lBuf.Length);
                return !string.IsNullOrEmpty(result);
            }
            catch { return false; }
        }

        // Quick Look (0=Unsupported, 1=Image, 2=Video, 3=Text/Code, 4=Audio, 5=PDF)
        public static int ClassifyQuickLookExtension(string ext)
        {
            if (string.IsNullOrWhiteSpace(ext)) return 0;
            if (_available)
            {
                try
                {
                    byte[] b = Encoding.UTF8.GetBytes(ext.Trim().TrimStart('.'));
                    return op_ql_classify_ext(b, b.Length);
                }
                catch { }
            }
            string e = ext.Trim().TrimStart('.').ToLowerInvariant();
            return e switch
            {
                "png" or "jpg" or "jpeg" or "webp" or "bmp" or "gif" or "ico" or "tif" or "tiff" => 1,
                "mp4" or "mkv" or "mov" or "webm" or "avi" or "wmv" or "m4v" or "flv" or "ts" or "m2ts" or "mpg" or "mpeg" or "3gp" or "ogv" or "asf" => 2,
                "txt" or "md" or "json" or "xml" or "csv" or "log" or "cs" or "rs" or "py" or "js" or "ts" or "html" or "css" or "yaml" or "yml" or "toml" or "ini" or "svg" => 3,
                "mp3" or "wav" or "flac" or "m4a" or "ogg" or "aac" => 4,
                "pdf" => 5,
                _ => 0
            };
        }

        public static bool TryReadQuickLookTextPreview(string filePath, out string text)
        {
            text = "";
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
            if (_available)
            {
                try
                {
                    byte[] p = Encoding.UTF8.GetBytes(filePath);
                    byte[] buf = new byte[16384];
                    int n = op_ql_read_text_preview(p, p.Length, buf, buf.Length);
                    if (n > 0)
                    {
                        text = Encoding.UTF8.GetString(buf, 0, Math.Min(n, buf.Length));
                        return true;
                    }
                    return false;
                }
                catch { }
            }
            try
            {
                byte[] raw = File.ReadAllBytes(filePath);
                int len = Math.Min(raw.Length, 16384);
                for (int i = 0; i < len; ++i) if (raw[i] == 0) return false;
                text = Encoding.UTF8.GetString(raw, 0, len).Replace("\r\n", "\n");
                return true;
            }
            catch { return false; }
        }

        public static Size FitQuickLookAspect(int srcW, int srcH, int maxW, int maxH)
        {
            if (_available)
            {
                try
                {
                    if (op_ql_fit_aspect(srcW, srcH, maxW, maxH, out int ow, out int oh) == 1)
                        return new Size(ow, oh);
                }
                catch { }
            }
            float s = MathF.Min(1.0f, MathF.Min(maxW / (float)Math.Max(1, srcW), maxH / (float)Math.Max(1, srcH)));
            return new Size(Math.Max(180, (int)MathF.Round(srcW * s)), Math.Max(120, (int)MathF.Round(srcH * s)));
        }

        public static int RadialHitTest(float dx, float dy, float innerR, float outerR, int sliceCount)
        {
            if (_available)
            {
                try { return op_radial_hit_test(dx, dy, innerR, outerR, sliceCount); }
                catch { }
            }
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < innerR || dist > outerR || sliceCount <= 0) return -1;
            float angle = MathF.Atan2(dy, dx) * (180.0f / MathF.PI) + 90.0f;
            if (angle < 0.0f) angle += 360.0f;
            float sliceSpan = sliceCount <= 4 ? Math.Min(78.0f, 360.0f / sliceCount) : (360.0f / sliceCount);
            float totalArc = sliceSpan * sliceCount;
            float startBase = -totalArc * 0.5f;
            float rel = angle > 180.0f ? angle - 360.0f : angle;
            if (rel < startBase || rel > startBase + totalArc) return -1;
            return Math.Clamp((int)((rel - startBase) / sliceSpan), 0, sliceCount - 1);
        }

        public static void RadialStepSprings(float dt, ref float openAnim, float[] wedgePops, int hoveredIdx)
        {
            if (_available)
            {
                try
                {
                    op_radial_step_springs(dt, ref openAnim, wedgePops, wedgePops?.Length ?? 0, hoveredIdx);
                    return;
                }
                catch { }
            }
            float k = 1.0f - MathF.Exp(-20.0f * Math.Clamp(dt, 0.001f, 0.05f));
            openAnim += (1.0f - openAnim) * k;
            if (wedgePops != null)
            {
                for (int i = 0; i < wedgePops.Length; ++i)
                    wedgePops[i] += ((i == hoveredIdx ? 1.0f : 0.0f) - wedgePops[i]) * k;
            }
        }

        public static bool TryCaptureBehindRect(
            Rectangle targetRect, Rectangle probeRect, uint ownPid,
            IntPtr dstHdc, int dstW, int dstH,
            out int foundCount, out int drawnCount, out bool fullyCovered)
        {
            foundCount = 0;
            drawnCount = 0;
            fullyCovered = false;
            if (!_available || dstHdc == IntPtr.Zero || dstW <= 0 || dstH <= 0) return false;
            try
            {
                int ok = op_capture_behind_rect(
                    targetRect.Left, targetRect.Top, targetRect.Width, targetRect.Height,
                    probeRect.Left, probeRect.Top, probeRect.Width, probeRect.Height,
                    ownPid, dstHdc, dstW, dstH,
                    out foundCount, out drawnCount, out int full);
                fullyCovered = full != 0;
                return ok == 1;
            }
            catch
            {
                return false;
            }
        }
    }
}
