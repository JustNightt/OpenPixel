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
                if (Cache.Count > 128)
                {
                    foreach (Bitmap b in Cache.Values) b.Dispose();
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
                GetWindowThreadProcessId(hwnd, out uint wpid);
                try
                {
                    using var wp = Process.GetProcessById((int)wpid);
                    string wexe = wp.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(wexe) && !wexe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                        result = HighResIcon(wexe);
                }
                catch { }
                if (result != null)
                {
                    lock (Sync)
                    {
                        if (WindowIconCache.Count > 128) WindowIconCache.Clear();
                        WindowIconCache[hwnd] = (result, now);
                    }
                    return result;
                }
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

                // Pick best dark-background friendly / high-res scale variant
                string best = File.Exists(basePath) ? basePath : null;
                foreach (string f in Directory.EnumerateFiles(dir, stem + "*" + ext))
                {
                    string name = Path.GetFileName(f);
                    if (name.Contains("contrast-black", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("altform-unplated", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("targetsize-48", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("scale-200", StringComparison.OrdinalIgnoreCase))
                    {
                        best = f;
                        break;
                    }
                    if (best == null) best = f;
                }
                if (string.IsNullOrEmpty(best) || !File.Exists(best)) return null;
                using var img = Image.FromFile(best);
                using var raw = new Bitmap(img);
                return Normalise(raw);
            }
            catch { return null; }
        }

        // Resolves the executable behind a .lnk through the shell, then takes
        // its icon. Running processes are preferred because a shortcut's icon
        // can be stale after an update.
        public static Bitmap ForPinnedShortcut(string shortcutPath, IntPtr runningWindow)
        {
            if (runningWindow != IntPtr.Zero)
            {
                Bitmap live = ForWindow(runningWindow);
                if (live != null) return live;
            }
            return ForShortcut(shortcutPath);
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

        // ---- High-resolution shell icons (IShellItemImageFactory, up to 256 px) ----
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm); }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);
        [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int c, ref BITMAP bm);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);

        // Icon of an exe/lnk at 128 px with alpha, or null (caller falls back to the 32 px path).
        private static Bitmap HighResIcon(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                Guid iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out IShellItemImageFactory f) != 0 || f == null) return null;
                // SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY
                if (f.GetImage(new SIZE { cx = 128, cy = 128 }, 0x1 | 0x4, out IntPtr hbm) != 0 || hbm == IntPtr.Zero) return null;
                try
                {
                    var bm = new BITMAP();
                    if (GetObject(hbm, Marshal.SizeOf<BITMAP>(), ref bm) == 0 || bm.bmBits == IntPtr.Zero || bm.bmBitsPixel != 32) return null;
                    using var view = new Bitmap(bm.bmWidth, bm.bmHeight, bm.bmWidthBytes, PixelFormat.Format32bppPArgb, bm.bmBits);
                    // the shell hands back a bottom-up DIB: flip it upright
                    view.RotateFlip(RotateFlipType.RotateNoneFlipY);
                    return Normalise(view);
                }
                finally { DeleteObject(hbm); }
            }
            catch { return null; }
        }

        private static Bitmap ExtractFromShell(string path)
        {
            try
            {
                // Resolve .lnk shortcuts to their target .exe so Windows never bakes blue shortcut arrows onto icons
                string resolved = ResolveShortcutTargetForIcon(path);
                if (resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Bitmap hi = HighResIcon(resolved);
                    if (hi != null) return hi;
                    Bitmap appx = TryExtractAppxLogo(Path.GetDirectoryName(resolved));
                    if (appx != null) return appx;
                }
                var info = new SHFILEINFO();
                uint flags = SHGFI_ICON | SHGFI_LARGEICON;
                IntPtr result = SHGetFileInfoW(resolved, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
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

        // 32x32 ARGB with a transparent background and clean edges, cached once.
        private static Bitmap Normalise(Bitmap source)
        {
            const int size = 128;
            var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(target))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, size, size));
            }
            return target;
        }
    }
}
