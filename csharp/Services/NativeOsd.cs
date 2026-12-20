using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using OpenPixel.Core;
using OpenPixel.Rendering;

namespace OpenPixel.Services
{
    /// <summary>
    /// Hides the native Windows 11 volume/brightness OSD popup (untitled no-activate
    /// XamlExplorerHostIslandWindow) while OpenPixel's "Volume in the island" is active,
    /// restores it on exit/disable, and watches WmiMonitorBrightnessEvent for hardware brightness keys.
    /// </summary>
    public static class NativeOsd
    {
        private static readonly object Gate = new();
        private static readonly HashSet<IntPtr> HiddenHwnds = new();
        private static ManagementEventWatcher _brightnessWatcher;
        private static bool _suppressActive = false;
        private static long _lastSyncMs = 0;

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        public static void StartBrightnessWatcher(GlobalAppState state)
        {
            if (state == null) return;
            lock (Gate)
            {
                if (_brightnessWatcher != null) return;
                try
                {
                    var scope = new ManagementScope(@"\\.\root\wmi");
                    var query = new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent");
                    _brightnessWatcher = new ManagementEventWatcher(scope, query);
                    _brightnessWatcher.EventArrived += (_, e) =>
                    {
                        try
                        {
                            if (WindowsSystemHooks.IsRecentSelfBrightnessWrite()) return;
                            object val = e.NewEvent?["Brightness"];
                            if (val == null) return;
                            float br = Math.Clamp(Convert.ToSingle(val), 0.0f, 100.0f);
                            lock (state.SyncRoot)
                            {
                                state.MonitorBrightness = br;
                                state.BrightnessSupported = true;
                                if (state.Settings.VolumeInIsland && !state.IslandOpen && !state.IslandHidden)
                                {
                                    state.ToastPopupType = TopPopupType.Brightness;
                                    state.ToastProgress01 = br / 100.0f;
                                    state.ToastTitle = $"{(int)MathF.Round(br)}%";
                                    state.ToastSubtitle = "Brightness";
                                    state.ToastAccent = System.Drawing.Color.FromArgb(255, 239, 237, 232);
                                    state.ToastIsReminder = false;
                                    state.ToastStartMs = ConfigManager.GetTickMs();
                                    state.ToastExpireMs = state.ToastStartMs + 2200;
                                    state.ToastActive = true;
                                }
                            }
                            WindowsSystemHooks.RequestUiWake();
                        }
                        catch { }
                    };
                    _brightnessWatcher.Start();
                }
                catch
                {
                    _brightnessWatcher = null;
                }
            }
        }

        public static void SyncSuppression(GlobalAppState state)
        {
            bool wantSuppress = state != null && state.Settings.VolumeInIsland && !state.IslandHidden;
            if (!wantSuppress)
            {
                if (_suppressActive) RestoreAll();
                return;
            }
            long nowMs = ConfigManager.GetTickMs();
            bool toastActive = state.ToastActive && (state.ToastPopupType == TopPopupType.Volume || state.ToastPopupType == TopPopupType.Brightness);
            if (!toastActive && nowMs - _lastSyncMs < 80) return;
            _lastSyncMs = nowMs;
            _suppressActive = true;
            try
            {
                Win32Layered.EnumWindows((hwnd, _) =>
                {
                    try
                    {
                        if (!Win32Layered.IsWindowVisible(hwnd)) return true;
                        if (GetWindowTextLengthW(hwnd) != 0) return true;
                        long ex = Win32Layered.GetWindowLongPtr(hwnd, -20).ToInt64();
                        var sb = new StringBuilder(64);
                        GetClassNameW(hwnd, sb, sb.Capacity);
                        string cls = sb.ToString();
                        bool isWin11Osd = string.Equals(cls, "XamlExplorerHostIslandWindow", StringComparison.Ordinal) && (ex & 0x08000000L) != 0;
                        bool isWin10Osd = string.Equals(cls, "NativeHWNDHost", StringComparison.Ordinal) && (ex & 0x00000080L) != 0;
                        if (!isWin11Osd && !isWin10Osd)
                            return true;

                        lock (Gate)
                        {
                            if (!HiddenHwnds.Contains(hwnd))
                            {
                                IntPtr emptyRgn = CreateRectRgn(0, 0, 0, 0);
                                if (emptyRgn != IntPtr.Zero && SetWindowRgn(hwnd, emptyRgn, true) != 0)
                                    HiddenHwnds.Add(hwnd);
                            }
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        public static void RestoreAll()
        {
            _suppressActive = false;
            lock (Gate)
            {
                foreach (IntPtr hwnd in HiddenHwnds)
                {
                    try
                    {
                        if (Win32Layered.IsWindow(hwnd))
                            SetWindowRgn(hwnd, IntPtr.Zero, true);
                    }
                    catch { }
                }
                HiddenHwnds.Clear();
            }
        }

        /// <summary>
        /// Cross-process safe restore used by the --watchdog helper and ProcessExit:
        /// clears any custom region on untitled WS_EX_NOACTIVATE XamlExplorerHostIslandWindow instances.
        /// </summary>
        public static void RestoreAllSystemWide()
        {
            RestoreAll();
            try
            {
                Win32Layered.EnumWindows((hwnd, _) =>
                {
                    try
                    {
                        if (GetWindowTextLengthW(hwnd) != 0) return true;
                        long ex = Win32Layered.GetWindowLongPtr(hwnd, -20).ToInt64();
                        if ((ex & 0x08000000L) == 0) return true;
                        var sb = new StringBuilder(64);
                        GetClassNameW(hwnd, sb, sb.Capacity);
                        if (string.Equals(sb.ToString(), "XamlExplorerHostIslandWindow", StringComparison.Ordinal))
                        {
                            SetWindowRgn(hwnd, IntPtr.Zero, true);
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        public static void Shutdown()
        {
            RestoreAll();
            lock (Gate)
            {
                try { _brightnessWatcher?.Stop(); _brightnessWatcher?.Dispose(); } catch { }
                _brightnessWatcher = null;
            }
        }
    }
}
