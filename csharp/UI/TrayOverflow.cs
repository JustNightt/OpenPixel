using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using OpenPixel.Rendering;

namespace OpenPixel.UI
{
    // ========================================================================
    // Windows 11 hidden-icons overflow.
    //
    // Windows 11 has no NotifyIconOverflowWindow; the overflow is a XAML flyout
    // owned by Explorer. We open it through the keyboard path (Win+B, Home, then
    // UIA Invoke on the "Show hidden icons" chevron), park it under our
    // own popup, read its items through UI Automation and capture their icons
    // with PrintWindow. Clicks are forwarded with UIA Invoke / the context-menu
    // key, so apps that anchor menus to their icon still open next to it.
    // ========================================================================
    public sealed class TrayOverflowItem
    {
        public string Name = "";
        public Rectangle Bounds;   // screen rect of the native button
        public Bitmap Icon;        // cropped native icon, may be null
        public Rectangle IconRect; // screen rect of the native icon image
        internal Uia.IUIAutomationElement Element;
    }

    public static class TrayOverflow
    {
        private const string FlyoutClass = "TopLevelWindowForOverflowXamlIsland";

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);

        private static Uia.IUIAutomation _uia;

        public static IntPtr ForegroundFlyout()
        {
            IntPtr fg = Win32Layered.GetForegroundWindow();
            var cls = new StringBuilder(64);
            Win32Layered.GetClassNameW(fg, cls, cls.Capacity);
            // A closed flyout can keep foreground while hidden, so it must also be visible.
            return cls.ToString() == FlyoutClass && IsWindowVisible(fg) ? fg : IntPtr.Zero;
        }

        private static void Key(byte vk)
        {
            Win32Layered.keybd_event(vk, 0, 0, UIntPtr.Zero);
            Win32Layered.keybd_event(vk, 0, 2, UIntPtr.Zero);
        }

        private static IntPtr WaitForFlyout(int timeoutMs)
        {
            for (int waited = 0; waited < timeoutMs; waited += 15)
            {
                IntPtr f = ForegroundFlyout();
                if (f != IntPtr.Zero) return f;
                Thread.Sleep(15);
            }
            return IntPtr.Zero;
        }

        private static IntPtr OpenNative()
        {
            _uia ??= Uia.Create();

            // Win+B moves keyboard focus to the notification area, restoring its last focus: that may
            // reopen the overflow on one of its items, otherwise focus lands on a taskbar tray button.
            Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
            Key(0x42);                                          // B
            Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up

            IntPtr flyout = IntPtr.Zero;
            Uia.IUIAutomationElement focus = null;
            for (int waited = 0; waited < 600 && flyout == IntPtr.Zero && focus == null; waited += 15)
            {
                Thread.Sleep(15);
                flyout = ForegroundFlyout();
                if (flyout == IntPtr.Zero) focus = FocusedTaskbarButton();
            }
            if (flyout != IntPtr.Zero || focus == null) return flyout;

            Key(0x24); // Home: the "Show hidden icons" chevron is the tray's first item
            Thread.Sleep(60);
            focus = FocusedTaskbarButton();
            // The chevron draws a font glyph while app icons draw an image: never click an app by mistake
            // (with no hidden icons there is no chevron and Home lands elsewhere).
            if (focus == null || HasImageChild(focus)) return IntPtr.Zero;
            ((Uia.IUIAutomationInvokePattern)focus.GetCurrentPattern(Uia.InvokePatternId))?.Invoke();
            return WaitForFlyout(1000);
        }

        private static Uia.IUIAutomationElement FocusedTaskbarButton()
        {
            Uia.IUIAutomationElement focus = _uia.GetFocusedElement();
            if (focus == null || focus.CurrentControlType() != Uia.ButtonControlTypeId) return null;
            Uia.IUIAutomationTreeWalker walker = _uia.RawViewWalker();
            Uia.IUIAutomationElement e = walker.GetParentElement(focus);
            for (int i = 0; e != null && i < 6; ++i, e = walker.GetParentElement(e))
                if (e.CurrentClassName() == "Shell_TrayWnd") return focus;
            return null;
        }

