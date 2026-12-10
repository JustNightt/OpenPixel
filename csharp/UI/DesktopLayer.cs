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
        private const long WS_EX_TOOLWINDOW = 0x00000080L;
        private const long WS_EX_NOACTIVATE = 0x08000000L;
        private const long WS_EX_NOREDIRECTIONBITMAP = 0x00200000L;
        private const uint LWA_ALPHA = 0x00000002;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_SHOW = 5;
        private const uint SWP_FLAGS = 0x0013; // NOACTIVATE | NOMOVE | NOSIZE
        private static readonly IntPtr HWND_BOTTOM = new(1);
        private static readonly IntPtr HWND_TOP = new(0);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref Win32Layered.POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        private static IntPtr _host = IntPtr.Zero;
        private static IntPtr _progman = IntPtr.Zero;
        private static IntPtr _wallpaperHwnd = IntPtr.Zero;
        private static IntPtr _hiddenChildWorkerW = IntPtr.Zero;
        public static System.Drawing.Point LastWallpaperClientOrigin { get; private set; } = System.Drawing.Point.Empty;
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
        public static bool Attach(IntPtr hwnd, bool asWallpaper = false, System.Drawing.Rectangle? targetBounds = null)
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

                long progmanEx = Win32Layered.GetWindowLongPtr(progmanHost, GWL_EXSTYLE).ToInt64();
                bool hasNoRedirection = (progmanEx & WS_EX_NOREDIRECTIONBITMAP) != 0;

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

                if (shellDefView == IntPtr.Zero)
                    shellDefView = Win32Layered.FindWindowExW(progmanHost, IntPtr.Zero, "SHELLDLL_DefView", null);
                IntPtr childWorkerW = Win32Layered.FindWindowExW(progmanHost, IntPtr.Zero, "WorkerW", null);

                // Windows 11 24H2+: Progman has WS_EX_NOREDIRECTIONBITMAP and spawns WorkerW as a direct child of Progman.
                bool isRaisedDesktop = hasNoRedirection || (childWorkerW != IntPtr.Zero && workerW == IntPtr.Zero);

                var scr = targetBounds ?? System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);

                if (isRaisedDesktop)
                {
                    // WebView2 DirectComposition GPU swapchain host inside Windows 11 24H2+ Progman:
                    // Must be WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN with NO WS_EX_LAYERED
                    // so Chromium/DirectComposition presents its hardware D3D11 visual directly behind SHELLDLL_DefView!
                    const long WS_VISIBLE = 0x10000000L;
                    const long WS_CLIPSIBLINGS = 0x04000000L;
                    const long WS_CLIPCHILDREN = 0x02000000L;
                    const long WS_CAPTION = 0x00C00000L;
                    const long WS_THICKFRAME = 0x00040000L;
                    const long WS_EX_TRANSPARENT = 0x00000020L;
                    long style = Win32Layered.GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                    long childStyle = (style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME)) | WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
                    if (childStyle != style)
                        Win32Layered.SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(childStyle));

                    long exStyle = Win32Layered.GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    long wantEx = (exStyle & ~WS_EX_LAYERED) | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                    if (wantEx != exStyle)
                        Win32Layered.SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(wantEx));

                    if (Win32Layered.GetParent(hwnd) != progmanHost)
                        Win32Layered.SetParent(hwnd, progmanHost);

                    // Convert screen coordinates into Progman's exact client coordinate space
                    var pt = new Win32Layered.POINT { x = scr.Left, y = scr.Top };
                    if (!ScreenToClient(progmanHost, ref pt))
                    {
                        if (Win32Layered.GetWindowRect(progmanHost, out var progRect))
                        {
                            pt.x = scr.Left - progRect.left;
                            pt.y = scr.Top - progRect.top;
                        }
                        else { pt.x = 0; pt.y = 0; }
                    }
                    LastWallpaperClientOrigin = new System.Drawing.Point(pt.x, pt.y);

                    _wallpaperHwnd = hwnd;
                    // Place directly below SHELLDLL_DefView (behind desktop icons)
                    IntPtr insertAfter = shellDefView != IntPtr.Zero ? shellDefView : HWND_TOP;
                    Win32Layered.SetWindowPos(hwnd, insertAfter, pt.x, pt.y, scr.Width, scr.Height, 0x0010 | 0x0020 | 0x0040); // NOACTIVATE | FRAMECHANGED | SHOWWINDOW
                    if (childWorkerW != IntPtr.Zero)
                    {
                        // Push static wallpaper child WorkerW behind our video AND hide it while video plays
                        // so Windows 11 24H2's DirectComposition static wallpaper cannot cover the live video!
                        Win32Layered.SetWindowPos(childWorkerW, HWND_BOTTOM, 0, 0, 0, 0, SWP_FLAGS);
                        Win32Layered.ShowWindow(childWorkerW, 0); // SW_HIDE (restored via RestoreStaticWallpaper)
                        _hiddenChildWorkerW = childWorkerW;
                    }
                    Win32Layered.ShowWindow(hwnd, SW_SHOW);
                    ConfigManager.LogDiagnostic(
                        $"live-wallpaper attach (Win11 24H2+ raised): hProgman=0x{progmanHost:X} hShellView=0x{shellDefView:X} childWorkerW=0x{childWorkerW:X} noRedir={hasNoRedirection} client=({pt.x},{pt.y},{scr.Width}x{scr.Height})");
                    return true;
                }

                // Classic Windows 10 / Windows 11 23H2 path
                IntPtr targetParent = workerW != IntPtr.Zero ? workerW : progmanHost;
                if (Win32Layered.GetParent(hwnd) != targetParent)
                {
                    Win32Layered.SetParent(hwnd, targetParent);
                }

                var cPt = new Win32Layered.POINT { x = scr.Left, y = scr.Top };
                if (!ScreenToClient(targetParent, ref cPt))
                {
                    if (Win32Layered.GetWindowRect(targetParent, out var parentRect))
                    {
                        cPt.x = scr.Left - parentRect.left;
                        cPt.y = scr.Top - parentRect.top;
                    }
                    else { cPt.x = 0; cPt.y = 0; }
                }

                _wallpaperHwnd = hwnd;
                Win32Layered.SetWindowPos(hwnd, IntPtr.Zero, cPt.x, cPt.y, scr.Width, scr.Height, 0x0010 | 0x0040); // NOACTIVATE | SHOWWINDOW
                Win32Layered.ShowWindow(hwnd, SW_SHOW);
                ConfigManager.LogDiagnostic(
                    $"live-wallpaper attach (classic): hProgman=0x{progmanHost:X} hShellView=0x{shellDefView:X} hWorkerW=0x{workerW:X} client=({cPt.x},{cPt.y},{scr.Width}x{scr.Height})");
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void RestoreStaticWallpaper()
        {
            try
            {
                if (_hiddenChildWorkerW != IntPtr.Zero && Win32Layered.IsWindow(_hiddenChildWorkerW))
                {
                    Win32Layered.ShowWindow(_hiddenChildWorkerW, SW_SHOW);
                }
                _hiddenChildWorkerW = IntPtr.Zero;
            }
            catch { }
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
