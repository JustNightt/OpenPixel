using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;

namespace OpenPixel.UI
{
    // ========================================================================
    // The tray works like the Windows 11 one: the bar shows only the icons the
    // user dragged onto it; everything else waits in a flyout behind the
    // chevron. Drag an icon out of the flyout to show it, back to hide it.
    // ========================================================================
    public sealed partial class BottomTaskbarForm
    {
        private TrayFlyoutForm _trayFlyout;
        private RectangleF _chevron;
        private TrayIcon _trayPress;
        private Point _trayPressAt;
        private bool _trayDragging;
        private bool _trayDoubleClick;
        private Cursor _dragCursor;

        private Rectangle ChevronOnScreen
        {
            get
            {
                Rectangle r = Rectangle.Round(_chevron);
                r.Offset(Left, Top);
                return r;
            }
        }

        // Shows `key` before `beforeKey` (or last); hides it when `show` is false.
        internal static void MoveTrayPin(List<string> pins, string key, bool show, string beforeKey = null)
        {
            if (show && key == beforeKey) return;
            pins.Remove(key);
            if (!show) return;
            int at = beforeKey == null ? -1 : pins.IndexOf(beforeKey);
            pins.Insert(at < 0 ? pins.Count : at, key);
        }

        private List<TrayIcon> PinnedTrayIcons(IReadOnlyList<TrayIcon> all)
        {
            var shown = new List<TrayIcon>();
            foreach (string key in _state.Settings.TaskbarTrayPinned)
                shown.AddRange(System.Linq.Enumerable.Where(all, i => i.Key == key));
            return shown;
        }

        private List<TrayIcon> HiddenTrayIcons()
            => System.Linq.Enumerable.ToList(System.Linq.Enumerable.Where(
                TrayIcons.Snapshot(), i => !_state.Settings.TaskbarTrayPinned.Contains(i.Key)));

        private void ToggleTrayOverflow()
        {
            if (_trayFlyout is { Visible: true }) _trayFlyout.Hide();
            else OpenTrayFlyout();
            RenderNow();
        }

        private void OpenTrayFlyout()
        {
            _trayFlyout ??= new TrayFlyoutForm(this);
            _hoverPopup?.Hide();
            Rectangle chevron = ChevronOnScreen;
            _trayFlyout.Open(chevron.Left + chevron.Width / 2, Top - 6);
        }

        // Mouse handling shared by the icons on the bar and in the flyout. The control that
        // got the button down keeps the capture, so it reports the move and the release too.
        internal void TrayDown(TrayIcon icon, bool doubleClick)
        {
            _trayPress = icon;
            _trayPressAt = Cursor.Position;
            _trayDoubleClick = doubleClick;
        }

        internal void TrayMove(Control source)
        {
            if (_trayPress == null || _trayDragging || (MouseButtons & MouseButtons.Left) == 0) return;
            Size slack = SystemInformation.DragSize;
            if (Math.Abs(Cursor.Position.X - _trayPressAt.X) < slack.Width &&
                Math.Abs(Cursor.Position.Y - _trayPressAt.Y) < slack.Height) return;

            _trayDragging = true;
            using (var picture = new Bitmap(24, 24))
            {
                using (Graphics g = Graphics.FromImage(picture)) TrayIcons.Draw(g, _trayPress, new RectangleF(0, 0, 24, 24));
                _dragCursor = new Cursor(picture.GetHicon());
            }
            source.Cursor = _dragCursor;
            if (_trayFlyout is not { Visible: true }) OpenTrayFlyout(); // somewhere to drop it
        }

        internal void TrayUp(Control source, MouseButtons button)
        {
            TrayIcon icon = _trayPress;
            if (icon == null) return;
            _trayPress = null;
            Point at = Cursor.Position;

            if (!_trayDragging)
            {
                if (source == _trayFlyout) _trayFlyout.Hide();
                TrayIcons.Click(icon, button, _trayDoubleClick, at);
                return;
            }

            _trayDragging = false;
            source.Cursor = Cursors.Default;
            DestroyIcon(_dragCursor.Handle);
            _dragCursor.Dispose();
            _dragCursor = null;
            DropTrayIcon(icon, at);
        }