        private static bool HasImageChild(Uia.IUIAutomationElement element)
        {
            Uia.IUIAutomationTreeWalker walker = _uia.RawViewWalker();
            for (var c = walker.GetFirstChildElement(element); c != null; c = walker.GetNextSiblingElement(c))
                if (c.CurrentControlType() == Uia.ImageControlTypeId) return true;
            return false;
        }

        // Opens the native flyout, moves it so it is centred on anchorX and ends above bottomY,
        // and returns its items. Blocking: call off the UI thread. Returns Zero if it did not open.
        public static IntPtr Open(int anchorX, int bottomY, Rectangle monitor, out Rectangle bounds, out List<TrayOverflowItem> items)
        {
            bounds = Rectangle.Empty;
            items = new List<TrayOverflowItem>();

            IntPtr flyout = ForegroundFlyout();
            if (flyout == IntPtr.Zero)
            {
                try { flyout = OpenNative(); }
                catch { }
            }
            if (flyout == IntPtr.Zero) return IntPtr.Zero;

            if (!Win32Layered.GetWindowRect(flyout, out Win32Layered.RECT r)) return IntPtr.Zero;
            int w = r.right - r.left, h = r.bottom - r.top;
            int x = Math.Clamp(anchorX - w / 2, monitor.Left + 8, monitor.Right - w - 8);
            int y = bottomY - h;
            Win32Layered.SetWindowPos(flyout, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // NOSIZE | NOZORDER | NOACTIVATE
            bounds = new Rectangle(x, y, w, h);
            HideToolTips(flyout);

            try
            {
                _uia ??= Uia.Create();
                Collect(_uia.ElementFromHandle(flyout), _uia.RawViewWalker(), items, 0);
            }
            catch { }
            CaptureIcons(flyout, bounds, items);
            return flyout;
        }

        // A freshly opened flyout can paint its icons a few frames late; re-capture until none is blank.
        private static void CaptureIcons(IntPtr flyout, Rectangle bounds, List<TrayOverflowItem> items)
        {
            for (int attempt = 0; attempt < 10; ++attempt)
            {
                using Bitmap shot = Capture(flyout, bounds.Width, bounds.Height);
                if (shot == null) return;
                bool blank = false;
                foreach (TrayOverflowItem item in items)
                {
                    item.Icon?.Dispose();
                    item.Icon = null;
                    var src = new Rectangle(item.IconRect.X - bounds.X, item.IconRect.Y - bounds.Y, item.IconRect.Width, item.IconRect.Height);
                    src.Intersect(new Rectangle(Point.Empty, shot.Size));
                    if (src.Width <= 0 || src.Height <= 0) continue;
                    item.Icon = shot.Clone(src, PixelFormat.Format32bppArgb);
                    blank |= IsBlank(item.Icon);
                }
                if (!blank) return;
                Thread.Sleep(30);
            }
        }

        private static bool IsBlank(Bitmap icon)
        {
            for (int y = 0; y < icon.Height; ++y)
                for (int x = 0; x < icon.Width; ++x)
                {
                    Color c = icon.GetPixel(x, y);
                    if (c.A > 0 && Math.Max(c.R, Math.Max(c.G, c.B)) > 40) return false;
                }
            return true;
        }

        // The keyboard-focused item shows a native tooltip in a popup the flyout owns; it would poke out from under our panel.
        public static void HideToolTips(IntPtr flyout)
        {
            Win32Layered.EnumWindows((hwnd, _) =>
            {
                if (Win32Layered.GetWindow(hwnd, 4 /* GW_OWNER */) == flyout && IsWindowVisible(hwnd))
                {
                    var cls = new StringBuilder(64);
                    Win32Layered.GetClassNameW(hwnd, cls, cls.Capacity);
                    if (cls.ToString() == "Xaml_WindowedPopupClass") Win32Layered.ShowWindow(hwnd, 0); // SW_HIDE
                }
                return true;
            }, IntPtr.Zero);
        }

        private static Bitmap Capture(IntPtr hwnd, int w, int h)
        {
            if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                bool ok = PrintWindow(hwnd, hdc, 2 /* PW_RENDERFULLCONTENT */);
                g.ReleaseHdc(hdc);
                if (ok) return bmp;
            }
            bmp.Dispose();
            return null;
        }

