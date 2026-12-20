using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // Custom borderless dark Liquid Glass dialogs matching OpenPixel's native
    // aesthetic — zero standard Windows XP-style titlebars, borders, or buttons.
    // ========================================================================
    internal static class GlassModalDialogs
    {
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        private static Form _addSiteForm;
        private static Form _discordForm;

        private static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            float d = Math.Max(2f, Math.Min(rad * 2f, Math.Min(r.Width, r.Height)));
            var gp = new GraphicsPath();
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private static Form CreateGlassShell(string titleText, int width, int height)
        {
            var f = new Form
            {
                Text = titleText,
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.CenterScreen,
                Size = new Size(width, height),
                BackColor = Color.FromArgb(255, 13, 14, 19),
                ForeColor = Color.FromArgb(255, 244, 245, 250),
                TopMost = true,
                ShowInTaskbar = false,
                Font = new Font("Segoe UI", 9.6f)
            };

            f.HandleCreated += (_, _) =>
            {
                try
                {
                    int pref = 2; // DWMWCP_ROUND
                    DwmSetWindowAttribute(f.Handle, 33, ref pref, sizeof(int));
                    int dark = 1;
                    DwmSetWindowAttribute(f.Handle, 20, ref dark, sizeof(int));
                }
                catch { }
                IntPtr hrgn = CreateRoundRectRgn(0, 0, f.Width + 1, f.Height + 1, 22, 22);
                if (hrgn != IntPtr.Zero)
                {
                    try { f.Region = Region.FromHrgn(hrgn); } catch { }
                    finally { DeleteObject(hrgn); }
                }
            };

            f.Paint += (_, pe) =>
            {
                var g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var full = new RectangleF(0.5f, 0.5f, f.Width - 1.5f, f.Height - 1.5f);
                using (var gp = RoundRect(full, 20f))
                {
                    using var sheen = new LinearGradientBrush(
                        new RectangleF(0, 0, f.Width, 90f),
                        Color.FromArgb(26, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255), 90f);
                    g.FillPath(sheen, gp);
                    using var rim = new Pen(Color.FromArgb(52, 255, 255, 255), 1.0f);
                    g.DrawPath(rim, gp);
                }
                // Subtle centered top grab pill
                using var gripPath = RoundRect(new RectangleF((f.Width - 38f) * 0.5f, 8f, 38f, 3.5f), 2f);
                using var gripBrush = new SolidBrush(Color.FromArgb(60, 255, 255, 255));
                g.FillPath(gripBrush, gripPath);
            };

            void Drag(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                ReleaseCapture();
                SendMessage(f.Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
            }
            f.MouseDown += Drag;

            // Crisp custom close "X" button
            var closeX = MakeIconClose(f);
            closeX.Location = new Point(width - 38, 12);
            f.Controls.Add(closeX);

            return f;
        }

        private static Control MakeIconClose(Form owner)
        {
            bool hov = false;
            var p = new Panel { Size = new Size(26, 26), BackColor = Color.Transparent, Cursor = Cursors.Hand };
            p.MouseEnter += (_, _) => { hov = true; p.Invalidate(); };
            p.MouseLeave += (_, _) => { hov = false; p.Invalidate(); };
            p.Click += (_, _) => owner.Close();
            p.Paint += (_, pe) =>
            {
                var g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (hov)
                {
                    using var gp = RoundRect(new RectangleF(0, 0, 25, 25), 8f);
                    using var bg = new SolidBrush(Color.FromArgb(65, 255, 69, 58));
                    g.FillPath(bg, gp);
                }
                using var pen = new Pen(hov ? Color.FromArgb(255, 255, 130, 122) : Color.FromArgb(180, 220, 224, 234), 1.6f)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(pen, 8.5f, 8.5f, 17.5f, 17.5f);
                g.DrawLine(pen, 17.5f, 8.5f, 8.5f, 17.5f);
            };
            return p;
        }

        private static Panel MakePillInput(int left, int top, int width, string value, string placeholder, bool password, out TextBox tb)
        {
            bool focused = false;
            var wrap = new Panel
            {
                Location = new Point(left, top),
                Size = new Size(width, 36),
                BackColor = Color.Transparent,
                Padding = new Padding(12, 8, 12, 6)
            };
            var inner = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(255, 24, 26, 35),
                ForeColor = Color.White,
                Text = value ?? "",
                PlaceholderText = placeholder ?? "",
                UseSystemPasswordChar = password,
                Font = new Font("Segoe UI", 9.8f)
            };
            inner.GotFocus += (_, _) => { focused = true; wrap.Invalidate(); };
            inner.LostFocus += (_, _) => { focused = false; wrap.Invalidate(); };
            wrap.Paint += (_, pe) =>
            {
                var g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new RectangleF(0.5f, 0.5f, wrap.Width - 1.5f, wrap.Height - 1.5f);
                using var gp = RoundRect(r, 11f);
                using var br = new SolidBrush(Color.FromArgb(255, 24, 26, 35));
                using var pen = new Pen(focused ? Color.FromArgb(215, 88, 166, 255) : Color.FromArgb(42, 255, 255, 255), focused ? 1.4f : 1.0f);
                g.FillPath(br, gp);
                g.DrawPath(pen, gp);
            };
            wrap.Controls.Add(inner);
            tb = inner;
            return wrap;
        }

        private static Panel MakePillButton(string text, int left, int top, int width, int height, Color bg, Color fg, bool bold, Action onClick)
        {
            bool hov = false;
            var p = new Panel { Location = new Point(left, top), Size = new Size(width, height), BackColor = Color.Transparent, Cursor = Cursors.Hand };
            p.MouseEnter += (_, _) => { hov = true; p.Invalidate(); };
            p.MouseLeave += (_, _) => { hov = false; p.Invalidate(); };
            p.Click += (_, _) => onClick();
            p.Paint += (_, pe) =>
            {
                var g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new RectangleF(0.5f, 0.5f, p.Width - 1.5f, p.Height - 1.5f);
                using var gp = RoundRect(r, height * 0.5f);
                int boost = hov ? 24 : 0;
                Color fill = Color.FromArgb(bg.A, Math.Min(255, bg.R + boost), Math.Min(255, bg.G + boost), Math.Min(255, bg.B + boost));
                using (var br = new SolidBrush(fill)) g.FillPath(br, gp);
                using (var pen = new Pen(Color.FromArgb(hov ? 90 : 38, 255, 255, 255), 1.0f)) g.DrawPath(pen, gp);
                using var fnt = new Font("Segoe UI", 9.6f, bold ? FontStyle.Bold : FontStyle.Regular);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using var tb = new SolidBrush(fg);
                g.DrawString(text, fnt, tb, r, sf);
            };
            return p;
        }

        private static Panel MakeStepCard(int left, int top, int width, int height)
        {
            var card = new Panel { Location = new Point(left, top), Size = new Size(width, height), BackColor = Color.Transparent };
            card.Paint += (_, pe) =>
            {
                var g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new RectangleF(0.5f, 0.5f, card.Width - 1.5f, card.Height - 1.5f);
                using var gp = RoundRect(r, 14f);
                using var br = new SolidBrush(Color.FromArgb(255, 20, 22, 30));
                using var pen = new Pen(Color.FromArgb(30, 255, 255, 255), 1.0f);
                g.FillPath(br, gp);
                g.DrawPath(pen, gp);
            };
            return card;
        }

        public static void ShowAddSite(GlobalAppState state)
        {
            if (state == null) return;
            if (_addSiteForm != null && !_addSiteForm.IsDisposed)
            {
                try { _addSiteForm.BringToFront(); _addSiteForm.Activate(); } catch { }
                return;
            }

            var dlg = CreateGlassShell("Add a site", 430, 312);
            _addSiteForm = dlg;

            var title = new Label
            {
                Text = "Add a site",
                Font = new Font("Segoe UI", 14.5f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                Location = new Point(24, 24),
                Size = new Size(340, 28)
            };
            var sub = new Label
            {
                Text = "Paste any website URL. Its favicon and brand color load automatically.",
                ForeColor = Color.FromArgb(156, 162, 178),
                BackColor = Color.Transparent,
                Location = new Point(24, 53),
                Size = new Size(382, 20)
            };

            var urlLbl = new Label { Text = "Website URL", ForeColor = Color.FromArgb(190, 196, 210), BackColor = Color.Transparent, Location = new Point(24, 86), Size = new Size(200, 18) };
            var urlWrap = MakePillInput(24, 106, 382, "", "https://github.com", false, out var urlBox);

            var nameLbl = new Label { Text = "Display name (optional)", ForeColor = Color.FromArgb(190, 196, 210), BackColor = Color.Transparent, Location = new Point(24, 152), Size = new Size(260, 18) };
            var nameWrap = MakePillInput(24, 172, 382, "", "GitHub", false, out var nameBox);

            var errLbl = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(255, 118, 108),
                BackColor = Color.Transparent,
                Location = new Point(24, 214),
                Size = new Size(382, 24)
            };

            void Submit()
            {
                string raw = (urlBox.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(raw))
                {
                    errLbl.Text = "Please enter a website URL (for example: github.com).";
                    return;
                }
                if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    raw = "https://" + raw;
                }
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                    string.IsNullOrWhiteSpace(uri.Host) ||
                    !uri.Host.Contains('.') ||
                    raw.Contains(' '))
                {
                    errLbl.Text = "Invalid link — enter a real website like https://github.com.";
                    return;
                }

                string label = (nameBox.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(label))
                {
                    string h = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host.Substring(4) : uri.Host;
                    int dot = h.IndexOf('.');
                    label = dot > 0 ? h.Substring(0, dot) : h;
                    if (label.Length > 0) label = char.ToUpperInvariant(label[0]) + label.Substring(1);
                }

                Color initialBrand = FaviconCache.TryGetBrandColor(uri.ToString(), Color.FromArgb(255, 110, 86, 207));
                lock (state.SyncRoot)
                {
                    state.PinnedSites.Add(new PinnedWebSite
                    {
                        Title = label,
                        Url = uri.ToString(),
                        BadgeColor = initialBrand
                    });
                }
                _ = Task.Run(() =>
                {
                    try { FaviconCache.TryGetOrFetch(uri.ToString()); } catch { }
                    WindowsSystemHooks.RequestUiWake();
                });
                ConfigManager.FlushPersistentCollectionsIfChanged(state);
                ConfigManager.SaveAtomic(state);
                WindowsSystemHooks.RequestUiWake();
                dlg.Close();
            }

            urlBox.KeyDown += (_, ke) => { if (ke.KeyCode == Keys.Enter) { ke.SuppressKeyPress = true; Submit(); } else if (ke.KeyCode == Keys.Escape) dlg.Close(); };
            nameBox.KeyDown += (_, ke) => { if (ke.KeyCode == Keys.Enter) { ke.SuppressKeyPress = true; Submit(); } else if (ke.KeyCode == Keys.Escape) dlg.Close(); };

            var addBtn = MakePillButton("Add site", 24, 248, 138, 36, Color.FromArgb(255, 48, 209, 88), Color.FromArgb(255, 10, 22, 14), true, Submit);
            var cancelBtn = MakePillButton("Cancel", 172, 248, 102, 36, Color.FromArgb(255, 34, 37, 48), Color.White, false, () => dlg.Close());

            dlg.FormClosed += (_, _) => { if (ReferenceEquals(_addSiteForm, dlg)) _addSiteForm = null; };
            dlg.Controls.AddRange(new Control[] { title, sub, urlLbl, urlWrap, nameLbl, nameWrap, errLbl, addBtn, cancelBtn });
            dlg.Show();
            dlg.BringToFront();
            dlg.Activate();
            urlBox.Focus();
        }

        public static void ShowDiscordSetup(GlobalAppState state)
        {
            if (state == null) return;
            try
            {
                if (_discordForm != null && !_discordForm.IsDisposed && !_discordForm.Disposing)
                {
                    try
                    {
                        if (_discordForm.InvokeRequired)
                        {
                            _discordForm.BeginInvoke(new Action(() =>
                            {
                                try { _discordForm.BringToFront(); _discordForm.Activate(); } catch { }
                            }));
                        }
                        else
                        {
                            _discordForm.BringToFront();
                            _discordForm.Activate();
                        }
                    }
                    catch { }
                    return;
                }

                // Always construct WinForms dialogs on an existing UI thread if we were invoked off-thread.
                if (Application.OpenForms.Count > 0)
                {
                    Form anchor = Application.OpenForms[0];
                    if (anchor != null && !anchor.IsDisposed && anchor.IsHandleCreated && anchor.InvokeRequired)
                    {
                        anchor.BeginInvoke(new Action(() => ShowDiscordSetup(state)));
                        return;
                    }
                }

                ShowDiscordSetupOnUiThread(state);
            }
            catch { }
        }

        private static void ShowDiscordSetupOnUiThread(GlobalAppState state)
        {
            var dlg = CreateGlassShell("Turn on Discord in OpenPixel", 510, 560);
            _discordForm = dlg;

            var title = new Label
            {
                Text = "Connect Discord",
                Font = new Font("Segoe UI", 15.0f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                Location = new Point(24, 24),
                Size = new Size(420, 30)
            };
            var sub = new Label
            {
                Text = "One-time setup · takes about 60 seconds · stays auto-connected forever.",
                ForeColor = Color.FromArgb(154, 160, 176),
                BackColor = Color.Transparent,
                Location = new Point(24, 54),
                Size = new Size(462, 20)
            };

            var card1 = MakeStepCard(24, 84, 462, 82);
            card1.Controls.Add(new Label
            {
                Text = "1.  Open Discord Developer Portal → New Application → name it OpenPixel",
                ForeColor = Color.FromArgb(228, 232, 242),
                BackColor = Color.Transparent,
                Location = new Point(14, 12),
                Size = new Size(434, 22)
            });
            card1.Controls.Add(MakePillButton("Open Discord Portal", 14, 40, 180, 30, Color.FromArgb(255, 88, 101, 242), Color.White, true,
                () => Task.Run(FeatureActions.OpenDiscordDeveloper)));

            var card2 = MakeStepCard(24, 176, 462, 82);
            card2.Controls.Add(new Label
            {
                Text = "2.  Click OAuth2 → Redirects → add http://localhost → Save Changes",
                ForeColor = Color.FromArgb(228, 232, 242),
                BackColor = Color.Transparent,
                Location = new Point(14, 12),
                Size = new Size(434, 22)
            });
            Panel copyBtn = null;
            copyBtn = MakePillButton("Copy http://localhost", 14, 40, 180, 30, Color.FromArgb(255, 38, 42, 56), Color.White, false, () =>
            {
                try { Clipboard.SetText("http://localhost"); } catch { }
                copyBtn.Tag = "Copied!";
                copyBtn.Invalidate();
            });
            copyBtn.Paint += (_, pe) =>
            {
                if (copyBtn.Tag as string != "Copied!") return;
                var g = pe.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new RectangleF(0.5f, 0.5f, copyBtn.Width - 1.5f, copyBtn.Height - 1.5f);
                using var gp = RoundRect(r, 15f);
                using (var br = new SolidBrush(Color.FromArgb(255, 48, 209, 88))) g.FillPath(br, gp);
                using var fnt = new Font("Segoe UI", 9.6f, FontStyle.Bold);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using var tb = new SolidBrush(Color.FromArgb(255, 10, 22, 14));
                g.DrawString("Copied!", fnt, tb, r, sf);
            };
            card2.Controls.Add(copyBtn);

            var card3 = MakeStepCard(24, 268, 462, 164);
            card3.Controls.Add(new Label
            {
                Text = "3.  Paste your Client ID & Client Secret (NOT your Discord user token)",
                ForeColor = Color.FromArgb(228, 232, 242),
                BackColor = Color.Transparent,
                Location = new Point(14, 12),
                Size = new Size(434, 22)
            });
            card3.Controls.Add(new Label
            {
                Text = "Client ID (numbers only)",
                ForeColor = Color.FromArgb(148, 154, 170),
                BackColor = Color.Transparent,
                Location = new Point(14, 38),
                Size = new Size(300, 16)
            });
            var cidWrap = MakePillInput(14, 56, 434, state.Settings.DiscordClientId ?? "", "1234567890123456789", false, out var cidBox);
            card3.Controls.Add(cidWrap);

            card3.Controls.Add(new Label
            {
                Text = "Client Secret (click Reset Secret on OAuth2 page)",
                ForeColor = Color.FromArgb(148, 154, 170),
                BackColor = Color.Transparent,
                Location = new Point(14, 98),
                Size = new Size(420, 16)
            });
            string existingSecret = "";
            try { existingSecret = CredentialStore.Read(FeatureCredentialTargets.DiscordClientSecret); } catch { }
            var secWrap = MakePillInput(14, 116, 434, existingSecret ?? "", "Paste Client Secret here", true, out var secBox);
            card3.Controls.Add(secWrap);

            var status = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(196, 202, 218),
                BackColor = Color.Transparent,
                Location = new Point(24, 492),
                Size = new Size(462, 52)
            };

            var saveBtn = MakePillButton("Save & Connect", 24, 444, 178, 38, Color.FromArgb(255, 48, 209, 88), Color.FromArgb(255, 10, 22, 14), true, () =>
            {
                string cid = (cidBox.Text ?? "").Trim();
                string sec = (secBox.Text ?? "").Trim();
                if (cid.Length == 0)
                {
                    status.ForeColor = Color.FromArgb(255, 118, 108);
                    status.Text = "Client ID is empty. Copy the numeric ID from OAuth2 page and paste it above.";
                    return;
                }
                state.Settings.DiscordClientId = cid;
                status.ForeColor = Color.FromArgb(196, 202, 218);
                status.Text = "Connecting to Discord… Press Authorize in the Discord window if asked.";
                Task.Run(() =>
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(sec))
                            CredentialStore.Save(FeatureCredentialTargets.DiscordClientSecret, sec);
                        ConfigManager.SaveAtomic(state);
                        DiscordService.Reconnect(state);
                    }
                    catch { }
                });
            });

            var closeBtn = MakePillButton("Close", 212, 444, 102, 38, Color.FromArgb(255, 34, 37, 48), Color.White, false, () => dlg.Close());

            var poll = new System.Windows.Forms.Timer { Interval = 700 };
            poll.Tick += (_, _) =>
            {
                if (dlg.IsDisposed || dlg.Disposing || status.IsDisposed) { poll.Stop(); return; }
                bool connected;
                string err;
                lock (state.SyncRoot)
                {
                    connected = state.Discord.Connected;
                    err = state.Discord.Error;
                }
                if (connected)
                {
                    status.ForeColor = Color.FromArgb(132, 224, 168);
                    status.Text = "Connected! Voice controls, Krisp & auto-connect are now active.";
                }
                else if (!string.IsNullOrWhiteSpace(err))
                {
                    status.ForeColor = Color.FromArgb(255, 118, 108);
                    status.Text = DiscordService.PlainError(err);
                }
            };
            dlg.FormClosed += (_, _) =>
            {
                try { poll.Stop(); poll.Dispose(); } catch { }
                if (ReferenceEquals(_discordForm, dlg)) _discordForm = null;
            };
            poll.Start();

            dlg.Controls.AddRange(new Control[] { title, sub, card1, card2, card3, saveBtn, closeBtn, status });
            try
            {
                dlg.Show();
                dlg.BringToFront();
                dlg.Activate();
            }
            catch { }
        }
    }
}
