using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace OpenPixel.Services
{
    // Fetches and caches real website favicons (YouTube Music, YouTube, Spotify,
    // and any custom URL added by the user) on a background thread with disk caching.
    public static class FaviconCache
    {
        private static readonly HttpClient Http = CreateClient();
        private static readonly ConcurrentDictionary<string, Bitmap?> Mem = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, Color> BrandColors = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> InFlight = new(StringComparer.OrdinalIgnoreCase);

        private static readonly Color[] FallbackBrandPalette =
        {
            Color.FromArgb(255, 110, 86, 207), // Violet (GitHub / monochrome dark)
            Color.FromArgb(255, 234, 67, 53),  // Coral Red
            Color.FromArgb(255, 251, 146, 60), // Warm Amber
            Color.FromArgb(255, 16, 185, 129), // Emerald
            Color.FromArgb(255, 236, 72, 153), // Rose Pink
            Color.FromArgb(255, 20, 184, 166), // Teal
            Color.FromArgb(255, 245, 158, 11), // Gold
            Color.FromArgb(255, 168, 85, 247)  // Purple
        };

        public static Color TryGetBrandColor(string url, Color fallback)
        {
            string key = NormalizeKey(url, out _, out string host);
            if (string.IsNullOrEmpty(key)) return fallback;

            if (BrandColors.TryGetValue(key, out Color cached))
                return cached;

            Bitmap? bmp = TryGetOrFetch(url);
            if (bmp != null)
            {
                Color extracted = ExtractVibrantBrandColor(bmp, host);
                BrandColors[key] = extracted;
                return extracted;
            }

            // While favicon is still downloading, avoid generic blue/white: pick known or unique host color
            return PickNonWhiteFallback(host);
        }

        private static Color PickNonWhiteFallback(string host)
        {
            if (string.IsNullOrEmpty(host)) return FallbackBrandPalette[0];
            if (host.Contains("github", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 110, 86, 207);
            if (host.Contains("google", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 234, 67, 53);
            if (host.Contains("spotify", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 30, 215, 96);
            if (host.Contains("youtube", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 255, 46, 76);
            if (host.Contains("reddit", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 255, 69, 0);
            if (host.Contains("discord", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 88, 101, 242);
            if (host.Contains("twitch", StringComparison.OrdinalIgnoreCase)) return Color.FromArgb(255, 145, 70, 255);
            if (host.Contains("chatgpt", StringComparison.OrdinalIgnoreCase) || host.Contains("openai", StringComparison.OrdinalIgnoreCase))
                return Color.FromArgb(255, 16, 163, 127);

            int hash = 17;
            foreach (char ch in host) hash = unchecked(hash * 31 + ch);
            return FallbackBrandPalette[Math.Abs(hash) % FallbackBrandPalette.Length];
        }

        private static Color ExtractVibrantBrandColor(Bitmap bmp, string host)
        {
            try
            {
                // Bucket vivid, non-white, non-black pixels by hue (24 buckets of 15 deg each)
                var bucketWeight = new double[24];
                var bucketR = new double[24];
                var bucketG = new double[24];
                var bucketB = new double[24];

                int step = Math.Max(1, bmp.Width / 24);
                for (int y = 0; y < bmp.Height; y += step)
                {
                    for (int x = 0; x < bmp.Width; x += step)
                    {
                        Color p = bmp.GetPixel(x, y);
                        if (p.A < 140) continue;
                        float r = p.R / 255f, g = p.G / 255f, b = p.B / 255f;
                        float max = MathF.Max(r, MathF.Max(g, b));
                        float min = MathF.Min(r, MathF.Min(g, b));
                        float delta = max - min;
                        float lum = (max + min) * 0.5f;
                        float sat = max > 0.001f ? delta / max : 0f;

                        // Strictly reject white, near-white, pure black, and neutral gray pixels
                        if (lum > 0.84f || lum < 0.14f || sat < 0.24f) continue;

                        float hue = p.GetHue(); // 0..360
                        int idx = Math.Clamp((int)(hue / 15f), 0, 23);
                        double weight = sat * (1.0 - Math.Abs(lum - 0.5) * 1.4);
                        bucketWeight[idx] += weight;
                        bucketR[idx] += p.R * weight;
                        bucketG[idx] += p.G * weight;
                        bucketB[idx] += p.B * weight;
                    }
                }

                int bestIdx = -1;
                double bestW = 0.0;
                for (int i = 0; i < 24; i++)
                {
                    if (bucketWeight[i] > bestW) { bestW = bucketWeight[i]; bestIdx = i; }
                }

                if (bestIdx >= 0 && bestW > 0.2)
                {
                    int rr = Math.Clamp((int)Math.Round(bucketR[bestIdx] / bestW), 20, 240);
                    int gg = Math.Clamp((int)Math.Round(bucketG[bestIdx] / bestW), 20, 240);
                    int bb = Math.Clamp((int)Math.Round(bucketB[bestIdx] / bestW), 20, 240);
                    return Color.FromArgb(255, rr, gg, bb);
                }
            }
            catch { }
            return PickNonWhiteFallback(host);
        }

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 OpenPixel");
            return c;
        }

        private static string GetCacheDir() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenPixel", "favicons");

        private static string NormalizeKey(string url, out string fullUrl, out string host)
        {
            fullUrl = (url ?? "").Trim();
            host = "";
            if (string.IsNullOrEmpty(fullUrl)) return "";
            if (!fullUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !fullUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                fullUrl = "https://" + fullUrl;
            }
            if (Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                host = uri.Host.ToLowerInvariant();
                return host;
            }
            return "";
        }

        private static string SafeFileName(string host)
            => Regex.Replace(host, @"[^a-z0-9\.-]", "_") + ".png";

        public static Bitmap? TryGetOrFetch(string url)
        {
            string key = NormalizeKey(url, out string fullUrl, out string host);
            if (string.IsNullOrEmpty(key)) return null;

            if (Mem.TryGetValue(key, out Bitmap? cached))
                return cached;

            // Check disk cache synchronously (fast, tiny ~2-5 KB PNG)
            string filePath = Path.Combine(GetCacheDir(), SafeFileName(key));
            if (File.Exists(filePath))
            {
                Bitmap? loaded = LoadDetachedBitmap(filePath);
                if (loaded != null)
                {
                    Mem[key] = loaded;
                    return loaded;
                }
            }

            // Kick off async download once per host
            if (InFlight.TryAdd(key, 1))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        Bitmap? bmp = await DownloadFaviconAsync(fullUrl, host).ConfigureAwait(false);
                        if (bmp != null)
                        {
                            try
                            {
                                string dir = GetCacheDir();
                                Directory.CreateDirectory(dir);
                                bmp.Save(filePath, ImageFormat.Png);
                            }
                            catch { }
                            Mem[key] = bmp;
                            BrandColors[key] = ExtractVibrantBrandColor(bmp, host);
                            WindowsSystemHooks.RequestUiWake();
                        }
                        else
                        {
                            Mem[key] = null; // Avoid retrying dead hosts every frame
                        }
                    }
                    catch
                    {
                        Mem[key] = null;
                    }
                    finally
                    {
                        InFlight.TryRemove(key, out _);
                    }
                });
            }
            return null;
        }

        private static async Task<Bitmap?> DownloadFaviconAsync(string fullUrl, string host)
        {
            string[] candidates =
            {
                $"https://www.google.com/s2/favicons?sz=64&domain_url={Uri.EscapeDataString(fullUrl)}",
                $"https://www.google.com/s2/favicons?sz=64&domain={Uri.EscapeDataString(host)}",
                $"https://{host}/favicon.ico"
            };

            foreach (string endpoint in candidates)
            {
                try
                {
                    using var resp = await Http.GetAsync(endpoint).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;
                    byte[] data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (data == null || data.Length < 64) continue;
                    Bitmap? parsed = DecodeToNormalized64(data);
                    if (parsed != null) return parsed;
                }
                catch { }
            }
            return null;
        }

        private static Bitmap? LoadDetachedBitmap(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                return DecodeToNormalized64(bytes);
            }
            catch { return null; }
        }

        private static Bitmap? DecodeToNormalized64(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                using var raw = Image.FromStream(ms);
                if (raw.Width < 8 || raw.Height < 8) return null;
                var bmp = new Bitmap(48, 48, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(raw, 0, 0, 48, 48);
                }
                return bmp;
            }
            catch
            {
                // Fallback for .ico files
                try
                {
                    using var ms = new MemoryStream(bytes);
                    using var ico = new Icon(ms, 48, 48);
                    return ico.ToBitmap();
                }
                catch { return null; }
            }
        }
    }
}
