using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OpenPixel.Core;

namespace OpenPixel.UI
{
    /// <summary>
    /// Sleek Windows 11-style System Tray overflow popup ("Show hidden icons" ^)
    /// anchored directly above the custom taskbar chevron. Combines live Shell_NotifyIcon
    /// entries from TrayIcons with running background tray mini-apps (Steam, Discord, Spotify,
    /// OBS, Wallpaper Engine, Lively, ShareX, etc.) so every background app is 1 click away.
    /// </summary>
    public sealed class TrayOverflowPopupForm : Form
    {
        private sealed class OverflowItem
        {
            public string Name = "";
            public Bitmap Icon;
            public bool OwnsIcon;
            public TrayEntry NativeTray;
            public int ProcessId;
            public string ExePath = "";
            public IntPtr MainHwnd = IntPtr.Zero;
        }

        private static readonly HashSet<string> KnownTrayProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "steam", "discord", "spotify", "epicgameslauncher", "riotclientservices",
            "onedrive", "obs64", "sharex", "wallpaper32", "wallpaper64", "lively",
            "nvcontainer", "nvidia share", "nvidia overlay", "steelseriesgg", "lghub",
            "razer synapse 3", "icue", "qbittorrent", "telegram", "whatsapp", "slack",
            "ms-teams", "teams", "battle.net", "eadesktop", "ubisoftconnect", "tailscale-ipn",
            "parsec", "voicemeeter", "voicemeeterpro", "voicemeeter8", "hwinfo64",
            "msiafterburner", "fancontrol", "powertoys", "everything", "medal", "overwolf",
            "signal", "dropbox", "googledrivesync", "icloud", "nordvpn", "protonvpn",
            "mullvad-gui", "cloudflare warP", "flux", "earTrumpet", "translucenttb",
            "streamdeck", "elgato", "ghub", "amdsoftware", "radeonsoftware"
        };

        private float K => Math.Max(1.0f, DeviceDpi / 96.0f);
        private int CellSize => (int)(40 * K);
        private int CellGap => (int)(6 * K);
        private int Pad => (int)(12 * K);
        private int HeaderH => (int)(26 * K);
        private const int MaxCols = 5;

