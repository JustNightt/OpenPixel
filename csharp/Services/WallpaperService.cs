using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.UI;
using SkiaSharp;

namespace OpenPixel.Services
{
    // Static desktop wallpaper manager. It keeps the existing live-video wallpaper
    // untouched; applying a still image simply turns the video layer off.
    public static class WallpaperService
    {
        public static readonly string[] Fits = { "Fill", "Fit", "Span", "Center", "Tile" };
        private static readonly string[] ImageExtensions = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };
        private static readonly string[] VideoExtensions = { ".mp4", ".mkv", ".mov", ".webm" };
        private static readonly string[] Extensions = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".mp4", ".mkv", ".mov", ".webm" };

        public static bool IsVideoFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext = Path.GetExtension(path);
            return VideoExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
        }
        private static readonly object ScanGate = new();

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfo(uint action, uint param, string value, uint winIni);

        public static void EnsureFiles(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            long now = ConfigManager.GetTickMs();
            string folder = CurrentFolder(state);
            lock (state.SyncRoot)
            {
                if (!force && state.WallpaperFiles.Count > 0 && now - state.WallpaperScanMs < 30000) return;
            }
            lock (ScanGate)
            {
                var files = new List<string>();
                try
                {
                    if (Directory.Exists(folder))
                    {
                        foreach (string file in Directory.EnumerateFiles(folder))
                        {
                            string ext = Path.GetExtension(file);
                            if (Extensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
                                files.Add(file);
                            if (files.Count >= 300) break;
                        }
                    }
                }
                catch { }
                files.Sort(StringComparer.OrdinalIgnoreCase);
                lock (state.SyncRoot)
                {
                    state.WallpaperFiles.Clear();
                    state.WallpaperFiles.AddRange(files);
                    state.Settings.WallpaperIndex = files.Count == 0 ? 0 : Math.Clamp(state.Settings.WallpaperIndex, 0, files.Count - 1);
                    state.WallpaperScanMs = now;
                }
            }
        }

        public static string CurrentFolder(GlobalAppState state)
        {
            string folder = state?.Settings?.WallpaperFolder;
            if (string.IsNullOrWhiteSpace(folder))
                folder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            return folder ?? "";
        }

        [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDesktopWallpaper
        {
            void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint monitorIndex);
            uint GetMonitorDevicePathCount();
        }

        [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
        private class DesktopWallpaperCom { }

        private static bool TrySetMonitorWallpaper(int monitorIndex, string imagePath)
        {
            try
            {
                var dw = (IDesktopWallpaper)new DesktopWallpaperCom();
                uint count = dw.GetMonitorDevicePathCount();
                if (monitorIndex >= 0 && (uint)monitorIndex < count)
                {
                    string monId = dw.GetMonitorDevicePathAt((uint)monitorIndex);
                    if (!string.IsNullOrEmpty(monId))
                    {
                        dw.SetWallpaper(monId, imagePath);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static void Apply(GlobalAppState state, int index, int targetMonitor = -1)
        {
            if (state == null) return;
            EnsureFiles(state, force: true);
            string path;
            lock (state.SyncRoot)
            {
                if (state.WallpaperFiles.Count == 0) return;
                index = ((index % state.WallpaperFiles.Count) + state.WallpaperFiles.Count) % state.WallpaperFiles.Count;
                path = state.WallpaperFiles[index];
            }
            if (!File.Exists(path)) return;

            try
            {
                if (IsVideoFile(path))
                {
                    lock (state.SyncRoot)
                    {
                        state.Settings.WallpaperIndex = index;
                        state.WallpaperPage = index / 6;
                        state.Settings.WallpaperLastChangeMs = ConfigManager.GetTickMs();
                        state.WallpaperError = "";
                        state.Settings.MonitorVideoWallpapers ??= new Dictionary<int, string>();
                        if (targetMonitor < 0)
                        {
                            // All monitors play this video
                            state.Settings.MonitorVideoWallpapers.Clear();
                            state.Settings.LiveVideoWallpaperPath = path;
                        }
                        else
                        {
                            // Specific monitor plays this video
                            state.Settings.MonitorVideoWallpapers[targetMonitor] = path;
                            if (string.IsNullOrWhiteSpace(state.Settings.LiveVideoWallpaperPath))
                                state.Settings.LiveVideoWallpaperPath = path;
                        }
                        state.Settings.LiveVideoWallpaperEnabled = true;
                    }
                    ConfigManager.SaveAtomic(state);
                    try { AuxiliaryWindows.UpdateLiveVideoWallpaper(state); } catch { }
                    if (state.Settings.SyncWallpaperToLockScreen) SyncToWindowsLockScreen(state, path);
                    SkiaLiquidGlass.InvalidateWallpaperCache();
                    WindowsSystemHooks.RequestUiWake();
                    return;
                }

                string usable = PrepareForWindows(path);
                ApplyStyle(state.Settings.WallpaperFit);
                bool ok = targetMonitor >= 0
                    ? (TrySetMonitorWallpaper(targetMonitor, usable) || SystemParametersInfo(0x0014, 0, usable, 0x01 | 0x02))
                    : SystemParametersInfo(0x0014, 0, usable, 0x01 | 0x02);
                if (!ok) throw new InvalidOperationException("Windows rejected the wallpaper.");

                bool updateVideo;
                lock (state.SyncRoot)
                {
                    state.Settings.WallpaperIndex = index;
                    state.WallpaperPage = index / 6;
                    state.Settings.WallpaperLastChangeMs = ConfigManager.GetTickMs();
                    state.WallpaperError = "";
                    state.Settings.MonitorVideoWallpapers ??= new Dictionary<int, string>();
                    if (targetMonitor < 0)
                    {
                        updateVideo = state.Settings.LiveVideoWallpaperEnabled;
                        state.Settings.LiveVideoWallpaperEnabled = false;
                        state.Settings.MonitorVideoWallpapers.Clear();
                    }
                    else
                    {
                        // Remove video from just this monitor (keep video running on other monitors if any!)
                        state.Settings.MonitorVideoWallpapers.Remove(targetMonitor);
                        bool anyVideoLeft = state.Settings.MonitorVideoWallpapers.Values.Any(v => !string.IsNullOrWhiteSpace(v) && File.Exists(v));
                        updateVideo = state.Settings.LiveVideoWallpaperEnabled;
                        if (!anyVideoLeft) state.Settings.LiveVideoWallpaperEnabled = false;
                    }
                }
                ConfigManager.SaveAtomic(state);
                if (updateVideo)
                {
                    try { AuxiliaryWindows.UpdateLiveVideoWallpaper(state); } catch { }
                }
                SkiaLiquidGlass.InvalidateWallpaperCache();
                if (state.Settings.SyncWallpaperToLockScreen) SyncToWindowsLockScreen(state, usable);
                try { AuxiliaryWindows.SyncWallpaperChangeIfNeeded(state, force: true); } catch { }
                WindowsSystemHooks.RequestUiWake();
            }
            catch (Exception ex)
            {
                lock (state.SyncRoot) state.WallpaperError = "Wallpaper: " + ex.Message;
                WindowsSystemHooks.RequestUiWake();
            }
        }

        public static void Next(GlobalAppState state)
        {
            int next;
            lock (state.SyncRoot) next = state.Settings.WallpaperIndex + 1;
            Apply(state, next);
        }

        public static void SetFit(GlobalAppState state, string fit)
        {
            if (state == null) return;
            string clean = Fits.Contains(fit, StringComparer.OrdinalIgnoreCase)
                ? Fits.First(f => f.Equals(fit, StringComparison.OrdinalIgnoreCase))
                : "Fill";
            state.Settings.WallpaperFit = clean;
            ApplyStyle(clean);
            if (state.WallpaperFiles.Count > 0)
                Apply(state, state.Settings.WallpaperIndex);
            ConfigManager.SaveAtomic(state);
        }

        public static void Tick(GlobalAppState state)
        {
            if (state == null) return;
            int minutes = state.Settings.WallpaperRotationMinutes;
            if (minutes <= 0 || state.Settings.LiveVideoWallpaperEnabled) return;
            EnsureFiles(state);
            if (state.WallpaperFiles.Count < 2) return;
            long last = state.Settings.WallpaperLastChangeMs;
            if (last <= 0)
            {
                state.Settings.WallpaperLastChangeMs = ConfigManager.GetTickMs();
                return;
            }
            if (ConfigManager.GetTickMs() - last < minutes * 60_000L) return;
            Next(state);
        }

        private static void ApplyStyle(string fit)
        {
            string style = "10", tile = "0";
            switch ((fit ?? "").ToLowerInvariant())
            {
                case "fit": style = "6"; break;
                case "stretch": style = "2"; break;
                case "center": style = "0"; break;
                case "tile": style = "0"; tile = "1"; break;
                case "span": style = "22"; break;
                default: style = "10"; break;
            }
            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true);
                key?.SetValue("WallpaperStyle", style, RegistryValueKind.String);
                key?.SetValue("TileWallpaper", tile, RegistryValueKind.String);
            }
            catch { }
        }

        private static string PrepareForWindows(string path)
        {
            string ext = Path.GetExtension(path);
            if (!ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
                return path;

            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenPixel", "wallpaper-cache");
            Directory.CreateDirectory(cacheDir);
            string stamp = File.GetLastWriteTimeUtc(path).Ticks.ToString();
            string output = Path.Combine(cacheDir, "wp-" + Math.Abs((long)(path + stamp).GetHashCode()) + ".png");
            if (File.Exists(output)) return output;

            if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                using var gifImage = Image.FromFile(path);
                using var frame = new Bitmap(gifImage.Width, gifImage.Height);
                using (var g = Graphics.FromImage(frame)) g.DrawImage(gifImage, 0, 0, gifImage.Width, gifImage.Height);
                frame.Save(output, ImageFormat.Png);
                return output;
            }

            using var input = File.OpenRead(path);
            using var bitmap = SKBitmap.Decode(input);
            if (bitmap == null) return path;
            using var image = SKImage.FromBitmap(bitmap);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(output);
            png.SaveTo(fs);
            return output;
        }

        /// <summary>
        /// Syncs the currently active OpenPixel wallpaper (live video or desktop image)
        /// to the real Windows Lock Screen wallpaper using the official non-admin WinRT API.
        /// </summary>
        public static void SyncCurrentWallpaperToLockScreen(GlobalAppState state)
        {
            if (state == null) return;
            if (state.Settings.LiveVideoWallpaperEnabled && !string.IsNullOrWhiteSpace(state.Settings.LiveVideoWallpaperPath) && File.Exists(state.Settings.LiveVideoWallpaperPath))
            {
                SyncToWindowsLockScreen(state, state.Settings.LiveVideoWallpaperPath);
                return;
            }
            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: false);
                string current = key?.GetValue("WallPaper") as string;
                if (!string.IsNullOrWhiteSpace(current) && File.Exists(current))
                    SyncToWindowsLockScreen(state, current);
            }
            catch { }
        }

        public static void SyncToWindowsLockScreen(GlobalAppState state, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string imagePath = path;
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".m4v")
                    {
                        imagePath = ExtractVideoFrameForLockScreen(path);
                        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return;
                    }
                    else
                    {
                        imagePath = PrepareForWindows(path);
                    }

                    // Composite selected Liquid Glass widgets onto a cached lock screen image if any are enabled
                    if (state != null)
                    {
                        string composed = RenderLockScreenWidgetsOverlay(state, imagePath);
                        if (!string.IsNullOrWhiteSpace(composed) && File.Exists(composed))
                            imagePath = composed;
                    }

                    string escaped = imagePath.Replace("'", "''");
                    string ps =
                        "Add-Type -AssemblyName System.Runtime.WindowsRuntime; " +
                        "$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]; " +
                        "function Await($WinRtTask, $ResultType) { $asTask = $asTaskGeneric.MakeGenericMethod($ResultType); $netTask = $asTask.Invoke($null, @($WinRtTask)); $netTask.Wait(-1) | Out-Null; $netTask.Result }; " +
                        "$asTaskAction = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]; " +
                        "function AwaitAction($WinRtTask) { $netTask = $asTaskAction.Invoke($null, @($WinRtTask)); $netTask.Wait(-1) | Out-Null }; " +
                        "[Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime] | Out-Null; " +
                        "[Windows.System.UserProfile.LockScreen,Windows.System.UserProfile,ContentType=WindowsRuntime] | Out-Null; " +
                        $"$f = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync('{escaped}')) ([Windows.Storage.StorageFile]); " +
                        "AwaitAction ([Windows.System.UserProfile.LockScreen]::SetImageFileAsync($f));";

                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{ps.Replace("\"", "\\\"")}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                    };
                    using var proc = System.Diagnostics.Process.Start(psi);
                    proc?.WaitForExit(8000);
                }
                catch { }
            });
        }

        private static string _lastLockClockMinute = "";

        public static void RefreshLockScreenClockIfDue(GlobalAppState state)
        {
            if (state == null || !state.Settings.SyncWallpaperToLockScreen || !state.Settings.LockScreenWidgetClock) return;
            string minute = DateTime.Now.ToString("yyyyMMddHHmm");
            if (minute == _lastLockClockMinute) return;
            _lastLockClockMinute = minute;
            SyncCurrentWallpaperToLockScreen(state);
        }

        private static string RenderLockScreenWidgetsOverlay(GlobalAppState state, string baseImagePath)
        {
            var s = state.Settings;
            bool hasClock = false; // Lock Screen renders widgets only; Home Screen uses clean Mond clock
            bool hasWeather = s.LockScreenWidgetWeather;
            bool hasDate = s.LockScreenWidgetDate;
            bool hasStats = s.LockScreenWidgetStats;
            bool hasNote = !string.IsNullOrWhiteSpace(s.LockScreenCustomNote);
            if (!hasClock && !hasWeather && !hasDate && !hasStats && !hasNote) return baseImagePath;

            try
            {
                using var input = File.OpenRead(baseImagePath);
                using var srcBmp = SKBitmap.Decode(input);
                if (srcBmp == null || srcBmp.Width < 320 || srcBmp.Height < 200) return baseImagePath;

                int w = srcBmp.Width;
                int h = srcBmp.Height;
                float k = Math.Clamp(Math.Min(w / 1920.0f, h / 1080.0f), 0.7f, 2.5f);

                using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
                var canvas = surface.Canvas;
                canvas.DrawBitmap(srcBmp, 0, 0);

                var cards = new List<(string Id, string Label, string Main, string Sub)>();
                if (hasWeather)
                {
                    string city = string.IsNullOrWhiteSpace(s.WeatherCity) ? "Local Weather" : s.WeatherCity;
                    string cond = string.IsNullOrWhiteSpace(s.WeatherCondition) ? "Clear" : s.WeatherCondition;
                    cards.Add(("weather", "WEATHER", $"{s.WeatherTempC}°C · {cond}", $"{city}  H:{s.WeatherHighC}°  L:{s.WeatherLowC}°"));
                }
                if (hasDate)
                {
                    var now = DateTime.Now;
                    cards.Add(("date", "TODAY", now.ToString("dddd"), now.ToString("MMMM d, yyyy")));
                }
                if (hasStats)
                {
                    string bat = SystemInformation.PowerStatus.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery
                        ? $" · BAT {(int)(SystemInformation.PowerStatus.BatteryLifePercent * 100)}%"
                        : "";
                    cards.Add(("stats", "SYSTEM", $"CPU {(int)state.Telemetry.CpuPercent}% · RAM {(int)state.Telemetry.RamPercent}%", Environment.MachineName + bat));
                }
                if (hasNote)
                {
                    cards.Add(("note", "NOTE", s.LockScreenCustomNote.Trim(), "OpenPixel"));
                }

                float userScale = Math.Clamp(s.LockScreenWidgetScalePercent, 70, 150) / 100.0f;
                float wk = k * userScale;
                float cardW = 310.0f * wk;
                float cardH = 96.0f * wk;
                float gap = 14.0f * wk;
                float margin = 48.0f * k;
                float totalH = cards.Count * cardH + Math.Max(0, cards.Count - 1) * gap;

                string pos = (s.LockScreenWidgetPosition ?? "bottomLeft").ToLowerInvariant();
                float defX = (pos == "topright" || pos == "bottomright") ? (w - margin - cardW) : margin;
                float defY = (pos == "topleft" || pos == "topright") ? margin : (h - margin - totalH);

                byte glassAlpha = (byte)Math.Clamp((int)(Math.Clamp(s.LockScreenGlassOpacity, 10, 95) * 2.4f), 24, 235);
                Color tc = Color.FromArgb(s.LockScreenTextColorArgb == 0 ? Color.White.ToArgb() : s.LockScreenTextColorArgb);
                SKColor mainSk = new(tc.R, tc.G, tc.B, 255);
                SKColor labelSk = new((byte)Math.Min(255.0, tc.R * 0.85 + 35.0), (byte)Math.Min(255.0, tc.G * 0.90 + 25.0), tc.B, 215);
                SKColor subSk = new(tc.R, tc.G, tc.B, 195);

                using var blurFilter = SKImageFilter.CreateBlur(18.0f * k, 18.0f * k);
                using var blurPaint = new SKPaint { ImageFilter = blurFilter };
                using var tintPaint = new SKPaint { Color = new SKColor(18, 20, 26, glassAlpha), IsAntialias = true };
                using var borderPaint = new SKPaint { Color = new SKColor(255, 255, 255, 62), IsStroke = true, StrokeWidth = 1.5f * k, IsAntialias = true };
                using var labelType = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);
                using var bodyType = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal);
                using var labelFont = new SKFont(labelType, 12.0f * wk);
                using var mainFont = new SKFont(labelType, 24.0f * wk);
                using var subFont = new SKFont(bodyType, 14.5f * wk);
                using var labelPaint = new SKPaint { Color = labelSk, IsAntialias = true };
                using var mainPaint = new SKPaint { Color = mainSk, IsAntialias = true };
                using var subPaint = new SKPaint { Color = subSk, IsAntialias = true };

                float y = defY;
                var coords = s.LockScreenWidgetCoords ?? new Dictionary<string, float[]>();
                foreach (var c in cards)
                {
                    float cx = defX;
                    float cy = y;
                    if (coords.TryGetValue(c.Id, out float[] norm) && norm != null && norm.Length >= 2)
                    {
                        cx = Math.Clamp(norm[0], 0.0f, 1.0f) * Math.Max(1.0f, w - cardW);
                        cy = Math.Clamp(norm[1], 0.0f, 1.0f) * Math.Max(1.0f, h - cardH);
                    }
                    var rect = new SKRect(cx, cy, cx + cardW, cy + cardH);
                    var rrect = new SKRoundRect(rect, 20.0f * wk, 20.0f * wk);

                    canvas.Save();
                    canvas.ClipRoundRect(rrect, SKClipOperation.Intersect, true);
                    canvas.DrawBitmap(srcBmp, 0, 0, blurPaint);
                    canvas.DrawRoundRect(rrect, tintPaint);
                    canvas.Restore();
                    canvas.DrawRoundRect(rrect, borderPaint);

                    canvas.DrawText(c.Label, rect.Left + 20 * wk, rect.Top + 26 * wk, SKTextAlign.Left, labelFont, labelPaint);
                    canvas.DrawText(c.Main, rect.Left + 20 * wk, rect.Top + 56 * wk, SKTextAlign.Left, mainFont, mainPaint);
                    canvas.DrawText(c.Sub, rect.Left + 20 * wk, rect.Top + 80 * wk, SKTextAlign.Left, subFont, subPaint);
                    y += cardH + gap;
                }

                if (hasClock)
                {
                    DrawLockScreenCustomClock(canvas, srcBmp, blurPaint, tintPaint, borderPaint, s, w, h, k, wk, mainSk, subSk, labelType, bodyType, coords);
                }

                string cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenPixel", "wallpaper-cache");
                Directory.CreateDirectory(cacheDir);
                string outPath = Path.Combine(cacheDir, "openpixel-lockscreen-composed.jpg");
                using var img = surface.Snapshot();
                using var data = img.Encode(SKEncodedImageFormat.Jpeg, 94);
                using var fs = File.Create(outPath);
                data.SaveTo(fs);
                return outPath;
            }
            catch
            {
                return baseImagePath;
            }
        }

        private static readonly byte[,] LockDot5x7 =
        {
            { 0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110 },
            { 0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110 },
            { 0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111 },
            { 0b11110, 0b00001, 0b00001, 0b01110, 0b00001, 0b00001, 0b11110 },
            { 0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010 },
            { 0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110 },
            { 0b01110, 0b10000, 0b11110, 0b10001, 0b10001, 0b10001, 0b01110 },
            { 0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000 },
            { 0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110 },
            { 0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00001, 0b01110 }
        };

        private static void DrawLockScreenCustomClock(
            SKCanvas canvas, SKBitmap srcBmp, SKPaint blurPaint, SKPaint tintPaint, SKPaint borderPaint,
            AppSettings s, int w, int h, float k, float wk, SKColor mainSk, SKColor subSk,
            SKTypeface boldType, SKTypeface regType, Dictionary<string, float[]> coords)
        {
            var now = DateTime.Now;
            string style = (s.DayClockStyle ?? "mond").ToLowerInvariant();
            float ck = k * (Math.Clamp(s.LockScreenClockScalePercent, 50, 200) / 100.0f);
            Color cc = Color.FromArgb(s.LockScreenClockColorArgb == 0 ? Color.White.ToArgb() : s.LockScreenClockColorArgb);
            SKColor clkMain = new(cc.R, cc.G, cc.B, 255);
            SKColor clkSub = new(cc.R, cc.G, cc.B, 200);

            float boxW = 540.0f * ck;
            float boxH = 220.0f * ck;
            float nx = 0.50f, ny = 0.42f;
            if (coords.TryGetValue("clock", out float[] norm) && norm != null && norm.Length >= 2)
            {
                nx = Math.Clamp(norm[0], 0.0f, 1.0f);
                ny = Math.Clamp(norm[1], 0.0f, 1.0f);
            }
            float bx = nx * Math.Max(1.0f, w - boxW);
            float by = ny * Math.Max(1.0f, h - boxH);
            float cx = bx + boxW * 0.5f;
            float cy = by + boxH * 0.5f;

            using var shadowPaint = new SKPaint { Color = new SKColor(0, 0, 0, 125), IsAntialias = true };
            using var inkPaint = new SKPaint { Color = clkMain, IsAntialias = true };
            using var mutedPaint = new SKPaint { Color = clkSub, IsAntialias = true };
            using var monoType = SKTypeface.FromFamilyName("Consolas", SKFontStyle.Bold) ?? boldType;
            using var thinType = SKTypeface.FromFamilyName("Segoe UI Light", SKFontStyle.Normal) ?? regType;

            string timeStr = s.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
            string hh = s.Use24HourClock ? now.ToString("HH") : now.ToString("hh");
            string mm = now.ToString("mm");
            string dateStr = now.ToString("dddd, MMMM d");
            wk = ck;

            // Helper: optical Liquid Glass glyph fill (clips blurred wallpaper inside letter outlines + frosted tint + specular rim)
            void DrawGlassGlyphText(string txt, SKFont fnt, float tx, float ty, float scaleX, float scaleY, byte tintA, float rimW)
            {
                using var path = fnt.GetTextPath(txt, new SKPoint(0, 0));
                var bounds = path.Bounds;
                var m = SKMatrix.CreateScale(scaleX, scaleY);
                path.Transform(m);
                var sb = path.Bounds;
                path.Offset(tx - sb.MidX, ty - sb.MidY);

                // Soft drop shadow
                using var dropPath = new SKPath(path);
                dropPath.Offset(0, 6.0f * ck);
                using var dropBlur = SKImageFilter.CreateBlur(10.0f * ck, 10.0f * ck);
                using var dropP = new SKPaint { Color = new SKColor(0, 0, 0, 105), ImageFilter = dropBlur, IsAntialias = true };
                canvas.DrawPath(dropPath, dropP);

                // Clipped refracted wallpaper blur inside glyph outlines
                canvas.Save();
                canvas.ClipPath(path, SKClipOperation.Intersect, true);
                canvas.DrawBitmap(srcBmp, 0, 0, blurPaint);
                using var fillTint = new SKPaint { Color = new SKColor(clkMain.Red, clkMain.Green, clkMain.Blue, tintA), IsAntialias = true };
                canvas.DrawPath(path, fillTint);
                canvas.Restore();

                // Crisp specular Liquid Glass rim
                using var rimP = new SKPaint { Color = new SKColor(255, 255, 255, 175), IsStroke = true, StrokeWidth = rimW * ck, IsAntialias = true };
                canvas.DrawPath(path, rimP);
            }

            if (style == "glasstall")
            {
                using var tf = new SKFont(boldType, 120.0f * ck);
                using var df = new SKFont(boldType, 20.0f * ck);
                canvas.DrawText(dateStr.ToUpperInvariant(), cx, cy - 92.0f * ck, SKTextAlign.Center, df, mutedPaint);
                DrawGlassGlyphText($"{hh}:{mm}", tf, cx, cy + 12.0f * ck, 0.72f, 1.55f, 88, 2.2f);
                return;
            }
            if (style == "glassthin")
            {
                using var tf = new SKFont(thinType, 134.0f * ck);
                using var df = new SKFont(regType, 20.0f * ck);
                canvas.DrawText(dateStr, cx, cy - 76.0f * ck, SKTextAlign.Center, df, mutedPaint);
                DrawGlassGlyphText($"{hh}:{mm}", tf, cx, cy + 12.0f * ck, 1.0f, 1.08f, 115, 1.5f);
                return;
            }
            if (style == "glassstencil")
            {
                using var tf = new SKFont(boldType, 130.0f * ck);
                using var df = new SKFont(boldType, 19.0f * ck);
                canvas.DrawText(dateStr.ToUpperInvariant(), cx, cy - 78.0f * ck, SKTextAlign.Center, df, mutedPaint);
                DrawGlassGlyphText($"{hh}:{mm}", tf, cx, cy + 10.0f * ck, 1.06f, 1.06f, 64, 3.0f);
                return;
            }
            if (style == "ansi")
            {
                var fr = new SKRect(cx - 225 * ck, cy - 76 * ck, cx + 225 * ck, cy + 76 * ck);
                var rr = new SKRoundRect(fr, 14 * ck, 14 * ck);
                canvas.Save();
                canvas.ClipRoundRect(rr, SKClipOperation.Intersect, true);
                canvas.DrawBitmap(srcBmp, 0, 0, blurPaint);
                canvas.DrawRoundRect(rr, tintPaint);
                canvas.Restore();
                SKColor termCol = (clkMain.Red > 240 && clkMain.Green > 240 && clkMain.Blue > 240) ? new SKColor(255, 184, 48, 255) : clkMain;
                using var termP = new SKPaint { Color = termCol, IsAntialias = true };
                using var termBorder = new SKPaint { Color = new SKColor(termCol.Red, termCol.Green, termCol.Blue, 115), IsStroke = true, StrokeWidth = 1.8f * ck, IsAntialias = true };
                canvas.DrawRoundRect(rr, termBorder);
                using var pFont = new SKFont(monoType, 13.0f * ck);
                using var tFont = new SKFont(monoType, 72.0f * ck);
                canvas.DrawText($"openpixel@win:~$ date +\"%H:%M\"  # {now:ddd MMM dd}", fr.Left + 16 * ck, fr.Top + 26 * ck, SKTextAlign.Left, pFont, mutedPaint);
                canvas.DrawText($"[{hh}:{mm}]_", cx, fr.Bottom - 28 * ck, SKTextAlign.Center, tFont, termP);
                return;
            }

            if (style == "flip")
            {
                float tileW = 165.0f * wk, tileH = 148.0f * wk, gap = 18.0f * wk;
                float sx = cx - tileW - gap * 0.5f, sy = cy - tileH * 0.5f - 10.0f * wk;
                using var digitFont = new SKFont(monoType, 86.0f * wk);
                using var hingePaint = new SKPaint { Color = new SKColor(8, 9, 12, 200), StrokeWidth = 3.0f * wk, IsAntialias = true };
                foreach (var (tx, digits) in new[] { (sx, hh), (sx + tileW + gap, mm) })
                {
                    var tr = new SKRect(tx, sy, tx + tileW, sy + tileH);
                    var rr = new SKRoundRect(tr, 20.0f * wk, 20.0f * wk);
                    canvas.Save();
                    canvas.ClipRoundRect(rr, SKClipOperation.Intersect, true);
                    canvas.DrawBitmap(srcBmp, 0, 0, blurPaint);
                    canvas.DrawRoundRect(rr, tintPaint);
                    canvas.Restore();
                    canvas.DrawRoundRect(rr, borderPaint);
                    canvas.DrawText(digits, tr.MidX, tr.MidY + 30.0f * wk, SKTextAlign.Center, digitFont, inkPaint);
                    canvas.DrawLine(tr.Left + 6 * wk, tr.MidY, tr.Right - 6 * wk, tr.MidY, hingePaint);
                }
                using var df = new SKFont(boldType, 16.0f * wk);
                canvas.DrawText(dateStr.ToUpperInvariant(), cx, sy + tileH + 28.0f * wk, SKTextAlign.Center, df, mutedPaint);
            }
            else if (style == "pixel")
            {
                string t = hh + mm;
                float step = 15.0f * wk, r = 5.2f * wk, dW = 5 * step, dGap = 16.0f * wk, cW = 18.0f * wk;
                float totW = dW * 4 + dGap * 2 + cW + dGap * 2;
                float totH = 7 * step;
                float sx = cx - totW * 0.5f, sy = cy - totH * 0.5f - 10.0f * wk;
                using var dimPaint = new SKPaint { Color = new SKColor(mainSk.Red, mainSk.Green, mainSk.Blue, 38), IsAntialias = true };
                void DrawD(int d, float ox)
                {
                    if (d < 0 || d > 9) return;
                    for (int row = 0; row < 7; row++)
                    {
                        byte bits = LockDot5x7[d, row];
                        for (int col = 0; col < 5; col++)
                        {
                            bool on = ((bits >> (4 - col)) & 1) != 0;
                            canvas.DrawCircle(ox + col * step + step * 0.5f, sy + row * step + step * 0.5f, on ? r : r * 0.8f, on ? inkPaint : dimPaint);
                        }
                    }
                }
                float x = sx;
                DrawD(t[0] - '0', x); x += dW + dGap;
                DrawD(t[1] - '0', x); x += dW + dGap;
                canvas.DrawCircle(x + cW * 0.5f, sy + 2.5f * step, r, inkPaint);
                canvas.DrawCircle(x + cW * 0.5f, sy + 4.5f * step, r, inkPaint);
                x += cW + dGap;
                DrawD(t[2] - '0', x); x += dW + dGap;
                DrawD(t[3] - '0', x);
                using var df = new SKFont(monoType, 16.0f * wk);
                canvas.DrawText(dateStr.ToUpperInvariant(), cx, sy + totH + 28.0f * wk, SKTextAlign.Center, df, mutedPaint);
            }
            else if (style == "vertical")
            {
                using var bigFont = new SKFont(boldType, 108.0f * wk);
                using var dimInk = new SKPaint { Color = new SKColor(mainSk.Red, mainSk.Green, mainSk.Blue, 180), IsAntialias = true };
                canvas.DrawText(hh, cx + 3 * wk, cy - 12 * wk + 3 * wk, SKTextAlign.Center, bigFont, shadowPaint);
                canvas.DrawText(hh, cx, cy - 12 * wk, SKTextAlign.Center, bigFont, inkPaint);
                canvas.DrawText(mm, cx + 3 * wk, cy + 78 * wk + 3 * wk, SKTextAlign.Center, bigFont, shadowPaint);
                canvas.DrawText(mm, cx, cy + 78 * wk, SKTextAlign.Center, bigFont, dimInk);
            }
            else if (style == "cyber")
            {
                var fr = new SKRect(cx - 210 * wk, cy - 68 * wk, cx + 210 * wk, cy + 68 * wk);
                var rr = new SKRoundRect(fr, 14 * wk, 14 * wk);
                canvas.Save();
                canvas.ClipRoundRect(rr, SKClipOperation.Intersect, true);
                canvas.DrawBitmap(srcBmp, 0, 0, blurPaint);
                canvas.DrawRoundRect(rr, tintPaint);
                canvas.Restore();
                SKColor cyCol = (mainSk.Red > 240 && mainSk.Green > 240 && mainSk.Blue > 240) ? new SKColor(0, 232, 255, 255) : mainSk;
                using var cyPaint = new SKPaint { Color = cyCol, IsAntialias = true };
                using var cyBorder = new SKPaint { Color = new SKColor(cyCol.Red, cyCol.Green, cyCol.Blue, 120), IsStroke = true, StrokeWidth = 2.0f * wk, IsAntialias = true };
                canvas.DrawRoundRect(rr, cyBorder);
                using var hdrFont = new SKFont(monoType, 13.0f * wk);
                using var timeFont = new SKFont(monoType, 68.0f * wk);
                canvas.DrawText($"OPENPIXEL // {now:ddd dd MMM}".ToUpperInvariant(), fr.Left + 18 * wk, fr.Top + 26 * wk, SKTextAlign.Left, hdrFont, mutedPaint);
                canvas.DrawText($"{hh}:{mm}", cx, fr.Bottom - 26 * wk, SKTextAlign.Center, timeFont, cyPaint);
            }
            else if (style == "sonoma")
            {
                using var df = new SKFont(boldType, 22.0f * wk);
                using var tf = new SKFont(boldType, 112.0f * wk);
                canvas.DrawText(dateStr, cx + 2 * wk, cy - 52 * wk + 2 * wk, SKTextAlign.Center, df, shadowPaint);
                canvas.DrawText(dateStr, cx, cy - 52 * wk, SKTextAlign.Center, df, mutedPaint);
                canvas.DrawText($"{hh}:{mm}", cx + 3 * wk, cy + 48 * wk + 4 * wk, SKTextAlign.Center, tf, shadowPaint);
                canvas.DrawText($"{hh}:{mm}", cx, cy + 48 * wk, SKTextAlign.Center, tf, inkPaint);
            }
            else // mond
            {
                string wd = string.Join("  ", now.ToString("dddd").ToUpperInvariant().ToCharArray());
                using var wf = new SKFont(boldType, 44.0f * wk);
                using var df = new SKFont(regType, 20.0f * wk);
                using var tf = new SKFont(regType, 22.0f * wk);
                canvas.DrawText(wd, cx + 2 * wk, cy - 22 * wk + 2 * wk, SKTextAlign.Center, wf, shadowPaint);
                canvas.DrawText(wd, cx, cy - 22 * wk, SKTextAlign.Center, wf, inkPaint);
                canvas.DrawText(now.ToString("dd MMMM, yyyy.").ToUpperInvariant(), cx, cy + 16 * wk, SKTextAlign.Center, df, mutedPaint);
                canvas.DrawText($"- {timeStr} -", cx, cy + 48 * wk, SKTextAlign.Center, tf, inkPaint);
            }
        }

        private static string ExtractVideoFrameForLockScreen(string videoPath)
        {
            try
            {
                string cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenPixel", "wallpaper-cache");
                Directory.CreateDirectory(cacheDir);
                string stamp = File.GetLastWriteTimeUtc(videoPath).Ticks.ToString();
                string outFile = Path.Combine(cacheDir, "lock-vid-" + Math.Abs((long)(videoPath + stamp).GetHashCode()) + ".jpg");
                if (File.Exists(outFile) && new FileInfo(outFile).Length > 1024) return outFile;

                // Use Windows Shell thumbnail provider (zero external dependencies, fast, high-res)
                Guid shellItem2Guid = new("7E9FB0D3-919F-4307-AB2E-9B1860310C93");
                if (SHCreateItemFromParsingName(videoPath, IntPtr.Zero, ref shellItem2Guid, out IShellItemImageFactory factory) == 0 && factory != null)
                {
                    try
                    {
                        var size = new SIZE_LS { cx = 1920, cy = 1080 };
                        if (factory.GetImage(size, 0x00000000, out IntPtr hBitmap) == 0 && hBitmap != IntPtr.Zero)
                        {
                            try
                            {
                                using var bmp = Image.FromHbitmap(hBitmap);
                                bmp.Save(outFile, ImageFormat.Jpeg);
                                return outFile;
                            }
                            finally { DeleteObjectLs(hBitmap); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(factory); }
                }
            }
            catch { }
            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE_LS { public int cx; public int cy; }

        [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(SIZE_LS size, uint flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
        private static extern bool DeleteObjectLs(IntPtr hObject);
    }
}