        private static void Collect(Uia.IUIAutomationElement parent, Uia.IUIAutomationTreeWalker walker,
            List<TrayOverflowItem> items, int depth)
        {
            if (parent == null || depth > 8 || items.Count >= 64) return;
            for (var c = walker.GetFirstChildElement(parent); c != null; c = walker.GetNextSiblingElement(c))
            {
                if (c.CurrentAutomationId() != "NotifyItemIcon")
                {
                    Collect(c, walker, items, depth + 1);
                    continue;
                }
                Uia.RECT b = c.CurrentBoundingRectangle();
                var item = new TrayOverflowItem
                {
                    Name = (c.CurrentName() ?? "").Trim(),
                    Bounds = Rectangle.FromLTRB(b.left, b.top, b.right, b.bottom),
                    Element = c,
                };
                // The button's first child is its icon image; crop that so the focus ring is left out.
                Uia.IUIAutomationElement img = walker.GetFirstChildElement(c);
                Uia.RECT ir = img != null ? img.CurrentBoundingRectangle() : b;
                item.IconRect = Rectangle.FromLTRB(ir.left, ir.top, ir.right, ir.bottom);
                items.Add(item);
            }
        }

        // Left click: UIA Invoke, which the tray maps to the icon's normal click.
        public static void Invoke(TrayOverflowItem item)
        {
            try { ((Uia.IUIAutomationInvokePattern)item.Element.GetCurrentPattern(Uia.InvokePatternId))?.Invoke(); }
            catch { }
        }