        private readonly GlobalAppState _state;
        private readonly Action _onClosed;
        private readonly List<OverflowItem> _items = new();
        private readonly List<Rectangle> _cellRects = new();
        private int _hoverIdx = -1;
        private readonly ToolTip _tooltip = new() { AutoPopDelay = 4000, InitialDelay = 250, ReshowDelay = 100 };
        private int _lastTipIdx = -1;
        private long _shownAtMs;
        private int _targetTop;
        private readonly System.Windows.Forms.Timer _openAnimTimer = new() { Interval = 10 };
        public long LastHiddenMs { get; private set; }

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, System.Text.StringBuilder lpExeName, ref int lpdwSize);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);

        public TrayOverflowPopupForm(GlobalAppState state, Action onClosed)
        {
            _state = state;
            _onClosed = onClosed;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(24, 24, 28);
            KeyPreview = true;
            _openAnimTimer.Tick += (_, _) =>
            {
                if (IsDisposed || !Visible) { _openAnimTimer.Stop(); return; }
                float t = Math.Clamp((Environment.TickCount64 - _shownAtMs) / 160.0f, 0.0f, 1.0f);
                float ease = 1.0f - MathF.Pow(1.0f - t, 3.0f);
                Opacity = ease;
                int wantTop = _targetTop + (int)MathF.Round((1.0f - ease) * 12.0f);
                if (Top != wantTop) Top = wantTop;
                if (t >= 1.0f) _openAnimTimer.Stop();
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                // Windows 11 rounded corners + crisp dark shadow
                int pref = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
            }
            catch { }
        }

        public void ShowAt(int anchorScreenX, int taskbarTopScreenY, Rectangle monitorBounds)
        {
            RebuildItems();

            int count = Math.Max(1, _items.Count);
            int cols = _items.Count == 0 ? 4 : Math.Clamp(count, 3, MaxCols);
            int rows = _items.Count == 0 ? 1 : (int)Math.Ceiling(count / (double)cols);

            int w = Pad * 2 + cols * CellSize + (cols - 1) * CellGap;
            int h = Pad * 2 + HeaderH + rows * CellSize + Math.Max(0, rows - 1) * CellGap;
            if (_items.Count == 0) h = Pad * 2 + HeaderH + (int)(34 * K);

            int left = Math.Clamp(anchorScreenX - w / 2, monitorBounds.Left + 8, monitorBounds.Right - w - 8);
            int top = Math.Max(monitorBounds.Top + 8, taskbarTopScreenY - h - 10);
            _targetTop = top;

            Bounds = new Rectangle(left, top + 12, w, h);
            Opacity = 0.0;
            _hoverIdx = -1;
            _lastTipIdx = -1;
            _shownAtMs = Environment.TickCount64;
            Invalidate();

            if (!Visible) Show();
            BringToFront();
            _openAnimTimer.Start();
            // Defer SetForegroundWindow onto next message turn so the taskbar's mouse-up
            // doesn't immediately steal focus and trigger OnDeactivate!
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && Visible)
                    {
                        SetForegroundWindow(Handle);
                        Activate();
                    }
                }));
            }
            catch { }
        }

        private static string TryGetProcessPathSafe(int pid)
        {
            IntPtr hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (hProc == IntPtr.Zero) return "";
            try
            {
                var sb = new System.Text.StringBuilder(512);
                int len = sb.Capacity;
                return QueryFullProcessImageNameW(hProc, 0, sb, ref len) ? sb.ToString(0, len) : "";
            }
            catch { return ""; }
            finally { CloseHandle(hProc); }
        }

        private void RebuildItems()
        {
            ClearItems();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Live Shell_NotifyIcon tray entries (real tooltips & native tray click callbacks)
            try
            {
                var nativeEntries = TrayIcons.SnapshotEntries();
                foreach (var entry in nativeEntries)
                {
                    if (entry == null) continue;
                    string label = string.IsNullOrWhiteSpace(entry.Tooltip) ? "Background App" : entry.Tooltip.Trim();
                    int nl = label.IndexOfAny(new[] { '\r', '\n' });
                    if (nl > 0) label = label.Substring(0, nl).Trim();
                    if (label.Length > 36) label = label.Substring(0, 36) + "...";

                    _items.Add(new OverflowItem
                    {
                        Name = label,
                        Icon = entry.Icon,
                        OwnsIcon = false,
                        NativeTray = entry
                    });
                    seenNames.Add(label);
                }
            }
            catch { }

            // Build lookup of ALL currently running user processes (using PROCESS_QUERY_LIMITED_INFORMATION
            // so elevated apps like Afterburner, Vanguard, NVIDIA, Wallpaper Engine are NEVER skipped!)
            int ownPid = Environment.ProcessId;
            var runningByPath = new Dictionary<string, (int Pid, IntPtr MainHwnd, string ProcName)>(StringComparer.OrdinalIgnoreCase);
            var runningByName = new Dictionary<string, (int Pid, IntPtr MainHwnd, string Path)>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == ownPid || p.SessionId == 0) continue;
                    string pname = p.ProcessName ?? "";
                    if (string.IsNullOrWhiteSpace(pname)) continue;
                    string exePath = TryGetProcessPathSafe(p.Id);
                    IntPtr mh = IntPtr.Zero;
                    try { mh = p.MainWindowHandle; } catch { }
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        if (!runningByPath.ContainsKey(exePath) || mh != IntPtr.Zero)
                            runningByPath[exePath] = (p.Id, mh, pname);
                    }
                    if (!runningByName.ContainsKey(pname) || mh != IntPtr.Zero)
                        runningByName[pname] = (p.Id, mh, exePath);
                }
                catch { }
                finally { p.Dispose(); }
            }

            // 2. Exact Windows 11 System Tray registry (HKCU\Control Panel\NotifyIconSettings):
            // Shows the EXACT apps registered in your Windows taskbar overflow (^) that are currently running!
            try
            {
                using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
                if (root != null)
                {
                    foreach (string subName in root.GetSubKeyNames())
                    {
                        try
                        {
                            using var sub = root.OpenSubKey(subName);
                            if (sub == null) continue;
                            string rawPath = sub.GetValue("ExecutablePath") as string ?? "";
                            if (string.IsNullOrWhiteSpace(rawPath)) continue;
                            string exePath = Environment.ExpandEnvironmentVariables(rawPath).Trim('"');
                            string fileNameNoExt = Path.GetFileNameWithoutExtension(exePath);
                            if (string.IsNullOrWhiteSpace(fileNameNoExt)) continue;
                            if (fileNameNoExt.Equals("OpenPixel", StringComparison.OrdinalIgnoreCase) ||
                                fileNameNoExt.Equals("OpenPlayer", StringComparison.OrdinalIgnoreCase) ||
                                fileNameNoExt.Equals("explorer", StringComparison.OrdinalIgnoreCase)) continue;

                            bool matched = runningByPath.TryGetValue(exePath, out var procInfo);
                            if (!matched && runningByName.TryGetValue(fileNameNoExt, out var byName))
                            {
                                matched = true;
                                procInfo = (byName.Pid, byName.MainHwnd, fileNameNoExt);
                                if (!string.IsNullOrEmpty(byName.Path)) exePath = byName.Path;
                            }
                            if (!matched) continue;
                            if (!seenPaths.Add(exePath)) continue;

                            string tip = (sub.GetValue("InitialTooltip") as string ?? "").Trim();
                            int nl = tip.IndexOfAny(new[] { '\r', '\n' });
                            if (nl > 0) tip = tip.Substring(0, nl).Trim();
                            if (string.IsNullOrWhiteSpace(tip)) tip = PrettyProcessName(fileNameNoExt);
                            if (tip.Length > 36) tip = tip.Substring(0, 36) + "...";
                            if (seenNames.Any(s => s.Equals(tip, StringComparison.OrdinalIgnoreCase))) continue;

                            Bitmap bmp = null;
                            try
                            {
                                if (File.Exists(exePath))
                                {
                                    using Icon ico = Icon.ExtractAssociatedIcon(exePath);
                                    if (ico != null) bmp = ico.ToBitmap();
                                }
                            }
                            catch { }

                            _items.Add(new OverflowItem
                            {
                                Name = tip,
                                Icon = bmp,
                                OwnsIcon = bmp != null,
                                ProcessId = procInfo.Pid,
                                ExePath = exePath,
                                MainHwnd = procInfo.MainHwnd
                            });
                            seenNames.Add(tip);
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // 3. Fallback scan for well-known tray mini-apps in case Windows hasn't flushed NotifyIconSettings yet
            try
            {
                foreach (var kv in runningByName)
                {
                    string pname = kv.Key;
                    if (!KnownTrayProcesses.Contains(pname)) continue;
                    string exePath = kv.Value.Path;
                    if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) continue;
                    if (!seenPaths.Add(exePath)) continue;
                    if (seenNames.Any(s => s.Contains(pname, StringComparison.OrdinalIgnoreCase))) continue;

                    Bitmap bmp = null;
                    try
                    {
                        using Icon ico = Icon.ExtractAssociatedIcon(exePath);
                        if (ico != null) bmp = ico.ToBitmap();
                    }
                    catch { }

                    string displayName = PrettyProcessName(pname);
                    _items.Add(new OverflowItem
                    {
                        Name = displayName,
                        Icon = bmp,
                        OwnsIcon = bmp != null,
                        ProcessId = kv.Value.Pid,
                        ExePath = exePath,
                        MainHwnd = kv.Value.MainHwnd
                    });
                    seenNames.Add(displayName);
                }
            }
            catch { }
        }

        private static string PrettyProcessName(string pname)
        {
            if (pname.Equals("obs64", StringComparison.OrdinalIgnoreCase)) return "OBS Studio";
            if (pname.Equals("wallpaper32", StringComparison.OrdinalIgnoreCase) ||
                pname.Equals("wallpaper64", StringComparison.OrdinalIgnoreCase)) return "Wallpaper Engine";
            if (pname.Equals("epicgameslauncher", StringComparison.OrdinalIgnoreCase)) return "Epic Games";
            if (pname.Equals("riotclientservices", StringComparison.OrdinalIgnoreCase)) return "Riot Client";
            if (pname.Equals("ms-teams", StringComparison.OrdinalIgnoreCase)) return "Microsoft Teams";
            if (pname.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)) return "qBittorrent";
            if (pname.Equals("hwinfo64", StringComparison.OrdinalIgnoreCase)) return "HWiNFO64";
            if (pname.Equals("msiafterburner", StringComparison.OrdinalIgnoreCase)) return "MSI Afterburner";
            if (pname.Equals("lghub", StringComparison.OrdinalIgnoreCase)) return "Logitech G HUB";
            if (pname.Equals("nvcontainer", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
            if (pname.Length > 1) return char.ToUpperInvariant(pname[0]) + pname.Substring(1);
            return pname;
        }

        private void ClearItems()
        {
            foreach (var it in _items)
            {
                if (it.OwnsIcon) it.Icon?.Dispose();
            }
            _items.Clear();
            _cellRects.Clear();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            var theme = ThemeSpec.Get(_state.Settings.Theme);
            Color bg = theme.IsLight ? Color.FromArgb(245, 245, 248) : Color.FromArgb(24, 25, 30);
            Color border = theme.IsLight ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(46, 255, 255, 255);
            Color textCol = theme.IsLight ? Color.FromArgb(28, 28, 34) : Color.FromArgb(236, 238, 244);
            Color mutedCol = theme.IsLight ? Color.FromArgb(110, 114, 124) : Color.FromArgb(148, 154, 168);

            g.Clear(bg);
            using (var pen = new Pen(border, 1.0f))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

            // Header
            using (var hf = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            using (var hb = new SolidBrush(mutedCol))
            {
                string title = _hoverIdx >= 0 && _hoverIdx < _items.Count
                    ? _items[_hoverIdx].Name
                    : "Hidden Icons";
                var hRect = new RectangleF(Pad, 9 * K, Width - Pad * 2, 18 * K);
                using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(title, hf, hb, hRect, sf);
            }

            _cellRects.Clear();
            if (_items.Count == 0)
            {
                using var ef = new Font("Segoe UI", 8.5f);
                using var eb = new SolidBrush(mutedCol);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("No hidden tray apps", ef, eb, new RectangleF(Pad, Pad + HeaderH, Width - Pad * 2, 30 * K), sf);
                return;
            }

            int cols = Math.Clamp(_items.Count, 3, MaxCols);
            for (int i = 0; i < _items.Count; ++i)
            {
                int col = i % cols;
                int row = i / cols;
                int cx = Pad + col * (CellSize + CellGap);
                int cy = Pad + HeaderH + row * (CellSize + CellGap);
                var rect = new Rectangle(cx, cy, CellSize, CellSize);
                _cellRects.Add(rect);

                bool hov = i == _hoverIdx;
                using (var gp = RoundedRect(rect, (int)(9 * K)))
                {
                    Color fill = hov
                        ? (theme.IsLight ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(36, 255, 255, 255))
                        : (theme.IsLight ? Color.FromArgb(10, 0, 0, 0) : Color.FromArgb(14, 255, 255, 255));
                    using var br = new SolidBrush(fill);
                    g.FillPath(br, gp);
                }

                OverflowItem item = _items[i];
                if (item.Icon != null)
                {
                    try { g.DrawImage(item.Icon, cx + (int)(9 * K), cy + (int)(9 * K), (int)(22 * K), (int)(22 * K)); } catch { }
                }
                else
                {
                    string initial = string.IsNullOrEmpty(item.Name) ? "?" : item.Name.Substring(0, 1).ToUpperInvariant();
                    using var f = new Font("Segoe UI", 10.5f, FontStyle.Bold);
                    using var b = new SolidBrush(textCol);
                    using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(initial, f, b, rect, sf);
                }
            }
        }

        private static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var gp = new GraphicsPath();
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitIndex(e.Location);
            if (idx != _hoverIdx)
            {
                _hoverIdx = idx;
                Invalidate();
                if (idx >= 0 && idx < _items.Count && idx != _lastTipIdx)
                {
                    _lastTipIdx = idx;
                    _tooltip.SetToolTip(this, _items[idx].Name);
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIdx != -1)
            {
                _hoverIdx = -1;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int idx = HitIndex(e.Location);
            if (idx < 0 || idx >= _items.Count) return;

            OverflowItem item = _items[idx];
            Point screenPt = PointToScreen(e.Location);

            if (item.NativeTray != null)
            {
                bool rightClick = e.Button == MouseButtons.Right;
                HidePopup();
                TrayIcons.InvokeClick(item.NativeTray, rightClick, screenPt.X, screenPt.Y);
                return;
            }

            if (e.Button == MouseButtons.Right)
            {
                ShowProcessContextMenu(item, e.Location);
                return;
            }

            HidePopup();
            ActivateProcessApp(item);
        }

        private void ShowProcessContextMenu(OverflowItem item, Point clientPt)
        {
            var cms = new ContextMenuStrip();
            cms.Items.Add($"Open {item.Name}", null, (_, _) => { HidePopup(); ActivateProcessApp(item); });
            cms.Items.Add($"Quit {item.Name}", null, (_, _) =>
            {
                try
                {
                    using var proc = Process.GetProcessById(item.ProcessId);
                    if (!proc.CloseMainWindow()) proc.Kill();
                }
                catch { }
                HidePopup();
            });
            cms.Show(this, clientPt);
        }

        private static void ActivateProcessApp(OverflowItem item)
        {
            try
            {
                if (item.MainHwnd != IntPtr.Zero)
                {
                    if (IsIconic(item.MainHwnd)) ShowWindow(item.MainHwnd, 9); // SW_RESTORE
                    else ShowWindow(item.MainHwnd, 5); // SW_SHOW
                    SetForegroundWindow(item.MainHwnd);
                    return;
                }
                // Re-launching single-instance tray apps (Steam, Discord, Spotify, etc.) brings their window up cleanly
                if (!string.IsNullOrEmpty(item.ExePath) && File.Exists(item.ExePath))
                {
                    Process.Start(new ProcessStartInfo(item.ExePath) { UseShellExecute = true });
                }
            }
            catch { }
        }

        private int HitIndex(Point pt)
        {
            for (int i = 0; i < _cellRects.Count; ++i)
                if (_cellRects[i].Contains(pt)) return i;
            return -1;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) HidePopup();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            // Ignore spurious deactivation while the taskbar click that opened us is still completing
            if (Environment.TickCount64 - _shownAtMs < 320) return;
            HidePopup();
        }

        public void HidePopup()
        {
            _openAnimTimer.Stop();
            if (Visible) Hide();
            LastHiddenMs = Environment.TickCount64;
            _onClosed?.Invoke();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _openAnimTimer.Dispose();
                ClearItems();
                _tooltip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
