using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenPixel.UI
{
    // ========================================================================
    // Real application icons for the bottom notch taskbar.
    //
    // Pinned entries resolve the icon of the .lnk target through the shell;
    // running windows ask the window itself (WM_GETICON), then its class, then
    // its executable. If none of those yield an icon the caller draws a neutral
    // placeholder - it is never replaced with an invented logo.
    // ========================================================================
    public static class AppIcons
    {
        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_LARGEICON = 0x000000000;
        private const uint SHGFI_SMALLICON = 0x000000001;
        private const int WM_GETICON = 0x007F;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;
        private const int ICON_SMALL2 = 2;
        private const int GCLP_HICON = -14;
        private const int GCLP_HICONSM = -34;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtrW(IntPtr hWnd, int nIndex);

        private static readonly Dictionary<string, Bitmap> Cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new();

        public static Bitmap ForShortcut(string shortcutOrExePath)
        {
            if (string.IsNullOrWhiteSpace(shortcutOrExePath)) return null;
            lock (Sync)
            {
                if (Cache.TryGetValue(shortcutOrExePath, out Bitmap cached)) return cached;
            }

            Bitmap bitmap = ExtractFromShell(shortcutOrExePath);
            lock (Sync)
            {
                if (Cache.Count > 256)
                {
                    // Never dispose bitmaps that may still be drawing on the UI thread; just drop old dictionary entries.
                    Cache.Clear();
                }
                Cache[shortcutOrExePath] = bitmap;
            }
            return bitmap;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        private static readonly Dictionary<IntPtr, (Bitmap Icon, long CachedMs)> WindowIconCache = new();

        public static Bitmap ForWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            long now = Environment.TickCount64;
            lock (Sync)
            {
                if (WindowIconCache.TryGetValue(hwnd, out var cached) && (now - cached.CachedMs) < 5000)
                    return cached.Icon;
            }
            Bitmap result = null;
            try
            {
                IntPtr icon = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_BIG), IntPtr.Zero);
                if (icon == IntPtr.Zero) icon = GetClassLongPtrW(hwnd, GCLP_HICON);
                if (icon == IntPtr.Zero) icon = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_SMALL2), IntPtr.Zero);
                if (icon == IntPtr.Zero) icon = SendMessageW(hwnd, WM_GETICON, new IntPtr(ICON_SMALL), IntPtr.Zero);
                if (icon == IntPtr.Zero) icon = GetClassLongPtrW(hwnd, GCLP_HICONSM);
                if (icon != IntPtr.Zero)
                {
                    using Icon managed = Icon.FromHandle(icon);
                    using Bitmap raw = managed.ToBitmap();
                    result = Normalise(raw);
                }
                else
                {
                    // UWP / ApplicationFrameHost fallback (Windows Settings, Calculator, Store, Photos, etc.)
                    result = TryExtractUwpWindowIcon(hwnd);
                }
            }
            catch { }
            lock (Sync)
            {
                if (WindowIconCache.Count > 128) WindowIconCache.Clear();
                WindowIconCache[hwnd] = (result, now);
            }
            return result;
        }

        private static readonly Dictionary<IntPtr, Bitmap> UwpHwndCache = new();

        private static Bitmap TryExtractUwpWindowIcon(IntPtr hwnd)
        {
            lock (Sync)
            {
                if (UwpHwndCache.TryGetValue(hwnd, out Bitmap cached)) return cached;
            }

            try
            {
                GetWindowThreadProcessId(hwnd, out uint hostPid);
                uint targetPid = hostPid;

                // For ApplicationFrameHost, find the real UWP CoreWindow child process
                EnumChildWindows(hwnd, (child, _) =>
                {
                    var cls = new System.Text.StringBuilder(64);
                    GetClassNameW(child, cls, cls.Capacity);
                    if (cls.ToString().Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                    {
                        GetWindowThreadProcessId(child, out uint cpid);
                        if (cpid != 0 && cpid != hostPid)
                        {
                            targetPid = cpid;
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);

                string exePath = null;
                try
                {
                    using var p = Process.GetProcessById((int)targetPid);
                    exePath = p.MainModule?.FileName;
                }
                catch { }

                Bitmap bmp = null;
                if (!string.IsNullOrEmpty(exePath))
                {
                    bmp = TryExtractAppxLogo(Path.GetDirectoryName(exePath));
                    if (bmp == null) bmp = ExtractFromShell(exePath);
                }

                if (bmp != null)
                {
                    lock (Sync)
                    {
                        if (UwpHwndCache.Count > 64) UwpHwndCache.Clear();
                        UwpHwndCache[hwnd] = bmp;
                    }
                }
                return bmp;
            }
            catch { return null; }
        }

        private static Bitmap TryExtractAppxLogo(string appDir)
        {
            if (string.IsNullOrEmpty(appDir) || !Directory.Exists(appDir)) return null;
            try
            {
                string manifest = Path.Combine(appDir, "AppxManifest.xml");
                if (!File.Exists(manifest)) return null;
                string xml = File.ReadAllText(manifest);
                var m = System.Text.RegularExpressions.Regex.Match(xml, @"(?:Square44x44Logo|Square150x150Logo|Logo)\s*=\s*""([^""]+)""");
                if (!m.Success) return null;
                string rel = m.Groups[1].Value.Replace('/', '\\');
                string basePath = Path.Combine(appDir, rel);
                string dir = Path.GetDirectoryName(basePath);
                string stem = Path.GetFileNameWithoutExtension(basePath);
                string ext = Path.GetExtension(basePath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

                // Pick highest-resolution full-color PNG variant (skip high-contrast monochrome black/white variants).
                string best = File.Exists(basePath) ? basePath : null;
                int bestScore = best != null ? 10 : -1;
                foreach (string f in Directory.EnumerateFiles(dir, stem + "*" + ext))
                {
                    string name = Path.GetFileName(f);
                    if (name.Contains("contrast-black", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("contrast-white", StringComparison.OrdinalIgnoreCase))
                        continue;

                    int score = 20;
                    if (name.Contains("altform-unplated", StringComparison.OrdinalIgnoreCase)) score += 60;
                    if (name.Contains("targetsize-256", StringComparison.OrdinalIgnoreCase)) score += 50;
                    else if (name.Contains("targetsize-96", StringComparison.OrdinalIgnoreCase)) score += 45;
                    else if (name.Contains("targetsize-64", StringComparison.OrdinalIgnoreCase)) score += 40;
                    else if (name.Contains("targetsize-48", StringComparison.OrdinalIgnoreCase)) score += 35;
                    else if (name.Contains("scale-400", StringComparison.OrdinalIgnoreCase)) score += 38;
                    else if (name.Contains("scale-200", StringComparison.OrdinalIgnoreCase)) score += 30;
                    else if (name.Contains("scale-150", StringComparison.OrdinalIgnoreCase)) score += 22;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = f;
                    }
                }
                if (string.IsNullOrEmpty(best) || !File.Exists(best)) return null;
                using var img = Image.FromFile(best);
                using var raw = new Bitmap(img);
                return Normalise(raw);
            }
            catch { return null; }
        }

        // Real HD Windows Recycle Bin stock icon (switches between empty and full automatically).
        private const uint SIID_RECYCLER = 31;
        private const uint SIID_RECYCLERFULL = 32;
        private const uint SHGSI_ICON = 0x000000100;
        private const uint SHGSI_LARGEICON = 0x000000000;
        private const uint SHGSI_SYSICONINDEX = 0x000004000;
        private const int SHIL_EXTRALARGE = 2; // 48x48
        private const int SHIL_JUMBO = 4;      // 256x256
        private static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHSTOCKICONINFO
        {
            public uint cbSize;
            public IntPtr hIcon;
            public int iSysImageIndex;
            public int iIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IImageList
        {
            int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
            int ReplaceIcon(int i, IntPtr hicon, ref int pi);
            int SetOverlayImage(int iImage, int iOverlay);
            int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
            int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
            int Draw(IntPtr pimldp);
            int Remove(int i);
            int GetIcon(int i, int flags, out IntPtr picon);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref SHSTOCKICONINFO psii);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll")]
        private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList ppv);

        private const uint SHGFI_SYSICONINDEX = 0x000004000;

        private static Bitmap _trashIconEmpty;
        private static Bitmap _trashIconFull;
        private static bool _trashEmptyChecked;
        private static bool _trashFullChecked;
        private static volatile bool _trashWasFull;
        private static volatile bool _trashCheckInFlight;
        private static long _lastTrashCheckMs;

        public static Bitmap ForRecycleBin()
        {
            long now = Environment.TickCount64;
            if (!_trashCheckInFlight && now - _lastTrashCheckMs > 8000)
            {
                _lastTrashCheckMs = now;
                _trashCheckInFlight = true;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        var rb = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
                        if (SHQueryRecycleBinW(null, ref rb) == 0)
                            _trashWasFull = rb.i64NumItems > 0;
                    }
                    catch { }
                    finally { _trashCheckInFlight = false; }
                });
            }
            if (_trashWasFull)
            {
                if (!_trashFullChecked) { _trashFullChecked = true; _trashIconFull = ExtractStockIcon(SIID_RECYCLERFULL); }
                return _trashIconFull;
            }
            if (!_trashEmptyChecked) { _trashEmptyChecked = true; _trashIconEmpty = ExtractStockIcon(SIID_RECYCLER); }
            return _trashIconEmpty;
        }

        private static Bitmap ExtractStockIcon(uint siid)
        {
            try
            {
                var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
                if (SHGetStockIconInfo(siid, SHGSI_SYSICONINDEX | SHGSI_ICON, ref info) == 0)
                {
                    Bitmap jumbo = TryGetJumboFromSystemImageList(info.iSysImageIndex);
                    if (jumbo != null)
                    {
                        if (info.hIcon != IntPtr.Zero) DestroyIcon(info.hIcon);
                        return jumbo;
                    }
                    if (info.hIcon != IntPtr.Zero)
                    {
                        try
                        {
                            using Icon ic = Icon.FromHandle(info.hIcon);
                            using Bitmap raw = ic.ToBitmap();
                            return Normalise(raw);
                        }
                        finally { DestroyIcon(info.hIcon); }
                    }
                }
            }
            catch { }
            return null;
        }

        private static Bitmap TryGetJumboFromSystemImageList(int sysIconIndex)
        {
            if (sysIconIndex < 0) return null;
            foreach (int listKind in new[] { SHIL_JUMBO, SHIL_EXTRALARGE })
            {
                try
                {
                    Guid iid = IID_IImageList;
                    if (SHGetImageList(listKind, ref iid, out IImageList il) == 0 && il != null)
                    {
                    try
                    {
                        if (il.GetIcon(sysIconIndex, 1 /* ILD_TRANSPARENT */, out IntPtr hIcon) == 0 && hIcon != IntPtr.Zero)
                        {
                            try
                            {
                                using Icon ic = Icon.FromHandle(hIcon);
                                using Bitmap raw = ic.ToBitmap();
                                if (raw.Width >= 32 && raw.Height >= 32)
                                    return Normalise(raw);
                            }
                            finally { DestroyIcon(hIcon); }
                        }
                    }
                    finally { try { Marshal.ReleaseComObject(il); } catch { } }
                    }
                }
                catch { }
            }
            return null;
        }

        public static Bitmap ForAumid(string aumid)
        {
            if (string.IsNullOrWhiteSpace(aumid)) return null;
            string key = "aumid:" + aumid;
            lock (Sync)
            {
                // Always return cached result (including null misses!) so the UI thread NEVER re-scans the registry at 83 Hz.
                if (Cache.TryGetValue(key, out Bitmap cached)) return cached;
            }
            Bitmap found = null;
            try
            {
                int bang = aumid.IndexOf('!');
                string pfn = bang > 0 ? aumid.Substring(0, bang) : aumid;
                int us = pfn.IndexOf('_');
                string pkgName = us > 0 ? pfn.Substring(0, us) : pfn;
                string pubHash = us > 0 ? pfn.Substring(us + 1) : "";

                using var baseKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
                if (baseKey != null)
                {
                    foreach (string sub in baseKey.GetSubKeyNames())
                    {
                        // Exact PackageName + PublisherId match prevents OpenAI.Codex matching OpenAI.CodexPrimaryRuntime!
                        if (!sub.StartsWith(pkgName + "_", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrEmpty(pubHash) && !sub.EndsWith("__" + pubHash, StringComparison.OrdinalIgnoreCase)) continue;

                        using var pk = baseKey.OpenSubKey(sub);
                        string root = pk?.GetValue("PackageRootFolder") as string;
                        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                        {
                            found = TryExtractAppxLogo(root);
                            if (found != null) break;
                        }
                    }
                }
            }
            catch { }
            lock (Sync) Cache[key] = found;
            return found;
        }

        // Resolves the executable behind a .lnk through the shell, then takes
        // its icon. Prefers HD shell / AppX icons over low-res 32px WM_GETICON icons.
        public static Bitmap ForPinnedShortcut(string shortcutPath, IntPtr runningWindow)
        {
            if (!string.IsNullOrWhiteSpace(shortcutPath))
            {
                if (shortcutPath.StartsWith("aumid:", StringComparison.OrdinalIgnoreCase))
                {
                    Bitmap aIcon = ForAumid(shortcutPath.Substring(6));
                    if (aIcon != null) return aIcon;
                }
                else
                {
                    Bitmap hd = ForShortcut(shortcutPath);
                    if (hd != null) return hd;
                }
            }
            if (runningWindow != IntPtr.Zero)
            {
                Bitmap live = ForWindow(runningWindow);
                if (live != null) return live;
            }
            return null;
        }

        // Friendly notification sender names (coding agents, shells) mapped to the
        // process/executable names that actually own their icons.
        private static readonly Dictionary<string, string[]> AppNameAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Claude Code"] = new[] { "claude", "claude-code" },
            ["Claude"] = new[] { "claude" },
            ["Codex"] = new[] { "codex", "openai-codex" },
            ["Free Buff"] = new[] { "freebuff", "free-buff", "buff" },
            ["Freebuff"] = new[] { "freebuff", "free-buff", "buff" },
            ["Antigravity"] = new[] { "antigravity" },
            ["Hermes"] = new[] { "hermes" }
        };

        // A miss is cached briefly and retried: caching it forever meant an agent
        // that started after the first notification never got its real icon.
        private static readonly Dictionary<string, (Bitmap Icon, long CheckedMs)> AppNameCache = new(StringComparer.OrdinalIgnoreCase);
        private const long AppNameMissRetryMs = 15000;

        public static Bitmap ForAppName(string appName, int processId = 0)
        {
            if (processId > 0)
            {
                Bitmap byPid = ForProcessId((uint)processId);
                if (byPid != null) return byPid;
            }
            if (string.IsNullOrWhiteSpace(appName)) return null;

            string key = appName.Trim();
            // Never let browser window titles containing "OpenPixel" (e.g. GitHub tab in Opera Air)
            // hijack OpenPixel's own welcome / system notification icon.
            if (key.Equals("OpenPixel", StringComparison.OrdinalIgnoreCase))
                return null;
            long now = Environment.TickCount64;
            lock (Sync)
            {
                if (AppNameCache.TryGetValue(key, out var cached))
                {
                    if (cached.Icon != null) return cached.Icon;
                    if (now - cached.CheckedMs < AppNameMissRetryMs) return null;
                }
            }

            var names = new List<string> { key };
            if (AppNameAliases.TryGetValue(key, out string[] aliases)) names.AddRange(aliases);

            Bitmap found = null;

            // 1. Check running processes matching the sender app name (or an alias such
            //    as "Claude Code" -> claude.exe, "Free Buff" -> freebuff.exe)
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        string pn = (p.ProcessName ?? "").Replace(" ", "").ToLowerInvariant();
                        string wt = (p.MainWindowTitle ?? "").Replace(" ", "").ToLowerInvariant();
                        bool matches = false;
                        foreach (string candidate in names)
                        {
                            string norm = candidate.Replace(" ", "").ToLowerInvariant();
                            if (norm.Length < 2) continue;
                            if (pn == norm || pn.Contains(norm) || (norm.Contains(pn) && pn.Length >= 4) ||
                                (!string.IsNullOrEmpty(wt) && wt.Contains(norm) && norm.Length >= 4))
                            {
                                matches = true;
                                break;
                            }
                        }
                        if (!matches) continue;

                        string exe = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe))
                        {
                            found = ForShortcut(exe);
                            if (found != null) break;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }

            // 2. Fallback: search Start Menu shortcuts for the app name
            if (found == null)
            {
                string[] roots =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
                };
                foreach (string root in roots)
                {
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                    try
                    {
                        foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                        {
                            string fname = Path.GetFileNameWithoutExtension(lnk).Replace(" ", "").ToLowerInvariant();
                            bool matches = false;
                            foreach (string candidate in names)
                            {
                                string norm = candidate.Replace(" ", "").ToLowerInvariant();
                                if (norm.Length >= 3 && (fname.Contains(norm) || (norm.Contains(fname) && fname.Length >= 4)))
                                {
                                    matches = true;
                                    break;
                                }
                            }
                            if (!matches) continue;
                            found = ForShortcut(lnk);
                            if (found != null) break;
                        }
                    }
                    catch { }
                    if (found != null) break;
                }
            }

            lock (Sync)
            {
                AppNameCache[key] = (found, now);
            }
            return found;
        }

        public static Bitmap ForProcessId(uint pid)
        {
            if (pid == 0) return null;
            try
            {
                using Process p = Process.GetProcessById((int)pid);
                string path = p.MainModule?.FileName;
                return string.IsNullOrEmpty(path) ? null : ForShortcut(path);
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveShortcutTargetForIcon(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                return path;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t == null) return path;
                dynamic shell = Activator.CreateInstance(t);
                try
                {
                    dynamic sc = shell.CreateShortcut(path);
                    string target = (string)sc.TargetPath;
                    if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
                        return target;
                }
                finally { try { Marshal.ReleaseComObject(shell); } catch { } }
            }
            catch { }
            return path;
        }

        private static Bitmap ExtractFromShell(string path)
        {
            try
            {
                // Resolve .lnk shortcuts to their target .exe so Windows never bakes blue shortcut arrows onto icons
                string resolved = ResolveShortcutTargetForIcon(path);
                if (resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Bitmap appx = TryExtractAppxLogo(Path.GetDirectoryName(resolved));
                    if (appx != null) return appx;
                }
                var info = new SHFILEINFO();
                IntPtr result = SHGetFileInfoW(resolved, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX | SHGFI_LARGEICON);
                if (result != IntPtr.Zero)
                {
                    Bitmap jumbo = TryGetJumboFromSystemImageList(info.iIcon);
                    if (jumbo != null) return jumbo;
                }

                info = new SHFILEINFO();
                uint flags = SHGFI_ICON | SHGFI_LARGEICON;
                result = SHGetFileInfoW(resolved, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
                if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                {
                    flags = SHGFI_ICON | SHGFI_SMALLICON;
                    result = SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
                }
                if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;

                try
                {
                    using Icon icon = Icon.FromHandle(info.hIcon);
                    using Bitmap raw = icon.ToBitmap();
                    return Normalise(raw);
                }
                finally
                {
                    DestroyIcon(info.hIcon);
                }
            }
            catch
            {
                return null;
            }
        }

        // 80x80 HD ARGB with transparent background (crisp past max 68px dock magnification while using 61% less RAM than 128x128).
        // Auto-crops excess transparent padding (fixes the classic Windows SHIL_JUMBO bug where
        // 32px/48px icons without a 256px resource get pasted tiny into the top-left corner!).
        private static Bitmap Normalise(Bitmap source)
        {
            const int size = 80;
            Rectangle srcCrop = FindContentBounds(source);
            var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(target))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;

                // Fit cropped content squarely inside 128x128 while preserving aspect ratio
                float scale = Math.Min((float)size / Math.Max(1, srcCrop.Width), (float)size / Math.Max(1, srcCrop.Height));
                float dw = srcCrop.Width * scale;
                float dh = srcCrop.Height * scale;
                float dx = (size - dw) * 0.5f;
                float dy = (size - dh) * 0.5f;
                g.DrawImage(source, new RectangleF(dx, dy, dw, dh), srcCrop, GraphicsUnit.Pixel);
            }
            return target;
        }

        private static Rectangle FindContentBounds(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            if (w <= 4 || h <= 4) return new Rectangle(0, 0, w, h);
            try
            {
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int minX = w, minY = h, maxX = -1, maxY = -1;
                    int stride = Math.Abs(bd.Stride);
                    byte[] buf = new byte[stride * h];
                    Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                    for (int y = 0; y < h; ++y)
                    {
                        int row = y * stride;
                        for (int x = 0; x < w; ++x)
                        {
                            byte a = buf[row + x * 4 + 3];
                            if (a > 12)
                            {
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                                if (y < minY) minY = y;
                                if (y > maxY) maxY = y;
                            }
                        }
                    }
                    if (maxX >= minX && maxY >= minY)
                    {
                        int cw = maxX - minX + 1;
                        int ch = maxY - minY + 1;
                        // Only crop if there is meaningful wasted transparent margin (>10%)
                        if (cw < w * 0.90f || ch < h * 0.90f)
                        {
                            int pad = Math.Max(1, (int)(Math.Max(cw, ch) * 0.03f));
                            int rx = Math.Max(0, minX - pad);
                            int ry = Math.Max(0, minY - pad);
                            int rw = Math.Min(w - rx, cw + pad * 2);
                            int rh = Math.Min(h - ry, ch + pad * 2);
                            return new Rectangle(rx, ry, rw, rh);
                        }
                    }
                }
                finally { bmp.UnlockBits(bd); }
            }
            catch { }
            return new Rectangle(0, 0, w, h);
        }
    }
}
