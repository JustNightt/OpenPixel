using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // One dock entry: a pinned shortcut, a running app with all of its windows, or both.
    public sealed class TaskbarApp
    {
        public string Label = "";
        public string LaunchPath = "";
        public string ProcessName = "";
        public IntPtr Window = IntPtr.Zero;      // the top-most one
        public readonly List<(IntPtr Hwnd, string Title)> Windows = new();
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

        private static readonly List<TaskbarApp> Cached = new();
        private static long _lastRefreshMs;

        public static IReadOnlyList<TaskbarApp> Pinned()
        {
            var list = new List<TaskbarApp>();
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (!Directory.Exists(dir)) return list;
                foreach (string file in Directory.GetFiles(dir, "*.lnk"))
                {
                    string label = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(label)) continue;
                    list.Add(new TaskbarApp { Label = label, LaunchPath = file, Accent = AccentFor(label) });
                }
            }
            catch { }
            return list;
        }

        private static bool MatchesProcess(TaskbarApp pinned, string procName)
            => !string.IsNullOrEmpty(procName) &&
               (pinned.Label.Contains(procName, StringComparison.OrdinalIgnoreCase) ||
                procName.Contains(pinned.Label.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));

        // Fallback for hosted apps whose process name says nothing (ApplicationFrameHost).
        // Only the end of the title counts ("Notes - Notepad"): a browser tab that merely
        // mentions another app must not be filed under it.
        private static bool MatchesTitle(TaskbarApp pinned, string title)
            => title.EndsWith(pinned.Label, StringComparison.OrdinalIgnoreCase);

        // Files a window under its pinned shortcut, or under the button of its process.
        internal static void Place(List<TaskbarApp> apps, IntPtr hwnd, uint pid, string procName, string title, bool active)
        {
            // One host process fronts unrelated store apps, so those group by title.
            bool hosted = procName.Length == 0 || procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
            TaskbarApp entry =
                apps.Find(a => a.LaunchPath.Length > 0 && MatchesProcess(a, procName))
                ?? apps.Find(a => a.LaunchPath.Length > 0 && MatchesTitle(a, title))
                ?? apps.Find(a => a.LaunchPath.Length == 0 &&
                                  (hosted ? a.Label == Shorten(title) : a.ProcessName == procName));
            if (entry == null) apps.Add(entry = new TaskbarApp { Label = Shorten(title), Accent = AccentFor(title) });
            if (entry.Window == IntPtr.Zero)
            {
                entry.Window = hwnd;
                entry.ProcessId = pid;
                entry.ProcessName = procName;
            }
            entry.IsActive |= active;
            entry.Windows.Add((hwnd, title));
        }

        private static string Shorten(string title) => title.Length > 26 ? title.Substring(0, 26) : title;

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

            Cached.AddRange(Pinned());

            IntPtr fg = Win32Layered.GetForegroundWindow();

            try
            {
                int ownPid = Environment.ProcessId;
                Win32Layered.EnumWindows((hwnd, _) =>
                {
                    try
                    {
                        if (!Win32Layered.IsWindowVisible(hwnd)) return true;
                        if (Win32Layered.GetWindowTextLengthW(hwnd) <= 0) return true;

                        long exStyle = Win32Layered.GetWindowLongPtr(hwnd, -20).ToInt64();
                        if ((exStyle & 0x80L) != 0) return true;        // WS_EX_TOOLWINDOW
                        if ((exStyle & 0x08000000L) != 0) return true;  // WS_EX_NOACTIVATE
                        if (WindowsSystemHooks.IsCloaked(hwnd)) return true;

                        Win32Layered.GetWindowThreadProcessId(hwnd, out uint pid);
                        if (pid == 0 || (int)pid == ownPid) return true;
                        // Dialogs and tool palettes belong to their owner's button unless they ask for one.
                        if ((exStyle & 0x00040000L) == 0 &&              // WS_EX_APPWINDOW
                            Win32Layered.GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero) return true;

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

                        Place(Cached, hwnd, pid, procName, label, hwnd == fg);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            foreach (TaskbarApp app in Cached)
            {
                // EnumWindows is in z-order; previews keep a stable order instead.
                app.Windows.Sort((a, b) => a.Hwnd.ToInt64().CompareTo(b.Hwnd.ToInt64()));
                if (app.LaunchPath.Length == 0 && app.Windows.Count > 1 && app.ProcessName != "ApplicationFrameHost")
                    app.Label = app.ProcessName;
                app.UnreadCount = CountUnreadNotifications(app.Label, app.ProcessName);
            }

            // Keep pinned apps first (with live running status merged in), then unpinned running apps.
            Cached.Sort((a, b) =>
            {
                bool aPinned = !string.IsNullOrEmpty(a.LaunchPath);
                bool bPinned = !string.IsNullOrEmpty(b.LaunchPath);
                if (aPinned != bPinned) return bPinned.CompareTo(aPinned);
                if (a.Running != b.Running) return b.Running.CompareTo(a.Running);
                // Process first: window titles change, buttons should not move with them.
                int byProcess = string.Compare(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase);
                return byProcess != 0 ? byProcess : string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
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

        public static void Activate(TaskbarApp app)
        {
            try
            {
                if (app.Running)
                {
                    // Already in front: step to the app's next window.
                    int front = app.Windows.FindIndex(w => w.Hwnd == Win32Layered.GetForegroundWindow());
                    Focus(front < 0 ? app.Window : app.Windows[(front + 1) % app.Windows.Count].Hwnd);
                    return;
                }
                if (!string.IsNullOrEmpty(app.LaunchPath))
                {
                    Process.Start(new ProcessStartInfo(app.LaunchPath) { UseShellExecute = true });
                }
            }
            catch { }
        }

        public static void Focus(IntPtr hwnd)
        {
            if (Win32Layered.IsIconic(hwnd)) Win32Layered.ShowWindow(hwnd, 9);
            Win32Layered.SetForegroundWindow(hwnd);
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
