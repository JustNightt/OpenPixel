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
        private const float TraySlot = 26.0f;

        private TrayFlyoutForm _trayFlyout;
        private RectangleF _chevron;
        private float _trayStartX; // where the first icon on the bar sits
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

        private static int TrayInsertIndex(float offset, int count)
            => Math.Clamp((int)MathF.Floor(offset / TraySlot + 0.5f), 0, count);

        private bool IsOverBarTray(Point at)
            => Bounds.Contains(at) && !ChevronOnScreen.Contains(at) &&
               !(_trayFlyout is { IsOpen: true } && _trayFlyout.Bounds.Contains(at));

        // The icons on the bar in order; while one is dragged over the bar, `gap` is the
        // slot the others hold open for it.
        private List<TrayIcon> TrayBarLayout(IReadOnlyList<TrayIcon> all, out int gap)
        {
            List<TrayIcon> shown = PinnedTrayIcons(all);
            gap = -1;
            if (!_trayDragging) return shown;
            shown.RemoveAll(i => i.Key == _trayPress.Key);
            if (IsOverBarTray(Cursor.Position))
                gap = TrayInsertIndex(Cursor.Position.X - Left - _trayStartX, shown.Count);
            return shown;
        }

        private float AnimateFrom(string key, float from, float target)
        {
            _animValues.TryAdd(key, from);
            return Animate(key, target);
        }

        private void ForgetTrayAnimation(string key)
        {
            foreach (string name in new[] { "trayx:" + key, "trayin:" + key })
            {
                _animValues.Remove(name);
                _animTargets.Remove(name);
            }
        }

        // Overflow chevron, then the icons the user keeps on the bar.
        private void DrawTray(ref float cursor, float cy, ThemeSpec theme, List<TrayIcon> icons, int gap, float width)
        {
            var chevron = new RectangleF(cursor, cy - 12, 22, 24);
            _chevron = chevron;
            bool open = _trayFlyout is { IsOpen: true };
            float hover = Animate("tb-chev", open || _renderer.IsHovered(chevron, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (hover > 0.01f) _renderer.FillRoundedRect(chevron, 7, Color.FromArgb((int)(34 * hover), 255, 255, 255));
            if (!open) _hoverZones.Add((chevron, "Show hidden icons", null));
            DrawChevron(chevron.X + 11, cy, 1.0f - 2.0f * Animate("tb-chev-flip", open ? 1.0f : 0.0f), theme.TextPrimary);
            _renderer.AddHitRegion("tb-overflow", chevron, ToggleTrayOverflow);
            cursor += 24;
            _trayStartX = cursor;

            for (int i = 0; i < icons.Count; ++i)
            {
                TrayIcon icon = icons[i];
                float slot = (i + (gap >= 0 && i >= gap ? 1 : 0)) * TraySlot;
                float x = cursor + Animate("trayx:" + icon.Key, slot);
                float appear = AnimateFrom("trayin:" + icon.Key, 0.0f, 1.0f);
                var zone = new RectangleF(x, cy - 13, TraySlot, TraySlot);
                float glow = Animate("trayhov:" + icon.Key, _renderer.IsHovered(zone, _mouseX, _mouseY) ? 1.0f : 0.0f);
                if (glow > 0.01f) _renderer.FillRoundedRect(zone, 7, Color.FromArgb((int)(34 * glow), 255, 255, 255));
                float side = 17.0f * appear * (1.0f + 0.12f * glow);
                TrayIcons.Draw(_renderer.G, icon, new RectangleF(x + (TraySlot - side) * 0.5f, cy - side * 0.5f, side, side));
                _trayZones.Add((zone, icon));
                string tip = icon.Tip.Split('\n')[0].Trim();
                if (tip.Length > 0) _hoverZones.Add((zone, tip, null));
            }
            cursor += width;
        }

        // A small, soft chevron; `up` runs from 1 (pointing up) to -1 (down).
        private void DrawChevron(float x, float y, float up, Color color)
        {
            float h = 1.5f * up;
            using var pen = new Pen(color, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            using var path = new GraphicsPath();
            path.AddLine(x - 3.6f, y + h, x - 0.9f, y - h * 0.8f);
            path.AddBezier(x - 0.9f, y - h * 0.8f, x - 0.3f, y - h * 1.35f, x + 0.3f, y - h * 1.35f, x + 0.9f, y - h * 0.8f);
            path.AddLine(x + 0.9f, y - h * 0.8f, x + 3.6f, y + h);
            _renderer.G.DrawPath(pen, path);
        }

        private void ToggleTrayOverflow()
        {
            if (_trayFlyout is { IsOpen: true }) _trayFlyout.FadeOut();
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
            if (_trayDragging) _paintPending = true; // the gap follows the pointer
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
            if (_trayFlyout is not { IsOpen: true }) OpenTrayFlyout(); // somewhere to drop it
        }

        internal void TrayUp(Control source, MouseButtons button)
        {
            TrayIcon icon = _trayPress;
            if (icon == null) return;
            _trayPress = null;
            Point at = Cursor.Position;

            if (!_trayDragging)
            {
                if (source == _trayFlyout) _trayFlyout.FadeOut();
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
                              (_trayFlyout is { IsOpen: true } && _trayFlyout.Bounds.Contains(at));
            if (intoFlyout || Bounds.Contains(at)) // dropped elsewhere: leave it be
            {
                List<TrayIcon> others = PinnedTrayIcons(TrayIcons.Snapshot());
                others.RemoveAll(i => i.Key == icon.Key);
                int index = TrayInsertIndex(at.X - Left - _trayStartX, others.Count);
                string before = index < others.Count ? others[index].Key : null;
                lock (_state.SyncRoot) MoveTrayPin(_state.Settings.TaskbarTrayPinned, icon.Key, !intoFlyout, before);
                ConfigManager.SaveAtomic(_state);
            }
            ForgetTrayAnimation(icon.Key); // it grows in where it landed
            RenderNow();
            if (_trayFlyout is { IsOpen: true }) _trayFlyout.Reload();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) _trayFlyout?.Hide();
        }

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

        // The panel of hidden icons above the chevron. It rises and fades in, and its
        // icons glide to their places when the set changes.
        private sealed class TrayFlyoutForm : Form
        {
            private const int Cell = 40, Columns = 5, Pad = 8, Footer = 22, Rise = 12;

            private sealed class CellState { public float X, Y, Glow, Scale; }

            private readonly BottomTaskbarForm _bar;
            private readonly LiquidGlassRenderer _renderer = new();
            private readonly System.Windows.Forms.Timer _timer = new() { Interval = 12 };
            private readonly Dictionary<string, CellState> _cells = new();
            private List<TrayIcon> _icons = new();
            private int _hover = -1, _centerX, _bottom;
            private float _shown;  // 0 = gone, 1 = fully open
            private float _height;
            private long _lastTicks, _reloadMs;
            private bool _highRes, _dirty;

            public bool IsOpen { get; private set; } // false while fading out

            [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

            public TrayFlyoutForm(BottomTaskbarForm bar)
            {
                _bar = bar;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);
                _timer.Tick += (_, _) => Step();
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
                IsOpen = true;
                if (!Visible)
                {
                    _shown = 0;
                    _height = 0;
                    _cells.Clear();
                }
                Reload();
                if (!Visible)
                {
                    RenderNow(); // place it before it appears
                    Show();
                    RenderNow();
                }
                _lastTicks = 0;
                _timer.Start();
                SetHighResolution(true);
            }

            public void FadeOut() => IsOpen = false; // Step finishes the fade, then hides it

            public void Reload()
            {
                _reloadMs = Environment.TickCount64;
                _icons = _bar.HiddenTrayIcons();
                for (int i = 0; i < _icons.Count; ++i)
                {
                    if (_cells.ContainsKey(_icons[i].Key)) continue;
                    Rectangle at = CellRect(i);
                    // Newcomers grow in; on opening everything is simply there.
                    _cells[_icons[i].Key] = new CellState { X = at.X, Y = at.Y, Scale = _shown > 0 ? 0 : 1 };
                }
                if (_height <= 0) _height = TargetHeight;
                _dirty = true;
            }

            private int TargetHeight => Pad * 2 + Math.Max(1, (_icons.Count + Columns - 1) / Columns) * Cell + Footer;

            private static Rectangle CellRect(int i)
                => new(Pad + i % Columns * Cell, Pad + i / Columns * Cell, Cell, Cell);

            private int IconAt(Point p)
            {
                for (int i = 0; i < _icons.Count; ++i)
                    if (CellRect(i).Contains(p)) return i;
                return -1;
            }

            private void Step()
            {
                if (!Visible) { _timer.Stop(); return; }
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                float dt = _lastTicks > 0 ? Math.Clamp((float)(now - _lastTicks) / System.Diagnostics.Stopwatch.Frequency, 0.001f, 0.05f) : 0.012f;
                _lastTicks = now;

                // A window that never takes focus is not told about clicks elsewhere, so look for them.
                bool pressed = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
                if (IsOpen && pressed && _bar._trayPress == null && !Bounds.Contains(Cursor.Position) &&
                    !_bar.ChevronOnScreen.Contains(Cursor.Position))
                {
                    FadeOut();
                    _bar.RenderNow();
                }
                if (IsOpen && !_bar._trayDragging && Environment.TickCount64 - _reloadMs > 600)
                    Reload(); // icons come, go and change

                float shown = Math.Clamp(_shown + (IsOpen ? dt / 0.18f : -dt / 0.12f), 0.0f, 1.0f);
                bool moving = shown != _shown;
                _shown = shown;
                if (!IsOpen && _shown <= 0) { Hide(); return; }

                float ease = 1.0f - MathF.Exp(-dt * 18.0f);
                float Toward(float value, float target)
                {
                    if (MathF.Abs(target - value) < 0.01f) { moving |= value != target; return target; }
                    moving = true;
                    return value + (target - value) * ease;
                }

                _height = Toward(_height, TargetHeight);
                for (int i = 0; i < _icons.Count; ++i)
                {
                    CellState cell = _cells[_icons[i].Key];
                    Rectangle at = CellRect(i);
                    bool dragged = _bar._trayDragging && _bar._trayPress.Key == _icons[i].Key;
                    cell.X = Toward(cell.X, at.X);
                    cell.Y = Toward(cell.Y, at.Y);
                    cell.Glow = Toward(cell.Glow, i == _hover && !dragged ? 1.0f : 0.0f);
                    cell.Scale = Toward(cell.Scale, dragged ? 0.55f : 1.0f);
                }
                if (moving || _dirty) RenderNow();
            }

            private void RenderNow()
            {
                if (IsDisposed) return;
                _dirty = false;
                float ease = 1.0f - MathF.Pow(1.0f - _shown, 3.0f);
                int w = Pad * 2 + Columns * Cell, h = (int)MathF.Round(_height);
                Rectangle mon = Screen.FromPoint(new Point(_centerX, _bottom)).Bounds;
                Bounds = new Rectangle(Math.Clamp(_centerX - w / 2, mon.Left + 8, mon.Right - w - 8),
                    _bottom - h + (int)MathF.Round((1.0f - ease) * Rise), w, h);
                if (!IsHandleCreated || !_renderer.BeginLayeredFrame(w, h, 1.0f)) return;

                var box = new RectangleF(1, 1, w - 2, h - 2);
                _renderer.FillRoundedRect(box, 14, Color.FromArgb(242, 16, 16, 18));
                _renderer.DrawRoundedRect(box, 14, Color.FromArgb(56, 255, 255, 255), 1.0f);

                foreach (TrayIcon icon in _icons)
                {
                    CellState cell = _cells[icon.Key];
                    if (cell.Glow > 0.01f)
                        _renderer.FillRoundedRect(new RectangleF(cell.X, cell.Y, Cell, Cell), 9, Color.FromArgb((int)(34 * cell.Glow), 255, 255, 255));
                    float side = 20.0f * cell.Scale * (1.0f + 0.14f * cell.Glow);
                    TrayIcons.Draw(_renderer.G, icon, new RectangleF(cell.X + (Cell - side) * 0.5f, cell.Y + (Cell - side) * 0.5f, side, side));
                }

                string hint = _hover >= 0 && _hover < _icons.Count ? _icons[_hover].Tip.Split('\n')[0].Trim()
                    : _icons.Count == 0 ? "No hidden icons" : "Drag icons to the taskbar";
                _renderer.DrawTextStr(hint, new RectangleF(Pad, h - Pad - Footer + 2, w - Pad * 2, Footer - 2),
                    8.6f, false, Color.FromArgb(255, 150, 150, 158), hAlign: StringAlignment.Center);
                _renderer.EndLayeredFrame(Handle, Location, (byte)Math.Clamp((int)(255 * ease), 0, 255));
            }

            private void SetHighResolution(bool wanted)
            {
                if (wanted == _highRes) return;
                _highRes = wanted;
                if (wanted) Win32Layered.BeginHighResolutionTimer();
                else Win32Layered.EndHighResolutionTimer();
            }

            protected override void OnVisibleChanged(EventArgs e)
            {
                base.OnVisibleChanged(e);
                if (Visible) return;
                IsOpen = false;
                _timer.Stop();
                SetHighResolution(false);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                int i = IconAt(e.Location);
                if (IsOpen && i >= 0) _bar.TrayDown(_icons[i], e.Clicks > 1);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                _bar.TrayMove(this);
                int i = IconAt(e.Location);
                if (i == _hover) return;
                _hover = i;
                _dirty = true;
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hover = -1;
                _dirty = true;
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
                    SetHighResolution(false);
                    _timer.Dispose();
                    _renderer.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