        // Right click: focus the item and press the context-menu key, as keyboard users do.
        public static void ContextMenu(TrayOverflowItem item)
        {
            try
            {
                item.Element.SetFocus();
                Thread.Sleep(40);
                Key(0x5D); // VK_APPS
            }
            catch { }
        }
    }

    // OpenPixel-styled panel drawn exactly over the parked native flyout: each icon sits where
    // Explorer thinks it is, so menus anchored to an icon still open beside it.
    public sealed class TrayOverflowPopupForm : Form
    {
        private const int HeaderHeight = 30;
        private const int Pad = 4;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _watch = new() { Interval = 100 };
        private List<TrayOverflowItem> _items = new();
        private IntPtr _flyout;
        private int _hover = -1;

        public event Action Dismissed;
        public long LastClosedMs { get; private set; }

        public TrayOverflowPopupForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 1, 1);
            // The native flyout closes itself on light dismiss (click elsewhere, Esc, an icon opening its menu).
            _watch.Tick += (_, _) =>
            {
                if (_flyout == IntPtr.Zero || !TrayOverflow.IsWindowVisible(_flyout)) { Dismiss(false); return; }
                TrayOverflow.HideToolTips(_flyout);
                // Focusing an item for its context menu raises the flyout; tuck it back directly under us
                // (not by raising us, which could cover the app's menu).
                if (Win32Layered.GetWindow(Handle, 2 /* GW_HWNDNEXT */) != _flyout)
                    Win32Layered.SetWindowPos(_flyout, Handle, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // NOSIZE | NOMOVE | NOACTIVATE
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; // LAYERED | TOOLWINDOW | NOACTIVATE
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void ShowFor(IntPtr flyout, Rectangle flyoutBounds, List<TrayOverflowItem> items)
        {
            DisposeItems();
            _flyout = flyout;
            _items = items;
            _hover = -1;
            // Slightly larger than the flyout so its edge and shadow never peek out.
            Bounds = new Rectangle(flyoutBounds.X - Pad, flyoutBounds.Y - HeaderHeight, flyoutBounds.Width + 2 * Pad, flyoutBounds.Height + HeaderHeight + Pad);
            if (!Visible) Show();
            Win32Layered.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // TOPMOST, NOSIZE | NOMOVE | NOACTIVATE
            _watch.Start();
            RenderNow();
        }

        public void Dismiss(bool dismissNative)
        {
            if (!Visible) return;
            _watch.Stop();
            // Esc closes the flyout only while it still has focus, so it never lands in another app.
            if (dismissNative && _flyout != IntPtr.Zero && TrayOverflow.ForegroundFlyout() == _flyout)
            {
                Win32Layered.keybd_event(0x1B, 0, 0, UIntPtr.Zero);
                Win32Layered.keybd_event(0x1B, 0, 2, UIntPtr.Zero);
            }
            _flyout = IntPtr.Zero;
            Hide();
            LastClosedMs = Environment.TickCount64;
            DisposeItems();
            Dismissed?.Invoke();
        }

        private Rectangle LocalRect(Rectangle screen) =>
            new(screen.X - Left, screen.Y - Top, screen.Width, screen.Height);

        private int HitItem(Point p)
        {
            for (int i = 0; i < _items.Count; ++i)
                if (LocalRect(_items[i].Bounds).Contains(p)) return i;
            return -1;
        }

        private void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated || Width < 4) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            var box = new RectangleF(1, 1, Width - 2, Height - 2);
            _renderer.FillRoundedRect(box, 12.0f, Color.FromArgb(255, 16, 16, 18)); // opaque: the parked native flyout sits right underneath
            _renderer.DrawRoundedRect(box, 12.0f, Color.FromArgb(56, 255, 255, 255), 1.0f);

            string title = _hover >= 0 ? _items[_hover].Name.Split('\n')[0] : (_items.Count == 0 ? "No hidden icons" : "Hidden icons");
            _renderer.DrawTextStr(title, new RectangleF(14, 7, Width - 28, 18), 9.0f, _hover < 0, Color.FromArgb(255, 242, 242, 246));
            _renderer.DrawLine(10, HeaderHeight, Width - 10, HeaderHeight, Color.FromArgb(28, 255, 255, 255), 1.0f);

            Graphics g = _renderer.G;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            for (int i = 0; i < _items.Count; ++i)
            {
                TrayOverflowItem item = _items[i];
                Rectangle cell = LocalRect(item.Bounds);
                if (i == _hover)
                    _renderer.FillRoundedRect(new RectangleF(cell.X + 3, cell.Y + 3, cell.Width - 6, cell.Height - 6), 8.0f, Color.FromArgb(40, 255, 255, 255));
                // Drawn 1:1 at the native icon's own position, so it stays pixel-crisp.
                if (item.Icon != null) g.DrawImage(item.Icon, LocalRect(item.IconRect));
            }
            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = HitItem(e.Location);
            if (hit != _hover) { _hover = hit; RenderNow(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != -1) { _hover = -1; RenderNow(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitItem(e.Location);
            if (hit < 0) return;
            TrayOverflowItem item = _items[hit];
            bool right = e.Button == MouseButtons.Right;
            // UIA calls block on Explorer; keep them off the UI thread. The flyout closes itself afterwards.
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                if (right) TrayOverflow.ContextMenu(item);
                else TrayOverflow.Invoke(item);
            });
        }

        private void DisposeItems()
        {
            foreach (TrayOverflowItem item in _items) item.Icon?.Dispose();
            _items = new List<TrayOverflowItem>();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _watch.Dispose();
                DisposeItems();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
