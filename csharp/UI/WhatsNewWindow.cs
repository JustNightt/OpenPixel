using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    /// <summary>
    /// Theme-matched "What's New" window shown automatically whenever OpenPixel updates
    /// to a new version. Displays the version badge at the top and the latest release notes.
    /// </summary>
    public sealed class WhatsNewWindow : Form
    {
        private static WhatsNewWindow _instance;
        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly string _version;
        private readonly List<(string Heading, string Body)> _items = new();
        private float _scrollY = 0.0f;
        private float _contentHeight = 0.0f;
        private int _hoverX = -999;
        private int _hoverY = -999;
        private bool _dragging = false;
        private Point _dragStartScreen;
        private Point _dragStartForm;

        public static readonly string DefaultReleaseNotes =
            "Auto Verification Code (OTP) Popup: Android companion automatically detects SMS and all-email verification codes and displays an expanded notch popup with a one-click Copy button.\n" +
            "Native Volume & Brightness OSD Replacement: Suppresses the Windows 11 volume/brightness popup when 'Volume in the island' is enabled, with laptop brightness key support and automatic restore on exit.\n" +
            "Windows 11 System Tray & Grouped Taskbar: Real system tray icons with tooltips and click forwarding, grouped app windows under a single taskbar button with window cycling, and smooth hover magnification.\n" +
            "Smart Taskbar Auto-Hide & Clean Filtering: Auto-hides when tiled/snapped windows cover the screen and hides cloaked background system windows.\n" +
            "Stability & Performance: Fixed Custom Date widget position drift on reboot, eliminated Bluetooth switch-off freeze/deadlock, and moved monitor brightness writes to a non-blocking background worker.\n" +
            "Visual & Input Polish: Redrawn crisp Wi-Fi, volume, and battery icons, fixed Terminal/AI input caret tracking, and improved Music tab seek bar spacing.";

        public static void ShowFor(GlobalAppState state, string notesOverride = null)
        {
            if (state == null) return;
            try
            {
                if (_instance != null && !_instance.IsDisposed)
                {
                    _instance.Show();
                    _instance.Activate();
                    _instance.RenderNow();
                    return;
                }
                string rawNotes = !string.IsNullOrWhiteSpace(notesOverride)
                    ? notesOverride
                    : (!string.IsNullOrWhiteSpace(state.Settings.PendingUpdateNotes)
                        ? state.Settings.PendingUpdateNotes
                        : DefaultReleaseNotes);
                var form = new WhatsNewWindow(state, AppVersion.Value, rawNotes);
                _instance = form;
                form.Show();
                form.Activate();
                form.RenderNow();
            }
            catch { }
        }

        private WhatsNewWindow(GlobalAppState state, string version, string rawNotes)
        {
            _state = state;
            _version = string.IsNullOrWhiteSpace(version) ? AppVersion.Value : version.Trim();
            ParseNotes(rawNotes);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = true;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = $"What's New in OpenPixel v{_version}";
            Icon = BrandLogo.WindowIcon();
            KeyPreview = true;

            int w = 520;
            int h = 476;
            Screen scr = Screen.FromPoint(Cursor.Position);
            Rectangle wa = scr?.WorkingArea ?? Screen.PrimaryScreen.WorkingArea;
            Bounds = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2, w, h);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                return cp;
            }
        }

        private void ParseNotes(string raw)
        {
            _items.Clear();
            string source = string.IsNullOrWhiteSpace(raw) ? DefaultReleaseNotes : raw;
            string[] lines = source.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                // Skip markdown headers that just repeat the version title
                if (line.StartsWith("##", StringComparison.Ordinal) || line.StartsWith("# ", StringComparison.Ordinal))
                    continue;
                // Strip leading markdown bullet characters
                if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal) || line.StartsWith("• ", StringComparison.Ordinal))
                    line = line.Substring(2).Trim();
                line = line.Replace("**", "");
                if (line.Length == 0) continue;

                int colon = line.IndexOf(':');
                if (colon > 2 && colon < 42)
                {
                    _items.Add((line.Substring(0, colon).Trim(), line.Substring(colon + 1).Trim()));
                }
                else
                {
                    _items.Add(("", line));
                }
            }
            if (_items.Count == 0)
            {
                _items.Add(("Updated", $"OpenPixel v{_version} is installed and ready."));
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RenderNow();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Enter)
            {
                Close();
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            float viewH = Height - 168.0f;
            float maxScroll = Math.Max(0.0f, _contentHeight - viewH);
            _scrollY = Math.Clamp(_scrollY - e.Delta * 0.45f, 0.0f, maxScroll);
            RenderNow();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_renderer.DispatchClick(e.X, e.Y))
            {
                RenderNow();
                return;
            }
            if (e.Y <= 84)
            {
                _dragging = true;
                _dragStartScreen = Cursor.Position;
                _dragStartForm = Location;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _hoverX = e.X;
            _hoverY = e.Y;
            if (_dragging && (Control.MouseButtons & MouseButtons.Left) != 0)
            {
                Point cur = Cursor.Position;
                Location = new Point(_dragStartForm.X + (cur.X - _dragStartScreen.X), _dragStartForm.Y + (cur.Y - _dragStartScreen.Y));
            }
            RenderNow();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                RenderNow();
            }
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            _renderer.ClearHitRegions();

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            var box = new RectangleF(4, 4, Width - 8, Height - 8);
            float radius = 22.0f;

            bool isGlass = _state.Settings.Theme == SurfaceTheme.LiquidGlass || _state.Settings.Theme == SurfaceTheme.CandyGlass;
            if (isGlass)
            {
                Color tint = _state.Settings.Theme == SurfaceTheme.CandyGlass
                    ? Color.FromArgb(186, 36, 18, 36)
                    : Color.FromArgb(196, 16, 17, 22);
                bool drew = _renderer.RenderBlurBackdrop(Bounds, box.X, box.Y, box.Width, box.Height,
                    Math.Max(18.0f, _state.Settings.GlassBlurRadius), tint);
                if (!drew) _renderer.FillRoundedRect(box, radius, theme.Fill);
            }
            else
            {
                _renderer.FillRoundedRect(box, radius, theme.Fill);
            }

            Color borderCol = theme.IsLight
                ? Color.FromArgb(36, 18, 18, 22)
                : Color.FromArgb(44, 255, 255, 255);
            _renderer.DrawRoundedRect(box, radius, borderCol, 1.2f);

            // Header: Logo + "What's New" + Version badge + Close button
            BrandLogo.Draw(_renderer.G, new RectangleF(24, 22, 32, 32));
            _renderer.DrawTextStr("What's New", new RectangleF(64, 20, 220, 26), 16.5f, true, theme.TextPrimary);

            string verText = "v" + _version.TrimStart('v', 'V');
            var verBadge = new RectangleF(64, 47, 74, 20);
            _renderer.FillRoundedRect(verBadge, 10.0f, Color.FromArgb(38, theme.Accent.R, theme.Accent.G, theme.Accent.B));
            _renderer.DrawRoundedRect(verBadge, 10.0f, Color.FromArgb(110, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.0f);
            _renderer.DrawTextStr(verText, verBadge, 9.6f, true, theme.Accent, mono: true, hAlign: StringAlignment.Center);

            var closeRect = new RectangleF(Width - 46, 22, 26, 26);
            bool closeHov = closeRect.Contains(_hoverX, _hoverY);
            _renderer.FillRoundedRect(closeRect, 13.0f,
                Color.FromArgb(closeHov ? 44 : 20, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
            _renderer.DrawLucideIcon("x", closeRect.X + 13, closeRect.Y + 13, 13.0f, theme.TextPrimary, 1.8f);
            _renderer.AddHitRegion("wn-close", closeRect, () => Close());

            // Divider
            _renderer.DrawLine(24, 80, Width - 24, 80, borderCol, 1.0f);

            // Scrollable What's Changed list
            var listViewport = new RectangleF(20, 90, Width - 40, Height - 168);
            Color cardFill = theme.IsLight
                ? Color.FromArgb(14, 16, 16, 20)
                : Color.FromArgb(16, 255, 255, 255);
            _renderer.FillRoundedRect(listViewport, 14.0f, cardFill);
            _renderer.DrawRoundedRect(listViewport, 14.0f, borderCol, 1.0f);

            Region prevClip = _renderer.G.Clip;
            _renderer.G.SetClip(RectangleF.Inflate(listViewport, -2, -2), CombineMode.Intersect);

            float y = listViewport.Y + 14.0f - _scrollY;
            float itemW = listViewport.Width - 36.0f;
            float totalH = 14.0f;
            foreach (var (heading, body) in _items)
            {
                _renderer.FillCircle(listViewport.X + 16.0f, y + 8.0f, 3.2f, theme.Accent);
                float rowH = 0.0f;
                if (!string.IsNullOrEmpty(heading))
                {
                    _renderer.DrawTextStr(heading, new RectangleF(listViewport.X + 28.0f, y, itemW, 18.0f),
                        11.2f, true, theme.TextPrimary);
                    rowH += 18.0f;
                    float bodyH = EstimateWrappedHeight(body, itemW, 10.0f);
                    _renderer.DrawTextStr(body, new RectangleF(listViewport.X + 28.0f, y + 18.0f, itemW, bodyH + 4.0f),
                        10.0f, false, theme.TextMuted, noWrap: false);
                    rowH += bodyH + 10.0f;
                }
                else
                {
                    float bodyH = EstimateWrappedHeight(body, itemW, 10.4f);
                    _renderer.DrawTextStr(body, new RectangleF(listViewport.X + 28.0f, y, itemW, bodyH + 4.0f),
                        10.4f, false, theme.TextPrimary, noWrap: false);
                    rowH += bodyH + 10.0f;
                }
                y += rowH;
                totalH += rowH;
            }
            _contentHeight = totalH + 10.0f;
            _renderer.G.Clip = prevClip;

            // Footer: "Got it" primary button
            var okBtn = new RectangleF(Width - 134, Height - 58, 110, 34);
            bool okHov = okBtn.Contains(_hoverX, _hoverY);
            Color okFill = Color.FromArgb(okHov ? 255 : 232, theme.Accent.R, theme.Accent.G, theme.Accent.B);
            _renderer.FillRoundedRect(okBtn, 17.0f, okFill);
            _renderer.DrawTextStr("Got it", okBtn, 11.4f, true, ThemeSpec.AdaptiveInkForBackground(theme.Accent), hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("wn-ok", okBtn, () => Close());

            _renderer.DrawTextStr("Updated automatically · OpenPixel", new RectangleF(24, Height - 52, Width - 170, 22),
                9.8f, false, theme.TextMuted);

            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        private static float EstimateWrappedHeight(string text, float maxWidth, float fontDip)
        {
            if (string.IsNullOrWhiteSpace(text)) return 16.0f;
            float charsPerLine = Math.Max(22.0f, maxWidth / (fontDip * 0.56f));
            int lines = Math.Max(1, (int)Math.Ceiling(text.Length / charsPerLine));
            return lines * (fontDip * 1.48f) + 4.0f;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _renderer.Dispose();
                if (_instance == this) _instance = null;
            }
            base.Dispose(disposing);
        }
    }
}
