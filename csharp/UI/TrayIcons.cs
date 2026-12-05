using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using OpenPixel.Core;

namespace OpenPixel.UI
{
    public sealed class TrayEntry
    {
        public Bitmap Icon;
        public string Tooltip = "";
        public IntPtr Hwnd = IntPtr.Zero;
        public uint Id;
        public uint CallbackMessage;
        public uint Version;
    }

    // ========================================================================
    // Real notification-area icons.
    //
    // 1. On Windows 10 / classic Explorer, reads ToolbarWindow32 under TrayNotifyWnd.
    // 2. On Windows 11 (where Explorer replaced ToolbarWindow32 with XAML SystemTray),
    //    runs a non-elevated hidden Shell_TrayWnd WM_COPYDATA listener on a background
    //    thread that captures Shell_NotifyIcon registrations while forwarding every
    //    WM_COPYDATA unchanged to Explorer's real Shell_TrayWnd.
    // ========================================================================
    public static class TrayIcons
    {
        private const int TB_BUTTONCOUNT = 0x0418;
        private const int TB_GETBUTTON = 0x0417;
        private const int TB_GETIMAGELIST = 0x0431;
        private const int TBSTATE_HIDDEN = 0x08;
        private const int BTNS_SEP = 0x01;
        private const uint PROCESS_VM_OPERATION = 0x0008;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_VM_WRITE = 0x0020;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;
        private const uint ILD_TRANSPARENT = 0x0001;

        private const int WM_DESTROY = 0x0002;
        private const int WM_COPYDATA = 0x004A;
        private const int WM_USER = 0x0400;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_CONTEXTMENU = 0x007B;
        private const int NIN_SELECT = 0x0400;

        private const uint SHELLTRAY_SIGNATURE = 0x34753423;
        private const uint NIM_ADD = 0;
        private const uint NIM_MODIFY = 1;
        private const uint NIM_DELETE = 2;
        private const uint NIM_SETVERSION = 4;

        private const uint NIF_MESSAGE = 0x01;
        private const uint NIF_ICON = 0x02;
        private const uint NIF_TIP = 0x04;
        private const uint NIF_STATE = 0x08;
        private const uint NIS_HIDDEN = 0x01;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        private struct TBBUTTON
        {
            public int iBitmap;
            public int idCommand;
            public byte fsState;
            public byte fsStyle;
            public byte bReserved0;
            public byte bReserved1;
            public IntPtr dwData;
            public IntPtr iString;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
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
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string lpString);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
        [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
        [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandleW(string moduleName);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll")] private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint type);
        [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, out TBBUTTON buffer, UIntPtr size, out UIntPtr read);
        [DllImport("comctl32.dll")] private static extern IntPtr ImageList_GetIcon(IntPtr himl, int index, uint flags);

        private sealed class CapturedIcon
        {
            public IntPtr Hwnd;
            public uint Id;
            public uint CallbackMessage;
            public uint Version;
            public string Tooltip = "";
            public bool Hidden;
            public Bitmap Icon;
        }

        private static readonly object Sync = new();
        private static List<TrayEntry> _cached = new();
        private static long _lastScanMs;
        private static int _scanning;

        // Windows 11 Shell_TrayWnd WM_COPYDATA listener state
        private static readonly Dictionary<(IntPtr Hwnd, uint Id), CapturedIcon> Win11Icons = new();
        private static Thread _listenerThread;
        private static IntPtr _listenerHwnd = IntPtr.Zero;
        private static IntPtr _realShellTrayHwnd = IntPtr.Zero;
        private static WndProcDelegate _wndProcKeepAlive;
        private static volatile bool _listenerStarted;
        private static volatile bool _shuttingDown;

        public static IReadOnlyList<Bitmap> Snapshot()
        {
            var entries = SnapshotEntries();
            var list = new List<Bitmap>(entries.Count);
            foreach (var e in entries)
            {
                if (e.Icon != null) list.Add(e.Icon);
            }
            return list;
        }

        public static IReadOnlyList<TrayEntry> SnapshotEntries()
        {
            lock (Sync)
            {
                if (Environment.TickCount64 - _lastScanMs > 3000 && Interlocked.CompareExchange(ref _scanning, 1, 0) == 0)
                {
                    _lastScanMs = Environment.TickCount64;
                    _ = System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            List<TrayEntry> fresh = ReadClassicToolbar();
                            if (fresh.Count == 0 && !_shuttingDown)
                            {
                                EnsureWin11ListenerStarted();
                                fresh = BuildWin11Snapshot();
                            }
                            lock (Sync)
                            {
                                foreach (var old in _cached)
                                {
                                    try { old.Icon?.Dispose(); } catch { }
                                }
                                _cached = fresh;
                            }
                        }
                        catch { }
                        finally { Interlocked.Exchange(ref _scanning, 0); }
                    });
                }
                return _cached;
            }
        }

