using System;
using System.Runtime.InteropServices;
using OpenPixel.Rendering;

namespace OpenPixel.Services
{
    // Windows 11 draws its volume/brightness popup in an explorer XAML island. An empty window
    // region keeps that window invisible however often it is shown; removing the region gives
    // it back. Other hardware indicators drawn in the same window are hidden with it.
    internal static class NativeOsd
    {
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_NOACTIVATE = 0x08000000L;
        private const int NULLREGION = 1;

        [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);
        [DllImport("user32.dll")] private static extern int GetWindowRgnBox(IntPtr hWnd, out Win32Layered.RECT box);
        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hWnd, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

        // Cheap enough to repeat on a timer, which also covers a restarted explorer.
        // ponytail: a freshly created popup window can flash for one timer tick; hook
        // EVENT_OBJECT_SHOW if that is ever noticeable.
        public static void SetHidden(bool hide)
        {
            IntPtr hWnd = IntPtr.Zero;
            while ((hWnd = Win32Layered.FindWindowExW(IntPtr.Zero, hWnd, "XamlExplorerHostIslandWindow", null)) != IntPtr.Zero)
            {
                // Explorer's other islands (Alt+Tab, snap layouts) are titled or can take focus.
                if (!IsPopupWindow(GetWindowTextLengthW(hWnd), (long)GetWindowLongPtrW(hWnd, GWL_EXSTYLE))) continue;
                if (hide == (GetWindowRgnBox(hWnd, out _) == NULLREGION)) continue;

                IntPtr region = hide ? CreateRectRgn(0, 0, 0, 0) : IntPtr.Zero;
                // Windows owns the region once it is accepted.
                if (SetWindowRgn(hWnd, region, true) == 0 && region != IntPtr.Zero) DeleteObject(region);
            }
        }

        internal static bool IsPopupWindow(int titleLength, long exStyle)
            => titleLength == 0 && (exStyle & WS_EX_NOACTIVATE) != 0;
    }
}
