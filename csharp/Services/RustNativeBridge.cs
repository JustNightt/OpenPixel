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
    }
}