        public static void InvokeClick(TrayEntry entry, bool rightClick, int screenX, int screenY)
        {
            if (entry == null || entry.Hwnd == IntPtr.Zero || entry.CallbackMessage < WM_USER) return;
            if (!IsWindow(entry.Hwnd)) return;
            try
            {
                SetForegroundWindow(entry.Hwnd);
                if (entry.Version >= 4)
                {
                    IntPtr wParam = new IntPtr(((screenY & 0xFFFF) << 16) | (screenX & 0xFFFF));
                    if (rightClick)
                    {
                        IntPtr lpDown = new IntPtr(((int)entry.Id << 16) | WM_RBUTTONDOWN);
                        IntPtr lpUp = new IntPtr(((int)entry.Id << 16) | WM_RBUTTONUP);
                        IntPtr lpCtx = new IntPtr(((int)entry.Id << 16) | WM_CONTEXTMENU);
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wParam, lpDown);
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wParam, lpUp);
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wParam, lpCtx);
                    }
                    else
                    {
                        IntPtr lpDown = new IntPtr(((int)entry.Id << 16) | WM_LBUTTONDOWN);
                        IntPtr lpUp = new IntPtr(((int)entry.Id << 16) | WM_LBUTTONUP);
                        IntPtr lpSel = new IntPtr(((int)entry.Id << 16) | NIN_SELECT);
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wParam, lpDown);
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wParam, lpUp);
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wParam, lpSel);
                    }
                }
                else
                {
                    IntPtr wp = new IntPtr(entry.Id);
                    if (rightClick)
                    {
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wp, new IntPtr(WM_RBUTTONDOWN));
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wp, new IntPtr(WM_RBUTTONUP));
                    }
                    else
                    {
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wp, new IntPtr(WM_LBUTTONDOWN));
                        PostMessageW(entry.Hwnd, entry.CallbackMessage, wp, new IntPtr(WM_LBUTTONUP));
                    }
                }
            }
            catch { }
        }

        public static void Shutdown()
        {
            _shuttingDown = true;
            IntPtr hwnd = _listenerHwnd;
            if (hwnd != IntPtr.Zero)
            {
                try { PostMessageW(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            lock (Sync)
            {
                foreach (var kv in Win11Icons)
                {
                    try { kv.Value.Icon?.Dispose(); } catch { }
                }
                Win11Icons.Clear();
            }
        }

        private static bool IsProcessElevated()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(id);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static void EnsureWin11ListenerStarted()
        {
            if (_listenerStarted || _shuttingDown) return;
            if (IsProcessElevated()) return; // UIPI would block non-elevated apps from sending WM_COPYDATA
            lock (Sync)
            {
                if (_listenerStarted || _shuttingDown) return;
                _listenerStarted = true;
                _listenerThread = new Thread(RunWin11ListenerLoop)
                {
                    IsBackground = true,
                    Name = "OpenPixel.TrayListener"
                };
                _listenerThread.Start();
            }
        }

        private static void RunWin11ListenerLoop()
        {
            try
            {
                // Capture Explorer's real Shell_TrayWnd BEFORE creating our listener window
                _realShellTrayHwnd = FindWindowW("Shell_TrayWnd", null);
                if (_realShellTrayHwnd == IntPtr.Zero) return;

                _wndProcKeepAlive = ListenerWndProc;
                IntPtr hInst = GetModuleHandleW(null);
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = _wndProcKeepAlive,
                    hInstance = hInst,
                    lpszClassName = "Shell_TrayWnd"
                };
                RegisterClassExW(ref wc);

                _listenerHwnd = CreateWindowExW(
                    0x00000080 /* WS_EX_TOOLWINDOW */,
                    "Shell_TrayWnd",
                    "OpenPixelTrayProxy",
                    0,
                    0, 0, 0, 0,
                    IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

                if (_listenerHwnd == IntPtr.Zero) return;

                // Ask running tray apps to re-register their icons so we capture existing ones too.
                uint taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
                if (taskbarCreatedMsg != 0)
                {
                    PostMessageW(new IntPtr(0xFFFF /* HWND_BROADCAST */), taskbarCreatedMsg, IntPtr.Zero, IntPtr.Zero);
                }

                while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            catch { }
            finally
            {
                IntPtr h = _listenerHwnd;
                _listenerHwnd = IntPtr.Zero;
                if (h != IntPtr.Zero)
                {
                    try { DestroyWindow(h); } catch { }
                }
            }
        }

        private static IntPtr ListenerWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
            {
                try
                {
                    var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                    if (cds.dwData.ToInt64() == 1 && cds.lpData != IntPtr.Zero && cds.cbData >= 36)
                    {
                        ParseShellTrayData(cds.lpData, cds.cbData);
                    }
                }
                catch { }

                // Always forward unchanged to Explorer's real Shell_TrayWnd
                IntPtr real = _realShellTrayHwnd;
                if (real != IntPtr.Zero && real != hWnd && IsWindow(real))
                {
                    SendMessageTimeoutW(real, WM_COPYDATA, wParam, lParam, SMTO_ABORTIFHUNG, 500, out IntPtr fwdResult);
                    return fwdResult;
                }
                return new IntPtr(1);
            }
            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static void ParseShellTrayData(IntPtr ptr, int cbData)
        {
            uint sig = unchecked((uint)Marshal.ReadInt32(ptr, 0));
            if (sig != SHELLTRAY_SIGNATURE) return;

            uint dwMessage = unchecked((uint)Marshal.ReadInt32(ptr, 4));
            // NOTIFYICONDATAW32 starts at offset 8
            uint nidHwnd32 = unchecked((uint)Marshal.ReadInt32(ptr, 12));
            uint uID = unchecked((uint)Marshal.ReadInt32(ptr, 16));
            uint uFlags = unchecked((uint)Marshal.ReadInt32(ptr, 20));
            uint uCallback = unchecked((uint)Marshal.ReadInt32(ptr, 24));
            uint hIcon32 = unchecked((uint)Marshal.ReadInt32(ptr, 28));

            IntPtr targetHwnd = new IntPtr(unchecked((int)nidHwnd32));
            if (targetHwnd == IntPtr.Zero) return;

            // Ignore our own process's tray icon
            GetWindowThreadProcessId(targetHwnd, out uint ownerPid);
            if ((int)ownerPid == Environment.ProcessId) return;

            var key = (targetHwnd, uID);

            if (dwMessage == NIM_DELETE)
            {
                lock (Sync)
                {
                    if (Win11Icons.TryGetValue(key, out var existing))
                    {
                        try { existing.Icon?.Dispose(); } catch { }
                        Win11Icons.Remove(key);
                    }
                }
                return;
            }

            if (dwMessage != NIM_ADD && dwMessage != NIM_MODIFY && dwMessage != NIM_SETVERSION) return;

            string tip = null;
            if ((uFlags & NIF_TIP) != 0 && cbData >= 32 + 2)
            {
                int maxChars = Math.Min(128, (cbData - 32) / 2);
                tip = ReadNullTerminatedUnicode(IntPtr.Add(ptr, 32), maxChars);
            }

            Bitmap bmp = null;
            if ((uFlags & NIF_ICON) != 0 && hIcon32 != 0)
            {
                try
                {
                    IntPtr hIcon = new IntPtr(unchecked((int)hIcon32));
                    using Icon managed = Icon.FromHandle(hIcon);
                    using Bitmap raw = managed.ToBitmap();
                    bmp = Normalise(raw);
                }
                catch { bmp = null; }
            }

            lock (Sync)
            {
                if (!Win11Icons.TryGetValue(key, out var item))
                {
                    if (dwMessage == NIM_SETVERSION) return;
                    item = new CapturedIcon { Hwnd = targetHwnd, Id = uID };
                    Win11Icons[key] = item;
                }

                if ((uFlags & NIF_MESSAGE) != 0 && uCallback >= WM_USER)
                    item.CallbackMessage = uCallback;

                if (tip != null)
                    item.Tooltip = tip;

                if (bmp != null)
                {
                    try { item.Icon?.Dispose(); } catch { }
                    item.Icon = bmp;
                }

                if ((uFlags & NIF_STATE) != 0 && cbData >= 296)
                {
                    uint dwState = unchecked((uint)Marshal.ReadInt32(ptr, 288));
                    uint dwStateMask = unchecked((uint)Marshal.ReadInt32(ptr, 292));
                    if ((dwStateMask & NIS_HIDDEN) != 0)
                        item.Hidden = (dwState & NIS_HIDDEN) != 0;
                }

                if (dwMessage == NIM_SETVERSION && cbData >= 812)
                {
                    item.Version = unchecked((uint)Marshal.ReadInt32(ptr, 808));
                }
            }
        }

        private static string ReadNullTerminatedUnicode(IntPtr ptr, int maxChars)
        {
            var chars = new char[maxChars];
            int len = 0;
            for (int i = 0; i < maxChars; ++i)
            {
                char c = (char)Marshal.ReadInt16(ptr, i * 2);
                if (c == '\0') break;
                chars[len++] = c;
            }
            return new string(chars, 0, len).Trim();
        }

        private static List<TrayEntry> BuildWin11Snapshot()
        {
            var result = new List<TrayEntry>();
            var deadKeys = new List<(IntPtr, uint)>();
            lock (Sync)
            {
                foreach (var kv in Win11Icons)
                {
                    if (!IsWindow(kv.Key.Hwnd))
                    {
                        deadKeys.Add(kv.Key);
                        continue;
                    }
                    var item = kv.Value;
                    if (item.Hidden || item.Icon == null) continue;
                    try
                    {
                        result.Add(new TrayEntry
                        {
                            Icon = (Bitmap)item.Icon.Clone(),
                            Tooltip = item.Tooltip ?? "",
                            Hwnd = item.Hwnd,
                            Id = item.Id,
                            CallbackMessage = item.CallbackMessage,
                            Version = item.Version
                        });
                    }
                    catch { }
                    if (result.Count >= 12) break;
                }
                foreach (var dead in deadKeys)
                {
                    if (Win11Icons.TryGetValue(dead, out var d))
                    {
                        try { d.Icon?.Dispose(); } catch { }
                        Win11Icons.Remove(dead);
                    }
                }
            }
            return result;
        }

        private static List<TrayEntry> ReadClassicToolbar()
        {
            var icons = new List<TrayEntry>();
            IntPtr toolbar = FindTrayToolbar();
            if (toolbar == IntPtr.Zero) return icons;

            GetWindowThreadProcessId(toolbar, out uint pid);
            if (pid == 0) return icons;

            IntPtr process = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
            if (process == IntPtr.Zero) return icons;

            IntPtr remote = VirtualAllocEx(process, IntPtr.Zero, new UIntPtr(0x1000), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            try
            {
                if (remote == IntPtr.Zero) return icons;

                IntPtr himl = SendMessageW(toolbar, TB_GETIMAGELIST, IntPtr.Zero, IntPtr.Zero);
                if (himl == IntPtr.Zero) return icons;

                int count = SendMessageW(toolbar, TB_BUTTONCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt32();
                count = Math.Min(count, 24);

                for (int i = 0; i < count && icons.Count < 8; ++i)
                {
                    if (SendMessageW(toolbar, TB_GETBUTTON, new IntPtr(i), remote) == IntPtr.Zero) continue;
                    if (!ReadProcessMemory(process, remote, out TBBUTTON button, new UIntPtr((uint)Marshal.SizeOf<TBBUTTON>()), out _)) continue;
                    if ((button.fsState & TBSTATE_HIDDEN) != 0) continue;
                    if ((button.fsStyle & BTNS_SEP) != 0) continue;
                    if (button.iBitmap < 0) continue;

                    IntPtr hIcon = ImageList_GetIcon(himl, button.iBitmap, ILD_TRANSPARENT);
                    if (hIcon == IntPtr.Zero) continue;
                    try
                    {
                        using Icon managed = Icon.FromHandle(hIcon);
                        using Bitmap raw = managed.ToBitmap();
                        icons.Add(new TrayEntry { Icon = Normalise(raw) });
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            finally
            {
                if (remote != IntPtr.Zero) VirtualFreeEx(process, remote, UIntPtr.Zero, MEM_RELEASE);
                CloseHandle(process);
            }
            return icons;
        }

        private static IntPtr FindTrayToolbar()
        {
            IntPtr shell = FindWindowW("Shell_TrayWnd", null);
            if (shell == IntPtr.Zero) return IntPtr.Zero;

            IntPtr notify = FindWindowExW(shell, IntPtr.Zero, "TrayNotifyWnd", null);
            if (notify == IntPtr.Zero) return IntPtr.Zero;

            IntPtr pager = FindWindowExW(notify, IntPtr.Zero, "SysPager", null);
            IntPtr parent = pager != IntPtr.Zero ? pager : notify;
            IntPtr toolbar = FindWindowExW(parent, IntPtr.Zero, "ToolbarWindow32", null);
            if (toolbar != IntPtr.Zero) return toolbar;

            IntPtr overflow = FindWindowW("NotifyIconOverflowWindow", null);
            if (overflow != IntPtr.Zero)
                toolbar = FindWindowExW(overflow, IntPtr.Zero, "ToolbarWindow32", null);
            return toolbar;
        }

        private static Bitmap Normalise(Bitmap source)
        {
            const int size = 22;
            var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(target))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, size, size));
            }
            return target;
        }
    }
}
