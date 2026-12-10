using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // "Send to your phone" QR transfer popover card positioned beside the island.
    // Displays a white-backed QR code framed by 4 white corner brackets,
    // shelf & clipboard transfer instructions, and a full-width white Done pill.
    // ========================================================================
    public enum PhoneQrMode
    {
        SendFiles = 0,
        PairPc = 1
    }

    public sealed class PhoneTransferQrWindow : Form
    {
        private static PhoneTransferQrWindow _active;

        private const float BaseW = 330.0f;
        private const float BaseH = 498.0f;

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private float _uiScale = 1.0f;
        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;
        private string _lastHoverId = "";
        private PhoneQrMode _mode = PhoneQrMode.SendFiles;
        // 0 = Link PC / Send Files, 1 = Android App, 2 = iOS App (Wi-Fi PWA)
        private int _qrTab = 0;

        public static void ShowFor(
            GlobalAppState state, Rectangle? islandScreenRect = null,
            PhoneQrMode mode = PhoneQrMode.SendFiles, bool startOnAppDownload = false)
        {
            if (state == null) return;
            try
            {
                if (_active != null && !_active.IsDisposed)
                {
                    _active._mode = mode;
                    _active._qrTab = startOnAppDownload ? 1 : 0;
                    _active.Text = mode == PhoneQrMode.PairPc ? "Link phone to this PC" : "Send to your phone";
                    _active.PositionNear(islandScreenRect);
                    if (!_active.Visible) _active.Show();
                    _active.Activate();
                    _active.RenderNow();
                    return;
                }
                _active = new PhoneTransferQrWindow(state)
                {
                    _mode = mode,
                    _qrTab = startOnAppDownload ? 1 : 0
                };
                _active.Text = mode == PhoneQrMode.PairPc ? "Link phone to this PC" : "Send to your phone";
                _active.PositionNear(islandScreenRect);
                _active.Show();
                _active.Activate();
                _active.RenderNow();
            }
            catch { }
        }

        public static void HideActive()
        {
            try
            {
                if (_active != null && !_active.IsDisposed)
                {
                    _active.Hide();
                }
            }
            catch { }
        }

        private PhoneTransferQrWindow(GlobalAppState state)
        {
            _state = state;
            Text = "Send to your phone";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;

            float dpi = 1.0f;
            try
            {
                using var g = Graphics.FromHwnd(IntPtr.Zero);
                dpi = Math.Clamp(g.DpiX / 96.0f, 1.0f, 2.5f);
            }
            catch { }
            _uiScale = dpi;
            Size = new Size((int)MathF.Round(BaseW * _uiScale), (int)MathF.Round(BaseH * _uiScale));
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

        private void PositionNear(Rectangle? islandRect)
        {
            Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1366, 768);
            int x, y;
            if (islandRect.HasValue)
            {
                x = islandRect.Value.Right + 14;
                if (x + Width > work.Right - 12) x = islandRect.Value.Left - Width - 14;
                if (x < work.Left + 12) x = work.Left + (work.Width - Width) / 2;
                y = Math.Max(work.Top + 12, islandRect.Value.Top + 6);
            }
            else
            {
                x = work.Left + (work.Width - Width) / 2 + 230;
                if (x + Width > work.Right - 12) x = work.Right - Width - 18;
                y = work.Top + 18;
            }
            Location = new Point(x, y);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                ClosePopover();
                e.Handled = true;
            }
        }

        private void ClosePopover()
        {
            lock (_state.SyncRoot) _state.SendToPhoneQrActive = false;
            Hide();
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;
            lock (_state.SyncRoot)
            {
                if (!_renderer.BeginLayeredFrame(Width, Height, _uiScale)) return;
                _renderer.ClearHitRegions();

                float lw = Width / _uiScale;
                float lh = Height / _uiScale;
                ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
                bool light = theme.IsLight;

                Color bg = light ? Color.FromArgb(250, 246, 246, 244) : Color.FromArgb(250, 14, 14, 16);
                Color border = light ? Color.FromArgb(40, 12, 12, 14) : Color.FromArgb(42, 255, 255, 255);
                Color textPrimary = light ? Color.FromArgb(255, 16, 16, 18) : Color.FromArgb(255, 245, 245, 247);
                Color textMuted = light ? Color.FromArgb(255, 96, 96, 102) : Color.FromArgb(255, 148, 148, 154);

                var card = new RectangleF(0.5f, 0.5f, lw - 1.0f, lh - 1.0f);
                bool useGlass = _state.Settings.Theme == SurfaceTheme.LiquidGlass || _state.Settings.Theme == SurfaceTheme.CandyGlass || _state.Settings.Theme == SurfaceTheme.Acrylic;
                bool drewGlass = false;
                if (useGlass)
                {
                    using var gp = new GraphicsPath();
                    float d = 36.0f;
                    gp.AddArc(card.X, card.Y, d, d, 180, 90);
                    gp.AddArc(card.Right - d, card.Y, d, d, 270, 90);
                    gp.AddArc(card.Right - d, card.Bottom - d, d, d, 0, 90);
                    gp.AddArc(card.X, card.Bottom - d, d, d, 90, 90);
                    gp.CloseFigure();
                    Region prevC = _renderer.G.Clip;
                    _renderer.G.SetClip(gp, CombineMode.Replace);
                    // The glass shape has to use this card's own 18 DIP radius and no
                    // corner-concentrated specular: with the old auto radius every
                    // corner sat outside the lens shape and rendered as a dark smudge.
                    drewGlass = _renderer.RenderLiquidGlassBackdrop(Bounds, 0, 0, lw, lh,
                        _state.Settings.GlassBlurRadius, _state.Settings.Theme,
                        cornerRadiusPx: 18.0f * _uiScale, cornerSheen: 0.0f);
                    if (drewGlass)
                        _renderer.FillRoundedRect(card, 18.0f, Color.FromArgb(132, 12, 12, 16));
                    _renderer.G.Clip = prevC;
                }
                if (!drewGlass) _renderer.FillRoundedRect(card, 18.0f, bg);
                _renderer.DrawRoundedRect(card, 18.0f, border, 1.0f);

                // Header: distinct title for "Link phone to this PC" vs "Send files to your phone"
                bool isPairMode = _mode == PhoneQrMode.PairPc;
                string headerTitle = isPairMode ? "Link your phone to this PC" : "Send files to your phone";
                _renderer.DrawTextStr(headerTitle, new RectangleF(20, 16, lw - 64, 24), 12.2f, true, textPrimary);
                var closeCircle = new RectangleF(lw - 42, 14, 26, 26);
                bool closeHov = _renderer.IsHovered(closeCircle, _mouseX, _mouseY);
                _renderer.FillCircle(closeCircle.X + 13, closeCircle.Y + 13, 13.0f,
                    closeHov ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(24, 255, 255, 255));
                using (var pen = new Pen(textPrimary, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    float cx = closeCircle.X + 13, cy = closeCircle.Y + 13;
                    _renderer.G.DrawLine(pen, cx - 4, cy - 4, cx + 4, cy + 4);
                    _renderer.G.DrawLine(pen, cx + 4, cy - 4, cx - 4, cy + 4);
                }
                _renderer.AddHitRegion("qr-close", closeCircle, ClosePopover);

                // Mode toggle: [ Link PC / Send Files ] | [ Android App ] | [ iOS App ]
                var modeTrack = new RectangleF(20, 48, lw - 40, 28);
                _renderer.FillRoundedRect(modeTrack, 14.0f, light ? Color.FromArgb(20, 12, 12, 14) : Color.FromArgb(24, 255, 255, 255));
                float thirdW = (modeTrack.Width - 4.0f) / 3.0f;
                var primaryTab = new RectangleF(modeTrack.X + 2.0f, modeTrack.Y + 2.0f, thirdW, 24.0f);
                var androidTab = new RectangleF(primaryTab.Right, modeTrack.Y + 2.0f, thirdW, 24.0f);
                var iosTab = new RectangleF(androidTab.Right, modeTrack.Y + 2.0f, thirdW, 24.0f);
                Color activePill = light ? Color.FromArgb(255, 20, 20, 24) : Color.FromArgb(255, 242, 242, 246);
                Color activeInk = light ? Color.White : Color.FromArgb(255, 16, 16, 18);
                RectangleF activeTabRect = _qrTab == 1 ? androidTab : (_qrTab == 2 ? iosTab : primaryTab);
                _renderer.FillRoundedRect(activeTabRect, 12.0f, activePill);
                _renderer.DrawTextStr(isPairMode ? "Link PC" : "Send Files", primaryTab, 8.7f, _qrTab == 0, _qrTab == 0 ? activeInk : textMuted, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("Android App", androidTab, 8.7f, _qrTab == 1, _qrTab == 1 ? activeInk : textMuted, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("iOS App", iosTab, 8.7f, _qrTab == 2, _qrTab == 2 ? activeInk : textMuted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("qr-mode-files", primaryTab, () => { _qrTab = 0; RenderNow(); });
                _renderer.AddHitRegion("qr-mode-android", androidTab, () => { _qrTab = 1; RenderNow(); });
                _renderer.AddHitRegion("qr-mode-ios", iosTab, () => { _qrTab = 2; RenderNow(); });

                // White-backed QR card framed by 4 crisp corner brackets
                float qrCardSize = 180.0f;
                float qrCardX = (lw - qrCardSize) * 0.5f;
                float qrCardY = 90.0f;
                var qrCard = new RectangleF(qrCardX, qrCardY, qrCardSize, qrCardSize);
                _renderer.FillRoundedRect(qrCard, 16.0f, Color.White);

                string qrPayload;
                if (_qrTab == 1)
                {
                    qrPayload = LocalNetworkServers.AndroidAppDownloadUrl;
                }
                else if (_qrTab == 2)
                {
                    qrPayload = IosDeckWebApp.BuildIosUrl(_state);
                }
                else if (isPairMode)
                {
                    qrPayload = LocalNetworkServers.BuildDeckPairingQrPayload(_state);
                }
                else
                {
                    qrPayload = LocalNetworkServers.BuildShelfShareUrl(_state);
                }
                _renderer.DrawQrCode(qrPayload,
                    qrCard.X + 14, qrCard.Y + 14, qrCardSize - 28, Color.Black, Color.White);

                // 4 crisp corner brackets framing the QR card
                DrawCornerBrackets(new RectangleF(qrCard.X - 6, qrCard.Y - 6, qrCard.Width + 12, qrCard.Height + 12), 16.0f,
                    light ? Color.FromArgb(255, 24, 24, 28) : Color.White);

                // Bold headline + helper copy
                float ty = qrCard.Bottom + 16.0f;
                if (_qrTab == 2)
                {
                    _renderer.DrawTextStr("Scan with your iPhone Camera to launch OpenPixel over Wi-Fi.",
                        new RectangleF(20, ty, lw - 40, 36), 11.0f, true, textPrimary, noWrap: false);
                    ty += 38.0f;
                    int iosPort = _state.Settings.PcDeckPort > 0 ? _state.Settings.PcDeckPort : 47824;
                    string ipShow = string.IsNullOrWhiteSpace(_state.LocalPrivateIp) ? "127.0.0.1" : _state.LocalPrivateIp;
                    _renderer.DrawTextStr($"http://{ipShow}:{iosPort}/ios", new RectangleF(20, ty, lw - 40, 18), 9.0f, true, theme.Accent, mono: true);
                    ty += 22.0f;
                    _renderer.DrawTextStr("In Safari, tap Share -> Add to Home Screen to install it as an app. Same Wi-Fi required.",
                        new RectangleF(20, ty, lw - 40, 38), 9.0f, false, textMuted, noWrap: false);

                    var previewRect = new RectangleF(20, lh - 92, lw - 40, 32);
                    bool prevHov = _renderer.IsHovered(previewRect, _mouseX, _mouseY);
                    _renderer.FillRoundedRect(previewRect, 16.0f,
                        light ? Color.FromArgb(prevHov ? 36 : 22, 12, 12, 14) : Color.FromArgb(prevHov ? 46 : 28, 255, 255, 255));
                    _renderer.DrawTextStr("Preview iOS App in PC Browser", previewRect, 9.8f, true, textPrimary, hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion("qr-preview-ios", previewRect, () =>
                    {
                        try
                        {
                            int p = _state.Settings.PcDeckPort > 0 ? _state.Settings.PcDeckPort : 47824;
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"http://127.0.0.1:{p}/ios")
                            {
                                UseShellExecute = true
                            });
                        }
                        catch { }
                    });
                }
                else if (isPairMode && _qrTab == 0)
                {
                    _renderer.DrawTextStr("Scan in OpenPixel Deck to link your phone to this Windows PC.",
                        new RectangleF(20, ty, lw - 40, 36), 11.2f, true, textPrimary, noWrap: false);
                    ty += 40.0f;
                    string pCode = string.IsNullOrWhiteSpace(_state.ActivePairingCode) ? "------" : _state.ActivePairingCode;
                    _renderer.DrawTextStr($"Pairing code:  {pCode}", new RectangleF(20, ty, lw - 40, 22), 12.0f, true, theme.Accent, mono: true);
                    ty += 24.0f;
                    _renderer.DrawTextStr($"PC endpoint: {_state.LocalPrivateIp}:{_state.Settings.PcDeckTlsPort}",
                        new RectangleF(20, ty, lw - 40, 18), 9.0f, false, textMuted, mono: true);
                    ty += 22.0f;
                    _renderer.DrawTextStr("Keep both devices on the same Wi-Fi network. Once paired, your phone stays linked automatically.",
                        new RectangleF(20, ty, lw - 40, 34), 9.0f, false, textMuted, noWrap: false);

                    var refreshRect = new RectangleF(20, lh - 92, lw - 40, 32);
                    bool refHov = _renderer.IsHovered(refreshRect, _mouseX, _mouseY);
                    _renderer.FillRoundedRect(refreshRect, 16.0f,
                        light ? Color.FromArgb(refHov ? 36 : 22, 12, 12, 14) : Color.FromArgb(refHov ? 46 : 28, 255, 255, 255));
                    _renderer.DrawTextStr("Generate new pairing code", refreshRect, 10.0f, true, textPrimary, hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion("qr-refresh-code", refreshRect, () =>
                    {
                        LocalNetworkServers.GenerateTwoMinutePairingCode(_state);
                        RenderNow();
                    });
                }
                else
                {
                    string shelfUrl = LocalNetworkServers.BuildShelfShareUrl(_state);
                    bool showAndroid = _qrTab == 1;
                    string headline = showAndroid
                        ? "Scan with your phone's camera to install the OpenPixel Android app."
                        : "Scan with your phone's camera to download PC files (no app needed).";
                    _renderer.DrawTextStr(headline, new RectangleF(20, ty, lw - 40, 36), 11.2f, true, textPrimary, noWrap: false);
                    ty += 38.0f;

                    if (!showAndroid)
                    {
                        _renderer.DrawTextStr(shelfUrl, new RectangleF(20, ty, lw - 40, 16), 8.6f, false, textMuted, mono: true);
                        ty += 20.0f;
                    }

                    string shelfLine = _state.ShelfFiles.Count == 0
                        ? "No files selected yet. Pick files below or drop them on the island."
                        : $"{_state.ShelfFiles.Count} file{(_state.ShelfFiles.Count == 1 ? "" : "s")} ready on this PC for your phone to download.";
                    _renderer.DrawTextStr(shelfLine, new RectangleF(20, ty, lw - 40, 30), 9.2f, false, textMuted, noWrap: false);
                    ty += 32.0f;

                    string clipToggle = _state.SendToPhoneIncludeClipboard
                        ? "Copied text is shared on the phone page too. Turn off"
                        : "Copied text sharing is off. Turn on";
                    var clipToggleRect = new RectangleF(20, ty, lw - 40, 26);
                    _renderer.DrawTextStr(clipToggle, clipToggleRect, 9.0f, true, textPrimary, noWrap: false);
                    _renderer.AddHitRegion("qr-clip-toggle", clipToggleRect, () =>
                    {
                        _state.SendToPhoneIncludeClipboard = !_state.SendToPhoneIncludeClipboard;
                        RenderNow();
                    });

                    // "+ Pick files from PC" button above Done
                    var pickRect = new RectangleF(20, lh - 92, lw - 40, 32);
                    bool pickHov = _renderer.IsHovered(pickRect, _mouseX, _mouseY);
                    _renderer.FillRoundedRect(pickRect, 16.0f,
                        light ? Color.FromArgb(pickHov ? 36 : 22, 12, 12, 14) : Color.FromArgb(pickHov ? 46 : 28, 255, 255, 255));
                    _renderer.DrawTextStr("+ Pick files from PC", pickRect, 10.0f, true, textPrimary, hAlign: StringAlignment.Center);
                    _renderer.AddHitRegion("qr-pick-files", pickRect, PickFilesFromPc);
                }

                // Full-width white pill "Done" button at bottom
                var doneRect = new RectangleF(20, lh - 50, lw - 40, 34);
                bool doneHov = _renderer.IsHovered(doneRect, _mouseX, _mouseY);
                _renderer.FillRoundedRect(doneRect, 17.0f, doneHov ? Color.White : Color.FromArgb(255, 237, 237, 237));
                _renderer.DrawTextStr("Done", doneRect, 10.6f, true, Color.FromArgb(255, 16, 16, 18), hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("qr-done", doneRect, ClosePopover);

                _lastHoverId = _renderer.HoverId(_mouseX, _mouseY);
                _renderer.EndLayeredFrame(Handle, Location, 252);
            }
        }

        private void PickFilesFromPc()
        {
            try
            {
                using var dlg = new OpenFileDialog
                {
                    Title = "Pick files to share via QR code",
                    Multiselect = true,
                    CheckFileExists = true
                };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                lock (_state.SyncRoot)
                {
                    foreach (string fullPath in dlg.FileNames)
                    {
                        if (string.IsNullOrWhiteSpace(fullPath) || !System.IO.File.Exists(fullPath)) continue;
                        if (_state.ShelfFiles.Exists(f => string.Equals(f.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        string ext = System.IO.Path.GetExtension(fullPath).ToLowerInvariant();
                        long size = 0;
                        try { size = new System.IO.FileInfo(fullPath).Length; } catch { }
                        _state.ShelfFiles.Insert(0, new ShelfFileItem
                        {
                            FullPath = fullPath,
                            DisplayName = System.IO.Path.GetFileName(fullPath),
                            Extension = ext,
                            FileSize = size,
                            IsImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp"
                        });
                        if (_state.ShelfFiles.Count > 12) _state.ShelfFiles.RemoveAt(_state.ShelfFiles.Count - 1);
                    }
                }
                ConfigManager.FlushPersistentCollectionsIfChanged(_state);
                RenderNow();
            }
            catch { }
        }

        private void DrawCornerBrackets(RectangleF r, float len, Color color)
        {
            using var pen = new Pen(color, 2.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            Graphics g = _renderer.G;
            // Top-left
            g.DrawLine(pen, r.Left, r.Top + len, r.Left, r.Top);
            g.DrawLine(pen, r.Left, r.Top, r.Left + len, r.Top);
            // Top-right
            g.DrawLine(pen, r.Right - len, r.Top, r.Right, r.Top);
            g.DrawLine(pen, r.Right, r.Top, r.Right, r.Top + len);
            // Bottom-left
            g.DrawLine(pen, r.Left, r.Bottom - len, r.Left, r.Bottom);
            g.DrawLine(pen, r.Left, r.Bottom, r.Left + len, r.Bottom);
            // Bottom-right
            g.DrawLine(pen, r.Right - len, r.Bottom, r.Right, r.Bottom);
            g.DrawLine(pen, r.Right, r.Bottom, r.Right, r.Bottom - len);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _mouseX = e.X / _uiScale;
            _mouseY = e.Y / _uiScale;
            if (_renderer.DispatchClick(_mouseX, _mouseY)) RenderNow();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X / _uiScale;
            _mouseY = e.Y / _uiScale;
            // Hover is the only pointer-driven state on this card, so a move only
            // needs a frame when it enters or leaves a control - not on every
            // WM_MOUSEMOVE, each of which used to re-blur the whole glass card.
            if (_renderer.HoverId(_mouseX, _mouseY) != _lastHoverId) RenderNow();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_lastHoverId.Length == 0) return;
            _mouseX = -1000.0f;
            _mouseY = -1000.0f;
            RenderNow();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _renderer.Dispose();
            base.Dispose(disposing);
        }
    }
}
