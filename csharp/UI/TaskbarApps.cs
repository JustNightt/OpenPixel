using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // One dock entry: a pinned shortcut, a running window, or both.
    public sealed class TaskbarApp
    {
        public string Label = "";
        public string LaunchPath = "";
        public string ProcessName = "";
        public IntPtr Window = IntPtr.Zero;
        public readonly List<IntPtr> Windows = new();
        public uint ProcessId = 0;
        public bool IsActive = false;
        public int UnreadCount = 0;
        public Color Accent = Color.FromArgb(255, 78, 179, 255);

        public bool Running => Window != IntPtr.Zero;
        public string Initial => string.IsNullOrEmpty(Label) ? "?" : Label.Substring(0, 1).ToUpperInvariant();
    }

    // ========================================================================
    // Mirrors the real Windows taskbar: pinned shortcuts from Explorer's pinned
    // folder merged with visible top-level app windows. Icons are resolved from
    // the live window first, then the executable behind the shortcut.
    // ========================================================================
    public static class TaskbarApps
    {
        private static readonly Color[] Palette =
        {
            Color.FromArgb(255, 78, 179, 255),
            Color.FromArgb(255, 114, 137, 218),
            Color.FromArgb(255, 250, 189, 47),
            Color.FromArgb(255, 46, 204, 113),
            Color.FromArgb(255, 255, 143, 177),
            Color.FromArgb(255, 195, 166, 255),
            Color.FromArgb(255, 255, 179, 138)
        };

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        private static readonly List<TaskbarApp> Cached = new();
        private static long _lastRefreshMs;

        public static void ForceRefresh() => _lastRefreshMs = 0;

        private static readonly Dictionary<string, string> _lnkTargetCache = new(StringComparer.OrdinalIgnoreCase);

        private static string ResolveShortcutTargetProcess(string lnkPath)
        {
            if (string.IsNullOrWhiteSpace(lnkPath)) return "";
            lock (_lnkTargetCache)
            {
                if (_lnkTargetCache.TryGetValue(lnkPath, out string cached)) return cached;
            }
            string resolved = "";
            try
            {
                if (lnkPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    resolved = Path.GetFileNameWithoutExtension(lnkPath) ?? "";
                }
                else if (lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(lnkPath))
                {
                    Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                    if (shellType != null)
                    {
                        dynamic shell = Activator.CreateInstance(shellType);
                        dynamic shortcut = shell.CreateShortcut(lnkPath);
                        string target = shortcut.TargetPath as string ?? "";
                        if (!string.IsNullOrWhiteSpace(target))
                            resolved = Path.GetFileNameWithoutExtension(target) ?? "";
                    }
                }
            }
            catch { }
            lock (_lnkTargetCache) _lnkTargetCache[lnkPath] = resolved;
            return resolved;
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle)
        {
            if (haystack == null || needle == null || needle.Length == 0 || haystack.Length < needle.Length)
                return -1;
            int limit = haystack.Length - needle.Length;
            for (int i = 0; i <= limit; ++i)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; ++j)
                {
                    byte a = haystack[i + j];
                    byte b = needle[j];
                    if (a != b)
                    {
                        // ASCII case-insensitive compare
                        if (a >= (byte)'A' && a <= (byte)'Z') a = (byte)(a + 32);
                        if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
                        if (a != b) { match = false; break; }
                    }
                }
                if (match) return i;
            }
            return -1;
        }

        private static FileSystemWatcher _pinWatcher;

        private static void EnsurePinWatcher()
        {
            if (_pinWatcher != null) return;
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (!Directory.Exists(dir)) return;
                _pinWatcher = new FileSystemWatcher(dir, "*.lnk")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler onChange = (_, _) => ForceRefresh();
                RenamedEventHandler onRename = (_, _) => ForceRefresh();
                _pinWatcher.Created += onChange;
                _pinWatcher.Deleted += onChange;
                _pinWatcher.Changed += onChange;
                _pinWatcher.Renamed += onRename;
            }
            catch { }
        }

        private static string FriendlyLabelForPin(string pinSpec)
        {
            if (string.IsNullOrWhiteSpace(pinSpec)) return "App";
            if (pinSpec.StartsWith("aumid:", StringComparison.OrdinalIgnoreCase))
            {
                string aumid = pinSpec.Substring(6);
                if (aumid.Contains("WindowsTerminal", StringComparison.OrdinalIgnoreCase)) return "Terminal";
                if (aumid.Contains("WindowsStore", StringComparison.OrdinalIgnoreCase)) return "Microsoft Store";
                if (aumid.Contains("WindowsCalculator", StringComparison.OrdinalIgnoreCase)) return "Calculator";
                if (aumid.Contains("WindowsNotepad", StringComparison.OrdinalIgnoreCase)) return "Notepad";
                if (aumid.Contains("WindowsAlarms", StringComparison.OrdinalIgnoreCase)) return "Clock";
                if (aumid.Contains("Photos", StringComparison.OrdinalIgnoreCase)) return "Photos";
                int us = aumid.IndexOf('_');
                string pkg = us > 0 ? aumid.Substring(0, us) : aumid;
                int dot = pkg.LastIndexOf('.');
                return dot >= 0 && dot < pkg.Length - 1 ? pkg.Substring(dot + 1) : pkg;
            }
            return Path.GetFileNameWithoutExtension(pinSpec);
        }

        private static List<string> ReadWindowsPinnedLinksOrdered()
        {
            EnsurePinWatcher();
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                string[] diskFiles = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.lnk") : Array.Empty<string>();
                var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string f in diskFiles)
                    byName[Path.GetFileName(f)] = f;

                // Read Windows' exact left-to-right taskbar order from Explorer\Taskband\Favorites
                // — includes BOTH Win32 .lnk shortcuts AND packaged UWP/MSIX apps (like Windows Terminal & Codex)!
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
                    byte[] fav = key?.GetValue("Favorites") as byte[];
                    byte[] favResolve = key?.GetValue("FavoritesResolve") as byte[];
                    if (fav != null && fav.Length > 0)
                    {
                        var hits = new List<(int pos, string spec)>();
                        foreach (var kv in byName)
                        {
                            string name = kv.Key;
                            byte[] uBytes = Encoding.Unicode.GetBytes(name);
                            byte[] aBytes = Encoding.ASCII.GetBytes(name);
                            int pos = IndexOfBytes(fav, uBytes);
                            if (pos < 0) pos = IndexOfBytes(fav, aBytes);
                            if (pos < 0 && favResolve != null && favResolve.Length > 0)
                            {
                                pos = IndexOfBytes(favResolve, uBytes);
                                if (pos < 0) pos = IndexOfBytes(favResolve, aBytes);
                                if (pos >= 0) pos += fav.Length;
                            }
                            if (pos >= 0) hits.Add((pos, kv.Value));
                        }

                        // Parse packaged UWP/MSIX app AUMIDs directly from Taskband\Favorites (UTF-16LE)
                        string utf16 = Encoding.Unicode.GetString(fav);
                        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                            utf16, @"[A-Za-z0-9\._\-]+_[a-z0-9]{13}![A-Za-z0-9\._\-]+"))
                        {
                            string aumid = m.Value;
                            if (!string.IsNullOrWhiteSpace(aumid))
                                hits.Add((m.Index * 2, "aumid:" + aumid));
                        }

                        hits.Sort((a, b) => a.pos.CompareTo(b.pos));
                        foreach (var h in hits)
                        {
                            if (seen.Add(h.spec))
                                result.Add(h.spec);
                        }
                    }
                }
                catch { }

                // Append any pinned shortcut not matched inside Favorites (e.g. Shell PIDL entries like File Explorer).
                Array.Sort(diskFiles, StringComparer.OrdinalIgnoreCase);
                foreach (string f in diskFiles)
                {
                    if (seen.Add(f))
                        result.Add(f);
                }
            }
            catch { }
            return result;
        }

        private static void EnsureCustomPinsSeededLocked(GlobalAppState state)
        {
            state.Settings.CustomTaskbarPins ??= new List<string>();
            if (state.Settings.CustomTaskbarPins.Count > 0) return;
            foreach (string file in ReadWindowsPinnedLinksOrdered())
            {
                if (!string.IsNullOrWhiteSpace(file) &&
                    (file.StartsWith("aumid:", StringComparison.OrdinalIgnoreCase) || File.Exists(file)) &&
                    !state.Settings.CustomTaskbarPins.Exists(p => string.Equals(p, file, StringComparison.OrdinalIgnoreCase)))
                {
                    state.Settings.CustomTaskbarPins.Add(file);
                }
            }
        }

        public static bool IsPinned(GlobalAppState state, string filePath)
        {
            if (state?.Settings == null || string.IsNullOrWhiteSpace(filePath)) return false;
            lock (state.SyncRoot)
            {
                var custom = state.Settings.CustomTaskbarPins;
                if (custom != null && custom.Count > 0)
                    return custom.Exists(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
            }
            foreach (var p in Pinned())
            {
                if (string.Equals(p.LaunchPath, filePath, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static string ResolveExecutablePath(TaskbarApp app)
        {
            if (app == null) return null;
            if (!string.IsNullOrWhiteSpace(app.LaunchPath) && File.Exists(app.LaunchPath))
                return app.LaunchPath;
            if (app.ProcessId == 0) return null;
            try
            {
                using Process proc = Process.GetProcessById((int)app.ProcessId);
                string path = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    return path;
            }
            catch { }
            try
            {
                IntPtr hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, app.ProcessId);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        var sb = new StringBuilder(1024);
                        int cap = sb.Capacity;
                        if (QueryFullProcessImageNameW(hProc, 0, sb, ref cap) && cap > 0)
                        {
                            string path = sb.ToString();
                            if (File.Exists(path)) return path;
                        }
                    }
                    finally { CloseHandle(hProc); }
                }
            }
            catch { }
            return null;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static void PinFilePath(GlobalAppState state, string filePath)
        {
            if (state?.Settings == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
            lock (state.SyncRoot)
            {
                EnsureCustomPinsSeededLocked(state);
                if (!state.Settings.CustomTaskbarPins.Exists(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase)))
                    state.Settings.CustomTaskbarPins.Add(filePath);
            }
            ConfigManager.SaveAtomic(state);
            ForceRefresh();
        }

        public static bool UnpinFilePath(GlobalAppState state, string filePath)
        {
            if (state?.Settings == null || string.IsNullOrWhiteSpace(filePath)) return false;
            bool removed;
            lock (state.SyncRoot)
            {
                EnsureCustomPinsSeededLocked(state);
                int idx = state.Settings.CustomTaskbarPins.FindIndex(p => string.Equals(p, filePath, StringComparison.OrdinalIgnoreCase));
                removed = idx >= 0;
                if (removed) state.Settings.CustomTaskbarPins.RemoveAt(idx);
            }
            if (removed)
            {
                ConfigManager.SaveAtomic(state);
                ForceRefresh();
            }
            return removed;
        }

        public static bool ReorderPin(GlobalAppState state, string fromPath, string toPath)
        {
            if (state?.Settings == null || string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath)) return false;
            if (string.Equals(fromPath, toPath, StringComparison.OrdinalIgnoreCase)) return false;
            bool moved = false;
            lock (state.SyncRoot)
            {
                EnsureCustomPinsSeededLocked(state);
                int a = state.Settings.CustomTaskbarPins.FindIndex(p => string.Equals(p, fromPath, StringComparison.OrdinalIgnoreCase));
                int b = state.Settings.CustomTaskbarPins.FindIndex(p => string.Equals(p, toPath, StringComparison.OrdinalIgnoreCase));
                if (a >= 0 && b >= 0 && a != b)
                {
                    string item = state.Settings.CustomTaskbarPins[a];
                    state.Settings.CustomTaskbarPins.RemoveAt(a);
                    state.Settings.CustomTaskbarPins.Insert(b, item);
                    moved = true;
                }
            }
            if (moved)
            {
                ConfigManager.SaveAtomic(state);
                ForceRefresh();
            }
            return moved;
        }

        public static IReadOnlyList<TaskbarApp> Pinned()
        {
            var list = new List<TaskbarApp>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var st = GlobalAppState.Instance;
                var custom = st?.Settings?.CustomTaskbarPins;
                if (custom != null && custom.Count > 0)
                {
                    foreach (string file in custom)
                    {
                        bool isAumid = file != null && file.StartsWith("aumid:", StringComparison.OrdinalIgnoreCase);
                        if (string.IsNullOrWhiteSpace(file) || (!isAumid && !File.Exists(file)) || !seen.Add(file)) continue;
                        string label = FriendlyLabelForPin(file);
                        if (string.IsNullOrWhiteSpace(label)) continue;
                        list.Add(new TaskbarApp { Label = label, LaunchPath = file, Accent = AccentFor(label) });
                    }
                    return list;
                }

                foreach (string file in ReadWindowsPinnedLinksOrdered())
                {
                    string label = FriendlyLabelForPin(file);
                    if (string.IsNullOrWhiteSpace(label) || !seen.Add(file)) continue;
                    list.Add(new TaskbarApp { Label = label, LaunchPath = file, Accent = AccentFor(label) });
                }
            }
            catch { }
            return list;
        }

        private static bool MatchesPinned(TaskbarApp pinned, string procName, string winTitle)
        {
            if (pinned == null) return false;
            string pLabel = pinned.Label ?? "";
            string pCompact = pLabel.Replace(" ", "");
            string proc = procName ?? "";

            if (!string.IsNullOrEmpty(proc))
            {
                if (pLabel.Equals(proc, StringComparison.OrdinalIgnoreCase) ||
                    pCompact.Equals(proc, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (pLabel.Contains(proc, StringComparison.OrdinalIgnoreCase) ||
                    proc.Contains(pCompact, StringComparison.OrdinalIgnoreCase))
                    return true;

                // Match the shortcut's real target executable name (fixes Opera Air -> opera.exe,
                // File Explorer -> explorer.exe, Discord PTB -> DiscordPTB.exe, etc.).
                string targetProc = ResolveShortcutTargetProcess(pinned.LaunchPath);
                if (!string.IsNullOrEmpty(targetProc) &&
                    !targetProc.Equals("update", StringComparison.OrdinalIgnoreCase) &&
                    (targetProc.Equals(proc, StringComparison.OrdinalIgnoreCase) ||
                     targetProc.Contains(proc, StringComparison.OrdinalIgnoreCase) ||
                     proc.Contains(targetProc, StringComparison.OrdinalIgnoreCase)))
                    return true;

                // Friendly fallback aliases for common Windows shortcuts
                if (pLabel.Contains("File Explorer", StringComparison.OrdinalIgnoreCase) &&
                    proc.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (pLabel.Contains("Opera", StringComparison.OrdinalIgnoreCase) &&
                    proc.StartsWith("opera", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (pLabel.Contains("Discord", StringComparison.OrdinalIgnoreCase) &&
                    proc.StartsWith("discord", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (pLabel.Contains("Edge", StringComparison.OrdinalIgnoreCase) &&
                    proc.Equals("msedge", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (pLabel.Contains("Chrome", StringComparison.OrdinalIgnoreCase) &&
                    proc.Equals("chrome", StringComparison.OrdinalIgnoreCase))
                    return true;
                if ((pLabel.Contains("VS Code", StringComparison.OrdinalIgnoreCase) ||
                     pLabel.Contains("Visual Studio Code", StringComparison.OrdinalIgnoreCase)) &&
                    proc.Equals("Code", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (pLabel.Contains("Terminal", StringComparison.OrdinalIgnoreCase) &&
                    proc.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (!string.IsNullOrEmpty(winTitle) &&
                winTitle.Contains(pLabel, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static int CountUnreadNotifications(string label, string procName)
        {
            var state = GlobalAppState.Instance;
            int count = 0;
            lock (state.SyncRoot)
            {
                foreach (var n in state.Notifications)
                {
                    if (string.IsNullOrEmpty(n.AppName)) continue;
                    if ((!string.IsNullOrEmpty(label) && n.AppName.Contains(label, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(procName) && n.AppName.Contains(procName, StringComparison.OrdinalIgnoreCase)))
                    {
                        ++count;
                    }
                }
            }
            return count;
        }

        public static void Refresh()
        {
            if (Environment.TickCount64 - _lastRefreshMs < 1500) return;
            _lastRefreshMs = Environment.TickCount64;
            Cached.Clear();

            var pinnedList = new List<TaskbarApp>(Pinned());
            foreach (TaskbarApp pinned in pinnedList) Cached.Add(pinned);

            var groups = new Dictionary<string, TaskbarApp>(StringComparer.OrdinalIgnoreCase);
            IntPtr fg = Win32Layered.GetForegroundWindow();

            try
            {
                int ownPid = Environment.ProcessId;
                Win32Layered.EnumWindows((hwnd, _) =>
                {
                    try
                    {
                        if (!Win32Layered.IsWindowVisible(hwnd)) return true;
                        if (WindowsSystemHooks.IsCloaked(hwnd)) return true;
                        if (Win32Layered.GetWindowTextLengthW(hwnd) <= 0) return true;

                        long exStyle = Win32Layered.GetWindowLongPtr(hwnd, -20).ToInt64();
                        bool isAppWindow = (exStyle & 0x00040000L) != 0; // WS_EX_APPWINDOW
                        if ((exStyle & 0x80L) != 0) return true;        // WS_EX_TOOLWINDOW
                        if ((exStyle & 0x08000000L) != 0) return true;  // WS_EX_NOACTIVATE
                        if (!isAppWindow && GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero) return true;

                        Win32Layered.GetWindowThreadProcessId(hwnd, out uint pid);
                        if (pid == 0 || (int)pid == ownPid) return true;

                        var title = new StringBuilder(192);
                        Win32Layered.GetWindowTextW(hwnd, title, title.Capacity);
                        string label = title.ToString();
                        if (string.IsNullOrWhiteSpace(label)) return true;

                        string procName = "";
                        try
                        {
                            using Process proc = Process.GetProcessById((int)pid);
                            procName = proc.ProcessName ?? "";
                        }
                        catch { }

                        // Never show ghost/shell/background helper processes on the custom taskbar
                        if (procName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                            procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                            procName.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                            procName.Equals("OpenPlayer", StringComparison.OrdinalIgnoreCase) ||
                            procName.Equals("OpenPixel", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        bool isUwpHost = procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
                        string groupKey = isUwpHost
                            ? $"uwp:{label}"
                            : (!string.IsNullOrEmpty(procName) ? $"proc:{procName}" : $"pid:{pid}");

                        bool isFg = hwnd == fg;

                        // 1. Already grouped under an existing button?
                        if (groups.TryGetValue(groupKey, out TaskbarApp existing))
                        {
                            if (!existing.Windows.Contains(hwnd)) existing.Windows.Add(hwnd);
                            if (isFg)
                            {
                                existing.Window = hwnd;
                                existing.ProcessId = pid;
                                existing.IsActive = true;
                            }
                            return true;
                        }

                        // 2. Match a pinned shortcut (even if already bound to another window of the same app)?
                        TaskbarApp match = pinnedList.Find(p => MatchesPinned(p, procName, label));
                        if (match != null)
                        {
                            if (!match.Windows.Contains(hwnd)) match.Windows.Add(hwnd);
                            if (match.Window == IntPtr.Zero || isFg)
                            {
                                match.Window = hwnd;
                                match.ProcessId = pid;
                                match.ProcessName = procName;
                            }
                            if (isFg) match.IsActive = true;
                            groups[groupKey] = match;
                            return true;
                        }

                        // 3. New unpinned running app group
                        var entry = new TaskbarApp
                        {
                            Label = label.Length > 26 ? label.Substring(0, 26) : label,
                            ProcessName = procName,
                            Window = hwnd,
                            ProcessId = pid,
                            IsActive = isFg,
                            Accent = AccentFor(label)
                        };
                        entry.Windows.Add(hwnd);
                        groups[groupKey] = entry;
                        Cached.Add(entry);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            foreach (TaskbarApp app in Cached)
            {
                app.UnreadCount = CountUnreadNotifications(app.Label, app.ProcessName);
            }

            // Keep pinned apps first in their EXACT user-ordered sequence, then unpinned running apps.
            var pinOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pinnedList.Count; ++i)
            {
                if (!string.IsNullOrEmpty(pinnedList[i].LaunchPath))
                    pinOrder[pinnedList[i].LaunchPath] = i;
            }
            Cached.Sort((a, b) =>
            {
                bool aPinned = !string.IsNullOrEmpty(a.LaunchPath);
                bool bPinned = !string.IsNullOrEmpty(b.LaunchPath);
                if (aPinned != bPinned) return bPinned.CompareTo(aPinned);
                if (aPinned && bPinned)
                {
                    int ia = pinOrder.TryGetValue(a.LaunchPath, out int oa) ? oa : int.MaxValue;
                    int ib = pinOrder.TryGetValue(b.LaunchPath, out int ob) ? ob : int.MaxValue;
                    return ia.CompareTo(ib);
                }
                if (a.Running != b.Running) return b.Running.CompareTo(a.Running);
                return string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
            });
        }

        public static List<TaskbarApp> DockItems(int max)
        {
            var result = new List<TaskbarApp>(max);
            for (int i = 0; i < Cached.Count && result.Count < max; ++i) result.Add(Cached[i]);
            return result;
        }

        public static List<TaskbarApp> All(int max)
        {
            var result = new List<TaskbarApp>(Math.Min(max, Cached.Count));
            for (int i = 0; i < Cached.Count && result.Count < max; ++i) result.Add(Cached[i]);
            return result;
        }

        public static void ActivateWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                if (Win32Layered.IsIconic(hwnd)) Win32Layered.ShowWindow(hwnd, 9);
                Win32Layered.SetForegroundWindow(hwnd);
            }
            catch { }
        }

        public static void Activate(TaskbarApp app)
        {
            try
            {
                if (app.Running)
                {
                    IntPtr target = app.Window;
                    if (app.Windows.Count > 1)
                    {
                        IntPtr fg = Win32Layered.GetForegroundWindow();
                        int idx = app.Windows.IndexOf(fg);
                        if (idx >= 0)
                        {
                            target = app.Windows[(idx + 1) % app.Windows.Count];
                            app.Window = target;
                        }
                    }
                    ActivateWindow(target);
                    return;
                }
                if (!string.IsNullOrEmpty(app.LaunchPath))
                {
                    string target = app.LaunchPath;
                    _ = System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            if (target.StartsWith("aumid:", StringComparison.OrdinalIgnoreCase))
                                Process.Start(new ProcessStartInfo($"shell:AppsFolder\\{target.Substring(6)}") { UseShellExecute = true });
                            else
                                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                        }
                        catch { }
                    });
                }
            }
            catch { }
        }

        private static Color AccentFor(string label)
        {
            unchecked
            {
                int hash = 17;
                foreach (char c in label) hash = hash * 31 + char.ToUpperInvariant(c);
                return Palette[Math.Abs(hash) % Palette.Length];
            }
        }
    }
}
