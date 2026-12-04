using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace OpenPixel.UI
{
    public sealed class TrayIcon
    {
        public IntPtr Owner;
        public uint Id;
        public Guid Guid;
        public uint CallbackMessage;
        public uint Version;
        public string Tip = "";
        public bool Hidden;
        public string Key = "";   // survives restarts, unlike the window handle
        internal Bitmap Image;
    }

    // ========================================================================
    // Real notification-area icons.
    //
    // Windows 11 draws the tray in XAML, so there is no toolbar left to read.
    // Apps still publish their icons with Shell_NotifyIcon, which sends
    // WM_COPYDATA to the first window of class "Shell_TrayWnd". We keep such a
    // window above Explorer's, record each message and pass it on unchanged, so
    // Explorer's own tray stays correct (the technique replacement taskbars such
    // as RetroBar use). Broadcasting "TaskbarCreated" makes running apps
    // publish their icons again.
    // ========================================================================
    public static class TrayIcons
    {
        private const string TrayClass = "Shell_TrayWnd";
        private const string HostMarker = "OpenPixelTrayHost";
        private const uint WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_ACTIVATEAPP = 0x001C, WM_COPYDATA = 0x004A,
            WM_COMMAND = 0x0111, WM_TIMER = 0x0113, WM_CONTEXTMENU = 0x007B, WM_USER = 0x0400;
        private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
        private const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_STATE = 0x08, NIF_GUID = 0x20;
        private const uint NIS_HIDDEN = 0x01, NIN_SELECT = 0x0400;

        private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEX cls);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
        [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool SendNotifyMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetPropW(IntPtr hwnd, string name, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetPropW(IntPtr hwnd, string name);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);

        private static readonly object Sync = new();
        private static readonly List<TrayIcon> Icons = new();
        private static readonly WndProc Proc = HostProc; // held so the GC keeps the thunk alive
        private static Thread _thread;
        private static IntPtr _host;
        private static uint _taskbarCreated;
        private static bool _classRegistered;

        // Explorer's taskbar, skipping our own look-alike (also from the watchdog process).
        public static IntPtr ExplorerTray()
        {
            IntPtr hwnd = FindWindowExW(IntPtr.Zero, IntPtr.Zero, TrayClass, null);
            while (hwnd != IntPtr.Zero && GetPropW(hwnd, HostMarker) != IntPtr.Zero)
                hwnd = FindWindowExW(IntPtr.Zero, hwnd, TrayClass, null);
            return hwnd;
        }

        // The host has its own thread: apps block inside Shell_NotifyIcon until we answer.
        // Never when elevated: UIPI would block ordinary apps from reaching our window, and
        // letting them through would relay their messages with administrator rights.
        public static void Start()
        {
            if (_thread != null || Environment.IsPrivilegedProcess) return;
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() => RunHost(ready)) { IsBackground = true, Name = "TrayHost" };
            _thread.Start();
            ready.Wait(2000);
        }

        public static void Stop()
        {
            if (_thread == null) return;
            if (_host != IntPtr.Zero) PostMessageW(_host, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(1000);
            _thread = null;
            lock (Sync) Icons.Clear();
        }

        public static IReadOnlyList<TrayIcon> Snapshot()
        {
            lock (Sync)
            {
                Icons.RemoveAll(i => !IsWindow(i.Owner));
                return Icons.FindAll(i => !i.Hidden && i.Image != null);
            }
        }

        public static void Draw(Graphics g, TrayIcon icon, RectangleF bounds)
        {
            lock (Sync)
            {
                if (icon.Image == null) return;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(icon.Image, bounds);
            }
        }

        // Plays a mouse click back to the app that owns the icon, the way Explorer reports it.
        public static void Click(TrayIcon icon, MouseButtons button, bool doubleClick, Point screen)
        {
            if (!IsWindow(icon.Owner) || icon.CallbackMessage == 0) return;
            GetWindowThreadProcessId(icon.Owner, out uint pid);
            AllowSetForegroundWindow(pid); // so its menu or window can come to the front

            uint down = button == MouseButtons.Right ? 0x0204u : button == MouseButtons.Middle ? 0x0207u : 0x0201u;
            Notify(icon, doubleClick ? down + 2 : down, screen);
            Notify(icon, down + 1, screen);
            if (icon.Version >= 3)
            {
                if (button == MouseButtons.Right) Notify(icon, WM_CONTEXTMENU, screen);
                else if (button == MouseButtons.Left && !doubleClick) Notify(icon, NIN_SELECT, screen);
            }
        }

        private static void Notify(TrayIcon icon, uint mouseMessage, Point screen)
        {
            // Version 4 icons get the anchor point in wParam and the id packed beside the event.
            uint w = icon.Version >= 4 ? (uint)(screen.X & 0xFFFF) | (uint)(screen.Y & 0xFFFF) << 16 : icon.Id;
            uint l = icon.Version >= 4 ? (mouseMessage & 0xFFFF) | (icon.Id & 0xFFFF) << 16 : mouseMessage;
            PostMessageW(icon.Owner, icon.CallbackMessage, new IntPtr(unchecked((int)w)), new IntPtr(unchecked((int)l)));
        }

        private static void RunHost(ManualResetEventSlim ready)
        {
            try
            {
                IntPtr instance = GetModuleHandleW(null);
                if (!_classRegistered)
                {
                    var cls = new WNDCLASSEX
                    {
                        cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                        lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
                        hInstance = instance,
                        lpszClassName = TrayClass
                    };
                    _classRegistered = RegisterClassExW(ref cls) != 0;
                    if (!_classRegistered) return;
                }
                _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
                // Hidden popup: WS_EX_TOPMOST | WS_EX_TOOLWINDOW, never shown.
                _host = CreateWindowExW(0x00000088, TrayClass, "", 0x80000000, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
                if (_host == IntPtr.Zero) return;
                SetPropW(_host, HostMarker, new IntPtr(1));
                RaiseHost();
                SetTimer(_host, new UIntPtr(1), 100, IntPtr.Zero);
            }
            finally { ready.Set(); }

            SendNotifyMessageW(new IntPtr(0xFFFF) /* HWND_BROADCAST */, _taskbarCreated, IntPtr.Zero, IntPtr.Zero);
            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref msg);
            _host = IntPtr.Zero;
        }

        // Explorer re-raises its taskbar now and then; Shell_NotifyIcon goes to whichever is first.
        private static void RaiseHost()
        {
            if (FindWindowExW(IntPtr.Zero, IntPtr.Zero, TrayClass, null) != _host)
                SetWindowPos(_host, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }

        private static IntPtr HostProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                switch (msg)
                {
                    case WM_TIMER: RaiseHost(); return IntPtr.Zero;
                    case WM_CLOSE: DestroyWindow(hwnd); return IntPtr.Zero;
                    case WM_DESTROY: PostQuitMessage(0); return IntPtr.Zero;
                    case WM_COPYDATA: Record(lParam); return Forward(msg, wParam, lParam);
                }
                // Anything else addressed to "the taskbar" belongs to Explorer. Registered
                // messages (0xC000+) are broadcasts it receives on its own.
                if (msg == WM_ACTIVATEAPP || msg == WM_COMMAND || (msg >= WM_USER && msg < 0xC000))
                    return Forward(msg, wParam, lParam);
            }
            catch { }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private static IntPtr Forward(uint msg, IntPtr wParam, IntPtr lParam)
        {
            IntPtr explorer = ExplorerTray();
            if (explorer == IntPtr.Zero) return new IntPtr(1);
            SendMessageTimeoutW(explorer, msg, wParam, lParam, 0x0002 /* SMTO_ABORTIFHUNG */, 3000, out IntPtr result);
            return result;
        }

        private static void Record(IntPtr lParam)
        {
            var copy = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            // dwData 1 = notification icon data (0 is app-bar traffic, 3 icon-rect queries).
            if (copy.dwData.ToInt64() != 1 || copy.cbData < 32 || copy.cbData > 4096) return;
            var data = new byte[copy.cbData];
            Marshal.Copy(copy.lpData, data, 0, data.Length);
            Apply(data);
        }

        // Wire layout: signature, NIM_* code, then NOTIFYICONDATAW with 32-bit handles.
        internal static void Apply(byte[] data)
        {
            uint U32(int at) => at + 4 <= data.Length ? BitConverter.ToUInt32(data, at) : 0;
            IntPtr Handle(int at) => new IntPtr(unchecked((int)U32(at)));

            uint code = U32(4), flags = U32(20), id = U32(16);
            IntPtr owner = Handle(12);
            Guid guid = (flags & NIF_GUID) != 0 && data.Length >= 960 ? new Guid(data.AsSpan(944, 16)) : Guid.Empty;

            lock (Sync)
            {
                TrayIcon icon = Icons.Find(i => guid != Guid.Empty ? i.Guid == guid : i.Owner == owner && i.Id == id);
                if (code == NIM_DELETE)
                {
                    if (icon != null) { Icons.Remove(icon); icon.Image?.Dispose(); icon.Image = null; }
                    return;
                }
                if (code == NIM_SETVERSION)
                {
                    if (icon != null) icon.Version = U32(808);
                    return;
                }
                if (code != NIM_ADD && code != NIM_MODIFY) return;
                // An unknown icon being modified was added before we started listening.
                if (icon == null) Icons.Add(icon = new TrayIcon());

                icon.Owner = owner;
                icon.Id = id;
                icon.Guid = guid;
                if (icon.Key.Length == 0) icon.Key = guid != Guid.Empty ? guid.ToString() : $"{ProcessName(owner)}:{id}";
                // Apps that only modify (no second NIM_SETVERSION) still carry their version here;
                // the field doubles as a balloon timeout, which is never 3 or 4 ms.
                if (U32(808) is 3 or 4) icon.Version = U32(808);
                // Callbacks are app-defined messages; never let a packet make us post a system one.
                if ((flags & NIF_MESSAGE) != 0) icon.CallbackMessage = U32(24) >= WM_USER ? U32(24) : 0;
                if ((flags & NIF_STATE) != 0 && (U32(292) & NIS_HIDDEN) != 0) icon.Hidden = (U32(288) & NIS_HIDDEN) != 0;
                if ((flags & NIF_TIP) != 0 && data.Length >= 288)
                    icon.Tip = System.Text.Encoding.Unicode.GetString(data, 32, 256).Split('\0')[0];
                if ((flags & NIF_ICON) != 0)
                {
                    icon.Image?.Dispose();
                    icon.Image = ToBitmap(Handle(28));
                }
            }
        }

        private static string ProcessName(IntPtr owner)
        {
            GetWindowThreadProcessId(owner, out uint pid);
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                return process.ProcessName;
            }
            catch { return "?"; }
        }

        private static Bitmap ToBitmap(IntPtr hIcon)
        {
            if (hIcon == IntPtr.Zero) return null;
            try
            {
                using Icon icon = Icon.FromHandle(hIcon); // borrowed: the app still owns the handle
                return icon.ToBitmap();
            }
            catch { return null; }
        }
    }
}