        private void DropTrayIcon(TrayIcon icon, Point at)
        {
            bool intoFlyout = ChevronOnScreen.Contains(at) ||
                              (_trayFlyout is { Visible: true } && _trayFlyout.Bounds.Contains(at));
            if (!intoFlyout && !Bounds.Contains(at)) return; // dropped elsewhere: leave it be

            string before = null;
            foreach (var z in _trayZones)
            {
                if (at.X - Left >= z.Rect.X + z.Rect.Width * 0.5f) continue;
                before = z.Icon.Key;
                break;
            }
            lock (_state.SyncRoot) MoveTrayPin(_state.Settings.TaskbarTrayPinned, icon.Key, !intoFlyout, before);
            ConfigManager.SaveAtomic(_state);
            RenderNow();
            if (_trayFlyout is { Visible: true }) _trayFlyout.Reload();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) _trayFlyout?.Hide();
        }

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

        // The panel of hidden icons above the chevron.
        private sealed class TrayFlyoutForm : Form
        {
            private const int Cell = 40, Columns = 5, Pad = 8, Footer = 22;

            private readonly BottomTaskbarForm _bar;
            private readonly LiquidGlassRenderer _renderer = new();
            private readonly System.Windows.Forms.Timer _watch = new() { Interval = 60 };
            private List<TrayIcon> _icons = new();
            private int _hover = -1, _centerX, _bottom, _ticks;

            [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

            public TrayFlyoutForm(BottomTaskbarForm bar)
            {
                _bar = bar;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);
                _watch.Tick += (_, _) => Watch();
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

            public void Open(int centerX, int bottom)
            {
                _centerX = centerX;
                _bottom = bottom;
                _hover = -1;
                if (!Visible) Show();
                Reload();
                _watch.Start();
            }

            public void Reload()
            {
                _icons = _bar.HiddenTrayIcons();
                int rows = Math.Max(1, (_icons.Count + Columns - 1) / Columns);
                int w = Pad * 2 + Columns * Cell, h = Pad * 2 + rows * Cell + Footer;
                Rectangle mon = Screen.FromPoint(new Point(_centerX, _bottom)).Bounds;
                Bounds = new Rectangle(Math.Clamp(_centerX - w / 2, mon.Left + 8, mon.Right - w - 8), _bottom - h, w, h);
                RenderNow();
            }

            private static Rectangle CellRect(int i)
                => new(Pad + i % Columns * Cell, Pad + i / Columns * Cell, Cell, Cell);

            private int IconAt(Point p)
            {
                for (int i = 0; i < _icons.Count; ++i)
                    if (CellRect(i).Contains(p)) return i;
                return -1;
            }

            private void RenderNow()
            {
                if (IsDisposed || !IsHandleCreated || !_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
                var box = new RectangleF(1, 1, Width - 2, Height - 2);
                _renderer.FillRoundedRect(box, 14, Color.FromArgb(242, 16, 16, 18));
                _renderer.DrawRoundedRect(box, 14, Color.FromArgb(56, 255, 255, 255), 1.0f);

                for (int i = 0; i < _icons.Count; ++i)
                {
                    Rectangle cell = CellRect(i);
                    if (i == _hover) _renderer.FillRoundedRect(cell, 9, Color.FromArgb(34, 255, 255, 255));
                    TrayIcons.Draw(_renderer.G, _icons[i], new RectangleF(cell.X + 10, cell.Y + 10, 20, 20));
                }

                string hint = _hover >= 0 && _hover < _icons.Count ? _icons[_hover].Tip.Split('\n')[0].Trim()
                    : _icons.Count == 0 ? "No hidden icons" : "Drag icons to the taskbar";
                _renderer.DrawTextStr(hint, new RectangleF(Pad, Height - Pad - Footer + 2, Width - Pad * 2, Footer - 2),
                    8.6f, false, Color.FromArgb(255, 150, 150, 158), hAlign: StringAlignment.Center);
                _renderer.EndLayeredFrame(Handle, Location, 255);
            }

            // A window that never takes focus is not told about clicks elsewhere, so look for them.
            private void Watch()
            {
                if (!Visible) { _watch.Stop(); return; }
                bool pressed = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
                if (pressed && _bar._trayPress == null && !Bounds.Contains(Cursor.Position) &&
                    !_bar.ChevronOnScreen.Contains(Cursor.Position))
                {
                    Hide();
                    _bar.RenderNow();
                    return;
                }
                if (++_ticks % 10 == 0 && !_bar._trayDragging) Reload(); // icons come, go and animate
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                int i = IconAt(e.Location);
                if (i >= 0) _bar.TrayDown(_icons[i], e.Clicks > 1);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                _bar.TrayMove(this);
                int i = IconAt(e.Location);
                if (i == _hover) return;
                _hover = i;
                RenderNow();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                if (_hover < 0) return;
                _hover = -1;
                if (Visible) RenderNow();
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                _bar.TrayUp(this, e.Button);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _watch.Dispose();
                    _renderer.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
