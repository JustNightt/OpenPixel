using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // Desktop layer host.
    //
    // Windows' "Show Desktop" (Win+D) hides every top-level window, which used
    // to take the desktop widgets and the live wallpaper with it. Parenting
    // those windows to the WorkerW that sits behind the desktop icons keeps
    // them on the wallpaper layer: they stay under normal windows, survive
    // Win+D, and never float above a fullscreen app.
    //
    // Explorer restarts destroy WorkerW, so the host is re-resolved lazily and
    // every caller falls back to HWND_BOTTOM top-level behaviour if it is gone.
    // ========================================================================
    public static class DesktopLayer
    {
        private const uint GW_HWNDNEXT = 2;
        private const uint SMTO_NORMAL = 0x0000;
        private const int WM_SPAWN_WORKER = 0x052C;
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int GWLP_HWNDPARENT = -8;
        private const long WS_CHILD = 0x40000000L;
        private const long WS_POPUP = unchecked((long)0x80000000L);
        private const long WS_EX_LAYERED = 0x00080000L;
        private const long WS_EX_NOREDIRECTIONBITMAP = 0x00200000L;
        private const uint LWA_ALPHA = 0x00000002;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint SWP_FLAGS = 0x0013; // NOACTIVATE | NOMOVE | NOSIZE
        private static readonly IntPtr HWND_BOTTOM = new(1);
        private static readonly IntPtr HWND_TOP = new(0);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        private static IntPtr _host = IntPtr.Zero;
        private static IntPtr _progman = IntPtr.Zero;
        private static IntPtr _wallpaperHwnd = IntPtr.Zero;
        private static readonly HashSet<IntPtr> _captureAffinityApplied = new();
        private static long _lastProbeMs;

        public static bool IsAttached => _host != IntPtr.Zero && Win32Layered.IsWindow(_host);

        public static IntPtr ProgmanHost
        {
            get
            {
                if (_progman != IntPtr.Zero && Win32Layered.IsWindow(_progman)) return _progman;
                _progman = Win32Layered.FindWindowW("Progman", null);
                return _progman;
            }
        }

        // Re-resolves the WorkerW whenever the cached one disappears.
        public static IntPtr Host
        {
            get
            {
                if (IsAttached) return _host;
                if (Environment.TickCount64 - _lastProbeMs < 2000) return IntPtr.Zero;
                _lastProbeMs = Environment.TickCount64;
                _host = ResolveWorkerW();
                return _host;
            }
        }

        private static IntPtr ResolveWorkerW()
        {
            try
            {
                IntPtr progman = Win32Layered.FindWindowW("Progman", null);
                if (progman == IntPtr.Zero) return IntPtr.Zero;

                // Ask Explorer to split Progman into Progman + WorkerW. This is the
                // documented message Lively/Rainmeter use; it is harmless when the
                // shell has already spawned one.
                _ = Win32Layered.SendMessageTimeoutW(progman, WM_SPAWN_WORKER, new UIntPtr(0x0D), IntPtr.Zero,
                                                     SMTO_NORMAL, 1000, out _);
                _ = Win32Layered.SendMessageTimeoutW(progman, WM_SPAWN_WORKER, new UIntPtr(0x0D), new IntPtr(1),
                                                     SMTO_NORMAL, 1000, out _);

                IntPtr shellView = Win32Layered.FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (shellView == IntPtr.Zero)
                {
                    // On multi-monitor or after an Explorer restart the DefView can
                    // live under a different top-level window; find it, then take
                    // the WorkerW that follows it in Z-order.
                    IntPtr found = IntPtr.Zero;
                    Win32Layered.EnumWindows((hwnd, _) =>
                    {
                        IntPtr view = Win32Layered.FindWindowExW(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                        if (view == IntPtr.Zero) return true;
                        found = hwnd;
                        return false;
                    }, IntPtr.Zero);
                    if (found != IntPtr.Zero)
                        shellView = Win32Layered.FindWindowExW(found, IntPtr.Zero, "SHELLDLL_DefView", null);
                }

                // Windows 10 & Windows 11 23H2: WorkerW is a top-level sibling after Progman/SHELLDLL_DefView.
                // Windows 11 24H2 / 25H2 ("raised desktop"): WorkerW is a direct child of Progman behind SHELLDLL_DefView;
                // in that mode, wallpapers MUST be parented to Progman itself right after SHELLDLL_DefView (not inside child WorkerW).
                if (shellView != IntPtr.Zero)
                {
                    IntPtr owner = Win32Layered.GetParent(shellView);
                    if (owner == IntPtr.Zero) owner = progman;
                    IntPtr sibling = Win32Layered.GetWindow(owner, GW_HWNDNEXT);
                    while (sibling != IntPtr.Zero)
                    {
                        var cls = new StringBuilder(64);
                        if (Win32Layered.GetClassNameW(sibling, cls, cls.Capacity) > 0 &&
                            cls.ToString().Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
                            return sibling;
                        sibling = Win32Layered.GetWindow(sibling, GW_HWNDNEXT);
                    }
                }

                // No top-level WorkerW sibling: return Progman itself (Windows 11 24H2/25H2 raised desktop).
                return progman;
            }
            catch (Exception ex)
            {
                ConfigManager.LogDiagnostic("workerw-resolve: " + ex);
                return IntPtr.Zero;
            }
        }

        // Desktop-layer attachment:
        //   * Live video wallpaper (`asWallpaper: true`) is parented into WorkerW so
        //     it sits behind desktop icons.
        //   * Desktop widgets (`asWallpaper: false`) remain top-level layered windows
        //     owned by Progman (`GWLP_HWNDPARENT`) and kept at `HWND_BOTTOM`. On
        //     Windows 11, WS_CHILD+WS_EX_LAYERED inside WorkerW can vanish behind
        //     SHELLDLL_DefView and miss pointer input, whereas Progman-owned
        //     HWND_BOTTOM widgets stay visible, draggable, below active windows,
        //     and survive Win+D (Show Desktop).
        public static bool Attach(IntPtr hwnd, bool asWallpaper = false)
        {
            if (hwnd == IntPtr.Zero || !Win32Layered.IsWindow(hwnd)) return false;
            try
            {
                if (!asWallpaper)
                {
                    if (Win32Layered.GetParent(hwnd) != IntPtr.Zero)
                        Win32Layered.SetParent(hwnd, IntPtr.Zero);

                    long style = Win32Layered.GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                    long popupStyle = (style & ~WS_CHILD) | WS_POPUP;
                    if (popupStyle != style)
                        Win32Layered.SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(popupStyle));

                    IntPtr progman = ProgmanHost;
                    if (progman != IntPtr.Zero)
                    {
                        Win32Layered.SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, progman);
                    }

                    if (_captureAffinityApplied.Add(hwnd))
                    {
                        try { WindowsSystemHooks.ApplyWindowCaptureAffinity(hwnd, GlobalAppState.Instance); } catch { }
                    }

                    Win32Layered.SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_FLAGS);
                    Win32Layered.ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                    return progman != IntPtr.Zero;
                }

                // Live video wallpaper attachment (exact Microsoft + Lively Wallpaper WinDesktopCore.cs recipe):
                // 1. Detect Windows 11 24H2/25H2 "raised desktop" via WS_EX_NOREDIRECTIONBITMAP on Progman.
                // 2. Send 0x052C (wParam=0xD, lParam=0x1) to Progman to ensure WorkerW is spawned.
                // 3. On Windows 11 24H2/25H2 (raised desktop):
                //    - Set WS_CHILD + WS_EX_LAYERED + SetLayeredWindowAttributes(255) BEFORE SetParent!
                //    - SetParent(hwnd, progman)
                //    - Insert right AFTER SHELLDLL_DefView (behind desktop icons)
                //    - Push child WorkerW (static wallpaper) to HWND_BOTTOM inside Progman so it never covers the video!
                // 4. On Windows 10 / Windows 11 23H2 (classic desktop):
                //    - Find top-level WorkerW sibling after the window owning SHELLDLL_DefView and SetParent(hwnd, workerW).
                IntPtr progmanHost = Win32Layered.FindWindowW("Progman", null);
                if (progmanHost == IntPtr.Zero) return false;

                bool isRaisedDesktop = (Win32Layered.GetWindowLongPtr(progmanHost, GWL_EXSTYLE).ToInt64() & WS_EX_NOREDIRECTIONBITMAP) != 0;

                _ = Win32Layered.SendMessageTimeoutW(progmanHost, WM_SPAWN_WORKER, new UIntPtr(0x0D), new IntPtr(0x01),
                    SMTO_NORMAL, 1000, out _);

                IntPtr workerW = IntPtr.Zero;
                IntPtr shellDefView = IntPtr.Zero;
                Win32Layered.EnumWindows((topHandle, _) =>
                {
                    IntPtr sv = Win32Layered.FindWindowExW(topHandle, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (sv != IntPtr.Zero)
                    {
                        workerW = Win32Layered.FindWindowExW(IntPtr.Zero, topHandle, "WorkerW", null);
                        shellDefView = sv;
                    }
                    return true;
                }, IntPtr.Zero);

                var scr = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);

                if (isRaisedDesktop)
                {
                    if (shellDefView == IntPtr.Zero)
                        shellDefView = Win32Layered.FindWindowExW(progmanHost, IntPtr.Zero, "SHELLDLL_DefView", null);
                    IntPtr childWorkerW = Win32Layered.FindWindowExW(progmanHost, IntPtr.Zero, "WorkerW", null);

                    // Must set WS_CHILD + WS_EX_LAYERED + alpha=255 BEFORE SetParent (Lively Wallpaper 24H2 fix)
                    long style = Win32Layered.GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                    long childStyle = (style & ~WS_POPUP) | WS_CHILD;
                    if (childStyle != style)
                        Win32Layered.SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(childStyle));

                    long exStyle = Win32Layered.GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    if ((exStyle & WS_EX_LAYERED) == 0)
                        Win32Layered.SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_LAYERED));
                    SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);

                    if (Win32Layered.GetParent(hwnd) != progmanHost)
                        Win32Layered.SetParent(hwnd, progmanHost);

                    int relX = 0, relY = 0;
                    if (Win32Layered.GetWindowRect(progmanHost, out var progRect))
                    {
                        relX = scr.Left - progRect.left;
                        relY = scr.Top - progRect.top;
                    }

                    _wallpaperHwnd = hwnd;
                    IntPtr insertAfter = shellDefView != IntPtr.Zero ? shellDefView : HWND_TOP;
                    Win32Layered.SetWindowPos(hwnd, insertAfter, relX, relY, scr.Width, scr.Height, 0x0010 | 0x0020 | 0x0040); // NOACTIVATE | FRAMECHANGED | SHOWWINDOW
                    if (childWorkerW != IntPtr.Zero)
                    {
                        // Critical 24H2 step (Lively EnsureWorkerWZOrder): keep child WorkerW behind our video!
                        Win32Layered.SetWindowPos(childWorkerW, HWND_BOTTOM, 0, 0, 0, 0, SWP_FLAGS);
                    }
                    Win32Layered.ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                    return true;
                }

                // Classic Windows 10 / Windows 11 23H2 path
                IntPtr targetParent = workerW != IntPtr.Zero ? workerW : progmanHost;
                if (Win32Layered.GetParent(hwnd) != targetParent)
                {
                    Win32Layered.SetParent(hwnd, targetParent);
                }

                int cRelX = 0, cRelY = 0;
                if (Win32Layered.GetWindowRect(targetParent, out var parentRect))
                {
                    cRelX = scr.Left - parentRect.left;
                    cRelY = scr.Top - parentRect.top;
                }

                _wallpaperHwnd = hwnd;
                Win32Layered.SetWindowPos(hwnd, IntPtr.Zero, cRelX, cRelY, scr.Width, scr.Height, 0x0010 | 0x0040); // NOACTIVATE | SHOWWINDOW
                Win32Layered.ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Brings a window back to the normal top-level layer (used when the
        // widget is unpinned or the shell goes away).
        public static void Detach(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Win32Layered.IsWindow(hwnd)) return;
            try
            {
                if (Win32Layered.GetParent(hwnd) != IntPtr.Zero)
                    Win32Layered.SetParent(hwnd, IntPtr.Zero);
                Win32Layered.SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
            }
            catch { }
        }

        // Called on WM_SETTINGCHANGE / WM_DISPLAYCHANGE so a new monitor layout
        // or a restarted Explorer re-hosts the widgets instead of stranding them.
        public static void Reset()
        {
            _host = IntPtr.Zero;
            _progman = IntPtr.Zero;
            _lastProbeMs = 0;
        }
    }
}
