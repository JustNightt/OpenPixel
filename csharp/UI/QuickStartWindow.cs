using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    // ========================================================================
    // Quick Start — Raycast-exact Floating Command Palette for Windows
    // - Rust-powered Start Menu app indexer, fuzzy+frecency ranker, and
    //   instant calculator/unit converter via RustNativeBridge.
    // - Follows OpenPixel's active theme (Liquid Glass, Candy Glass, Acrylic,
    //   Black, PureWhite, Rose, Lavender, Peach, Sakura, etc.).
    // - Uses the official OpenPixel logo in every Raycast brand position.
    // - Full keyboard workflow: Alt+Space toggle, Up/Down, Enter, Ctrl+K
    //   Action Panel, Esc to clear or close.
    // ========================================================================
    public sealed class QuickStartWindow : Form
    {
        private const float BaseW = 750.0f;
        private const float BaseH = 476.0f;
        private const float SearchBarH = 56.0f;
        private const float FooterH = 38.0f;
        private const float RowH = 40.0f;
        private const float CalcCardH = 88.0f;

        private enum ItemKind { Application, OpenPixel, System, Window, Clipboard, Web }

        private sealed class QuickItem
        {
            public string Id = "";
            public string Title = "";
            public string Subtitle = "";
            public string Keywords = "";
            public string TypeBadge = "";
            public string IconName = "terminal";
            public string TargetPath = "";
            public ItemKind Kind = ItemKind.OpenPixel;
            public bool UseBrandLogo;
            public int BaseBoost;
            public Action Execute;
        }

        private sealed class QuickAction
        {
            public string Label = "";
            public string Shortcut = "";
            public string Icon = "arrow-right";
            public Action Run;
        }

        private readonly GlobalAppState _state;
        private readonly Action _onOpenIsland;
        private readonly Action _onOpenSettings;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _caretTimer;

        private float _uiScale = 1.0f;
        private string _query = "";
        private int _selectedIndex = 0;
        private int _scrollOffset = 0;
        private bool _caretOn = true;
        private bool _actionsOpen = false;
        private int _actionIndex = 0;
        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;

        private IntPtr _prevForegroundHwnd = IntPtr.Zero;
        private bool _calcActive = false;
        private string _calcResult = "";
        private string _calcLabel = "";

        private readonly List<QuickItem> _catalog = new();
        private byte[] _catalogUtf8 = Array.Empty<byte>();
        private readonly Dictionary<string, int> _launchCounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<QuickItem> _visibleItems = new();
        private readonly List<QuickAction> _currentActions = new();
        private bool _appsIndexed = false;

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("shell32.dll")] private static extern uint SHEmptyRecycleBinW(IntPtr hwnd, string pszRootPath, uint dwFlags);

        public QuickStartWindow(GlobalAppState state, Action onOpenIsland, Action onOpenSettings)
        {
            _state = state;
            _onOpenIsland = onOpenIsland;
            _onOpenSettings = onOpenSettings;

            Text = "OpenPixel Quick Start";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;

            _caretTimer = new System.Windows.Forms.Timer { Interval = 520 };
            _caretTimer.Tick += (_, _) =>
            {
                if (!Visible) return;
                _caretOn = !_caretOn;
                RenderNow();
            };

            UpdateScaleAndSize();
            BuildStaticCatalog();
            RefreshAppIndexAsync();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080; // WS_EX_LAYERED | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        private void UpdateScaleAndSize()
        {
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

        public void TogglePalette()
        {
            if (Visible)
            {
                HidePalette();
                return;
            }

            // Capture the active window right before opening so Window Management commands snap it!
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != Handle) _prevForegroundHwnd = fg;

            UpdateScaleAndSize();
            Screen scr = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            Rectangle work = scr.WorkingArea;
            int x = work.Left + (work.Width - Width) / 2;
            int y = work.Top + Math.Max(72, (work.Height - Height) / 3);
            Location = new Point(x, y);

            _query = "";
            _selectedIndex = 0;
            _scrollOffset = 0;
            _actionsOpen = false;
            _actionIndex = 0;
            _caretOn = true;

            if (!_appsIndexed) RefreshAppIndexAsync();
            RecomputeResults();

            Show();
            Win32Layered.SetWindowPos(Handle, new IntPtr(-1), Left, Top, Width, Height, 0x0040);
            Activate();
            Focus();
            _caretTimer.Start();
            RenderNow();
        }

        public void HidePalette()
        {
            _caretTimer.Stop();
            _actionsOpen = false;
            if (Visible) Hide();
            _renderer.TrimIdleMemory();
            MemoryTrimmer.RequestTrim();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (Visible) HidePalette();
        }

        private void RefreshAppIndexAsync()
        {
            _ = Task.Run(() =>
            {
                var scanned = new List<(string Name, string Path)>();
                if (RustNativeBridge.TryQuickStartScanApps(out var nativeApps) && nativeApps.Length > 0)
                {
                    scanned.AddRange(nativeApps);
                }
                else
                {
                    // Pure C# fallback if openpixel_native.dll is absent
                    string[] dirs =
                    {
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                    };
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string d in dirs)
                    {
                        if (!Directory.Exists(d)) continue;
                        try
                        {
                            foreach (string f in Directory.EnumerateFiles(d, "*.*", SearchOption.AllDirectories))
                            {
                                string ext = Path.GetExtension(f).ToLowerInvariant();
                                if (ext is not (".lnk" or ".exe" or ".url")) continue;
                                string name = Path.GetFileNameWithoutExtension(f).Trim();
                                if (string.IsNullOrEmpty(name) || name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                                if (seen.Add(name)) scanned.Add((name, f));
                            }
                        }
                        catch { }
                    }
                }

                lock (_catalog)
                {
                    BuildStaticCatalogLocked();
                    foreach (var (name, path) in scanned)
                    {
                        string capPath = path;
                        string capName = name;
                        _catalog.Add(new QuickItem
                        {
                            Id = "app:" + capName,
                            Title = capName,
                            Subtitle = Path.GetFileName(capPath),
                            Keywords = capName + " app application launch open",
                            TypeBadge = "Application",
                            TargetPath = capPath,
                            Kind = ItemKind.Application,
                            BaseBoost = 40,
                            Execute = () => LaunchPath(capPath)
                        });
                    }
                    RebuildCatalogUtf8Locked();
                    _appsIndexed = true;
                }

                if (Visible && IsHandleCreated && !IsDisposed)
                {
                    try { BeginInvoke(new Action(() => { RecomputeResults(); RenderNow(); })); } catch { }
                }
            });
        }

        private void BuildStaticCatalog()
        {
            lock (_catalog)
            {
                BuildStaticCatalogLocked();
                RebuildCatalogUtf8Locked();
            }
        }

        private void BuildStaticCatalogLocked()
        {
            _catalog.Clear();

            void Add(string id, string title, string sub, string kw, string badge, string icon, ItemKind kind, int boost, Action exec, bool brand = false)
            {
                _catalog.Add(new QuickItem
                {
                    Id = id, Title = title, Subtitle = sub, Keywords = kw,
                    TypeBadge = badge, IconName = icon, Kind = kind,
                    BaseBoost = boost, Execute = exec, UseBrandLogo = brand
                });
            }

            // OpenPixel built-in commands
            Add("op:notch", "Open Notch", "Expand OpenPixel island", "notch island openpixel", "OpenPixel", "sparkles", ItemKind.OpenPixel, 120, () => _onOpenIsland?.Invoke(), brand: true);
            Add("op:settings", "OpenPixel Settings", "Themes, notch size, Easy Snap, shortcuts", "settings preferences config theme", "OpenPixel", "settings", ItemKind.OpenPixel, 115, () => _onOpenSettings?.Invoke(), brand: true);
            Add("op:easysnap", "Toggle Easy Snap", "PowerToys-style per-monitor window snapping", "easy snap fancyzones window zones", "OpenPixel", "layout-grid", ItemKind.OpenPixel, 105, () =>
            {
                _state.Settings.EasySnapEnabled = !_state.Settings.EasySnapEnabled;
                ConfigManager.SaveAtomic(_state);
            }, brand: true);
            Add("op:wallpaper", "Desktop Wallpaper Picker", "Browse and apply wallpapers", "wallpaper background picker", "OpenPixel", "image", ItemKind.OpenPixel, 95, IslandMainForm.ToggleWallpaperPicker, brand: true);
            Add("op:converter", "Radial File Converter", "Convert images, audio, video, PDFs", "convert file radial png webp mp4", "OpenPixel", "refresh-cw", ItemKind.OpenPixel, 92, IslandMainForm.ShowRadialConverterDemo, brand: true);
            Add("op:screenshot", "Capture Screenshot", "Capture & copy screenshot to clipboard", "screenshot snip capture screen", "OpenPixel", "scissors", ItemKind.OpenPixel, 90, () => WindowsSystemHooks.CaptureFullScreenshot(_state));
            Add("op:colorpicker", "Color Picker", "Sample pixel color under cursor", "color picker eyedropper hex rgb", "OpenPixel", "pipette", ItemKind.OpenPixel, 88, () => WindowsSystemHooks.PickScreenColorUnderCursor(_state));
            Add("op:micmute", "Toggle Microphone Mute", "Mute or unmute global microphone", "mic microphone mute unmute", "OpenPixel", "mic", ItemKind.OpenPixel, 86, () => WindowsSystemHooks.ToggleGlobalMicMute(_state));
            Add("op:focus", "Toggle Focus Timer", "Start or pause Pomodoro focus session", "focus pomodoro timer", "OpenPixel", "timer", ItemKind.OpenPixel, 84, () =>
            {
                _state.FocusTimerRunning = !_state.FocusTimerRunning;
                WindowsSystemHooks.RequestUiWake();
            });
            Add("op:discord", "Open Discord Tab", "Voice channel controls in Notch", "discord voice call mute", "OpenPixel", "discord", ItemKind.OpenPixel, 82, () =>
            {
                _state.ActivePanel = PanelId.Discord;
                _onOpenIsland?.Invoke();
            });
            Add("op:aichat", "Open AI Chat", "Chat with local AI in Notch", "ai chat llm claude gemini freebuff", "OpenPixel", "sparkles", ItemKind.OpenPixel, 80, () =>
            {
                _state.ActivePanel = PanelId.AiChat;
                _onOpenIsland?.Invoke();
            });
            Add("op:terminal", "Open Notch Terminal", "Quick shell inside Notch", "terminal powershell cmd shell", "OpenPixel", "terminal", ItemKind.OpenPixel, 78, () =>
            {
                _state.ActivePanel = PanelId.Terminal;
                _onOpenIsland?.Invoke();
            });

            // Window Management (Raycast / SuperCmd style)
            Add("win:left", "Left Half", "Snap active window to left half", "window snap left half tile", "Window", "columns", ItemKind.Window, 75, () => SnapPreviousWindow(0f, 0f, 0.5f, 1f));
            Add("win:right", "Right Half", "Snap active window to right half", "window snap right half tile", "Window", "columns", ItemKind.Window, 75, () => SnapPreviousWindow(0.5f, 0f, 0.5f, 1f));
            Add("win:max", "Maximize Window", "Fill the current monitor", "window maximize full screen", "Window", "maximize", ItemKind.Window, 74, () => SnapPreviousWindow(0f, 0f, 1f, 1f));
            Add("win:center", "Center Window", "Center active window (72% × 82%)", "window center focus middle", "Window", "square", ItemKind.Window, 72, () => SnapPreviousWindow(0.14f, 0.09f, 0.72f, 0.82f));
            Add("win:top", "Top Half", "Snap active window to top half", "window snap top half", "Window", "rows", ItemKind.Window, 68, () => SnapPreviousWindow(0f, 0f, 1f, 0.5f));
            Add("win:bottom", "Bottom Half", "Snap active window to bottom half", "window snap bottom half", "Window", "rows", ItemKind.Window, 68, () => SnapPreviousWindow(0f, 0.5f, 1f, 0.5f));

            // System Commands
            Add("sys:lock", "Lock Screen", "Lock this Windows PC", "lock screen security", "System", "lock", ItemKind.System, 70, () => RunShell("rundll32.exe", "user32.dll,LockWorkStation"));
            Add("sys:sleep", "Sleep", "Put PC to sleep", "sleep suspend power", "System", "moon", ItemKind.System, 66, () => Application.SetSuspendState(PowerState.Suspend, false, false));
            Add("sys:emptybin", "Empty Recycle Bin", "Permanently delete items in Trash", "empty recycle bin trash clean", "System", "trash", ItemKind.System, 65, () =>
            {
                try { SHEmptyRecycleBinW(IntPtr.Zero, null, 0x0007); } catch { }
            });
            Add("sys:taskmgr", "Task Manager", "Inspect CPU, RAM, and running processes", "task manager processes cpu memory", "System", "activity", ItemKind.System, 64, () => RunShell("taskmgr.exe", ""));
            Add("sys:downloads", "Open Downloads", "Open Downloads folder in Explorer", "downloads folder files explorer", "System", "folder", ItemKind.System, 62, () =>
                LaunchPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")));
            Add("sys:desktop", "Open Desktop", "Open Desktop folder in Explorer", "desktop folder files explorer", "System", "folder", ItemKind.System, 60, () =>
                LaunchPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
            Add("sys:restart", "Restart PC", "Restart Windows in 5 seconds", "restart reboot power", "System", "refresh-cw", ItemKind.System, 50, () => RunShell("shutdown", "/r /t 5"));
            Add("sys:shutdown", "Shut Down PC", "Shut down Windows in 5 seconds", "shutdown power off", "System", "power", ItemKind.System, 48, () => RunShell("shutdown", "/s /t 5"));
        }

        private void RebuildCatalogUtf8Locked()
        {
            var sb = new StringBuilder(_catalog.Count * 64);
            foreach (var it in _catalog)
            {
                _launchCounts.TryGetValue(it.Id, out int uses);
                int boost = it.BaseBoost + Math.Min(300, uses * 35);
                sb.Append(it.Title.Replace('\t', ' ').Replace('\n', ' ')).Append('\t')
                  .Append(it.Subtitle.Replace('\t', ' ').Replace('\n', ' ')).Append('\t')
                  .Append(it.Keywords.Replace('\t', ' ').Replace('\n', ' ')).Append('\t')
                  .Append(boost).Append('\n');
            }
            _catalogUtf8 = Encoding.UTF8.GetBytes(sb.ToString());
        }

        private void RecomputeResults()
        {
            _visibleItems.Clear();
            _calcActive = false;
            _calcResult = "";
            _calcLabel = "";

            string q = _query.Trim();
            if (!string.IsNullOrEmpty(q) && RustNativeBridge.TryQuickStartEvalExpr(q, out string res, out string lbl))
            {
                _calcActive = true;
                _calcResult = res;
                _calcLabel = lbl;
            }

            lock (_catalog)
            {
                if (RustNativeBridge.TryQuickStartFuzzyRank(q, _catalogUtf8, 40, out int[] indices) && indices.Length > 0)
                {
                    foreach (int idx in indices)
                    {
                        if (idx >= 0 && idx < _catalog.Count)
                            _visibleItems.Add(_catalog[idx]);
                    }
                }
                else
                {
                    // Fallback C# filter if native DLL absent
                    string ql = q.ToLowerInvariant();
                    foreach (var it in _catalog)
                    {
                        if (string.IsNullOrEmpty(ql) ||
                            it.Title.Contains(ql, StringComparison.OrdinalIgnoreCase) ||
                            it.Subtitle.Contains(ql, StringComparison.OrdinalIgnoreCase) ||
                            it.Keywords.Contains(ql, StringComparison.OrdinalIgnoreCase))
                        {
                            _visibleItems.Add(it);
                            if (_visibleItems.Count >= 40) break;
                        }
                    }
                }
            }

            // Include matching Clipboard history items when searching
            if (!string.IsNullOrEmpty(q))
            {
                lock (_state.SyncRoot)
                {
                    int addedClips = 0;
                    foreach (var c in _state.ClipboardHistory)
                    {
                        if (string.IsNullOrWhiteSpace(c.Text)) continue;
                        if (q.StartsWith("clip", StringComparison.OrdinalIgnoreCase) ||
                            c.Text.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            string clipText = c.Text;
                            string preview = clipText.Replace('\r', ' ').Replace('\n', ' ').Trim();
                            if (preview.Length > 52) preview = preview.Substring(0, 51) + "\u2026";
                            _visibleItems.Add(new QuickItem
                            {
                                Id = "clip:" + preview,
                                Title = preview,
                                Subtitle = "Copy from Clipboard History",
                                TypeBadge = "Clipboard",
                                IconName = "clipboard",
                                Kind = ItemKind.Clipboard,
                                Execute = () => CopyToClipboard(clipText)
                            });
                            if (++addedClips >= 3) break;
                        }
                    }
                }

                // Fallback Web Searches (exact Raycast style at bottom of list)
                string enc = Uri.EscapeDataString(q);
                _visibleItems.Add(new QuickItem
                {
                    Id = "web:google",
                    Title = $"Search Google for \"{q}\"",
                    Subtitle = "google.com",
                    TypeBadge = "Quicklink",
                    IconName = "globe",
                    Kind = ItemKind.Web,
                    Execute = () => LaunchPath($"https://www.google.com/search?q={enc}")
                });
                _visibleItems.Add(new QuickItem
                {
                    Id = "web:youtube",
                    Title = $"Search YouTube for \"{q}\"",
                    Subtitle = "youtube.com",
                    TypeBadge = "Quicklink",
                    IconName = "play",
                    Kind = ItemKind.Web,
                    Execute = () => LaunchPath($"https://www.youtube.com/results?search_query={enc}")
                });
                _visibleItems.Add(new QuickItem
                {
                    Id = "web:github",
                    Title = $"Search GitHub for \"{q}\"",
                    Subtitle = "github.com",
                    TypeBadge = "Quicklink",
                    IconName = "github",
                    Kind = ItemKind.Web,
                    Execute = () => LaunchPath($"https://github.com/search?q={enc}")
                });
            }

            _selectedIndex = 0;
            _scrollOffset = 0;
        }

        private void BuildActionsForSelection()
        {
            _currentActions.Clear();
            if (_calcActive && _selectedIndex == 0 && string.IsNullOrEmpty(_query) == false && _visibleItems.Count == 0)
            {
                string ans = _calcResult;
                _currentActions.Add(new QuickAction { Label = "Copy Answer", Shortcut = "\u21B5", Icon = "copy", Run = () => CopyToClipboard(ans) });
                return;
            }
            if (_calcActive)
            {
                string ans = _calcResult;
                _currentActions.Add(new QuickAction { Label = $"Copy Answer ({ans})", Shortcut = "Ctrl+C", Icon = "copy", Run = () => CopyToClipboard(ans) });
            }
            if (_selectedIndex >= 0 && _selectedIndex < _visibleItems.Count)
            {
                var item = _visibleItems[_selectedIndex];
                _currentActions.Add(new QuickAction
                {
                    Label = PrimaryActionLabel(item),
                    Shortcut = "\u21B5",
                    Icon = "arrow-right",
                    Run = () => ExecuteItem(item)
                });
                if (!string.IsNullOrWhiteSpace(item.TargetPath))
                {
                    string path = item.TargetPath;
                    _currentActions.Add(new QuickAction
                    {
                        Label = "Run as Administrator",
                        Shortcut = "Ctrl+Shift+\u21B5",
                        Icon = "shield",
                        Run = () => LaunchPath(path, asAdmin: true)
                    });
                    _currentActions.Add(new QuickAction
                    {
                        Label = "Show in File Explorer",
                        Shortcut = "Ctrl+E",
                        Icon = "folder",
                        Run = () => RunShell("explorer.exe", $"/select,\"{path}\"")
                    });
                    _currentActions.Add(new QuickAction
                    {
                        Label = "Copy File Path",
                        Shortcut = "Ctrl+Shift+C",
                        Icon = "copy",
                        Run = () => CopyToClipboard(path)
                    });
                }
                string titleCopy = item.Title;
                _currentActions.Add(new QuickAction
                {
                    Label = "Copy Name",
                    Shortcut = "Ctrl+C",
                    Icon = "copy",
                    Run = () => CopyToClipboard(titleCopy)
                });
            }
            _actionIndex = 0;
        }

        private string PrimaryActionLabel(QuickItem item)
        {
            if (item == null) return _calcActive ? "Copy Answer" : "Open";
            return item.Kind switch
            {
                ItemKind.Application => "Open Application",
                ItemKind.Window => "Snap Window",
                ItemKind.Clipboard => "Copy to Clipboard",
                ItemKind.Web => "Open in Browser",
                _ => "Run Command"
            };
        }

        private void ExecuteSelection()
        {
            if (_actionsOpen && _actionIndex >= 0 && _actionIndex < _currentActions.Count)
            {
                var act = _currentActions[_actionIndex];
                HidePalette();
                act.Run?.Invoke();
                return;
            }
            if (_calcActive && (_visibleItems.Count == 0 || _selectedIndex < 0))
            {
                CopyToClipboard(_calcResult);
                HidePalette();
                return;
            }
            if (_selectedIndex >= 0 && _selectedIndex < _visibleItems.Count)
            {
                ExecuteItem(_visibleItems[_selectedIndex]);
            }
            else if (_calcActive)
            {
                CopyToClipboard(_calcResult);
                HidePalette();
            }
        }

        private void ExecuteItem(QuickItem item)
        {
            if (item == null) return;
            lock (_catalog)
            {
                _launchCounts.TryGetValue(item.Id, out int c);
                _launchCounts[item.Id] = c + 1;
                RebuildCatalogUtf8Locked();
            }
            HidePalette();
            try { item.Execute?.Invoke(); } catch { }
        }

        private void SnapPreviousWindow(float nx, float ny, float nw, float nh)
        {
            IntPtr hwnd = _prevForegroundHwnd;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
            try
            {
                Screen scr = Screen.FromHandle(hwnd) ?? Screen.PrimaryScreen;
                Rectangle wa = scr.WorkingArea;
                ShowWindow(hwnd, 9); // SW_RESTORE
                int x = wa.X + (int)MathF.Round(nx * wa.Width);
                int y = wa.Y + (int)MathF.Round(ny * wa.Height);
                int w = Math.Max(200, (int)MathF.Round(nw * wa.Width));
                int h = Math.Max(140, (int)MathF.Round(nh * wa.Height));
                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0004);
            }
            catch { }
        }

        private static void LaunchPath(string path, bool asAdmin = false)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo(path) { UseShellExecute = true };
                    if (asAdmin) psi.Verb = "runas";
                    Process.Start(psi);
                }
                catch { }
            });
        }

        private static void RunShell(string file, string args)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); } catch { }
            });
        }

        private static void CopyToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                var th = new System.Threading.Thread(() => { try { Clipboard.SetText(text); } catch { } });
                th.SetApartmentState(System.Threading.ApartmentState.STA);
                th.Start();
                th.Join(400);
            }
            catch { }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                if (_actionsOpen) { _actionsOpen = false; RenderNow(); return true; }
                if (_query.Length > 0) { _query = ""; RecomputeResults(); RenderNow(); return true; }
                HidePalette();
                return true;
            }
            if (keyData == (Keys.Control | Keys.K))
            {
                _actionsOpen = !_actionsOpen;
                if (_actionsOpen) BuildActionsForSelection();
                RenderNow();
                return true;
            }
            if (keyData == Keys.Down)
            {
                if (_actionsOpen)
                {
                    if (_currentActions.Count > 0) _actionIndex = (_actionIndex + 1) % _currentActions.Count;
                }
                else if (_visibleItems.Count > 0)
                {
                    _selectedIndex = (_selectedIndex + 1) % _visibleItems.Count;
                    EnsureSelectedVisible();
                }
                RenderNow();
                return true;
            }
            if (keyData == Keys.Up)
            {
                if (_actionsOpen)
                {
                    if (_currentActions.Count > 0) _actionIndex = (_actionIndex - 1 + _currentActions.Count) % _currentActions.Count;
                }
                else if (_visibleItems.Count > 0)
                {
                    _selectedIndex = (_selectedIndex - 1 + _visibleItems.Count) % _visibleItems.Count;
                    EnsureSelectedVisible();
                }
                RenderNow();
                return true;
            }
            if (keyData == Keys.Enter)
            {
                ExecuteSelection();
                return true;
            }
            if (keyData == Keys.Back)
            {
                if (_query.Length > 0)
                {
                    _query = _query.Substring(0, _query.Length - 1);
                    _actionsOpen = false;
                    RecomputeResults();
                    RenderNow();
                }
                return true;
            }
            if (keyData == (Keys.Control | Keys.Back))
            {
                if (_query.Length > 0)
                {
                    int sp = _query.TrimEnd().LastIndexOf(' ');
                    _query = sp >= 0 ? _query.Substring(0, sp + 1) : "";
                    _actionsOpen = false;
                    RecomputeResults();
                    RenderNow();
                }
                return true;
            }
            if (keyData == (Keys.Control | Keys.V))
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string clip = Clipboard.GetText().Replace('\r', ' ').Replace('\n', ' ');
                        _query += clip;
                        if (_query.Length > 120) _query = _query.Substring(0, 120);
                        RecomputeResults();
                        RenderNow();
                    }
                }
                catch { }
                return true;
            }
            if (keyData == (Keys.Control | Keys.C) && _calcActive)
            {
                CopyToClipboard(_calcResult);
                HidePalette();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (!char.IsControl(e.KeyChar))
            {
                if (_query.Length < 120)
                {
                    _query += e.KeyChar;
                    _actionsOpen = false;
                    _caretOn = true;
                    RecomputeResults();
                    RenderNow();
                }
                e.Handled = true;
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int maxVis = MaxVisibleRows();
            int maxScroll = Math.Max(0, _visibleItems.Count - maxVis);
            _scrollOffset = Math.Clamp(_scrollOffset + (e.Delta > 0 ? -1 : 1), 0, maxScroll);
            RenderNow();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X / _uiScale;
            _mouseY = e.Y / _uiScale;
            RenderNow();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _mouseX = e.X / _uiScale;
            _mouseY = e.Y / _uiScale;
            if (_renderer.DispatchClick(_mouseX, _mouseY)) RenderNow();
        }

        private int MaxVisibleRows()
        {
            float avail = BaseH - SearchBarH - FooterH - 28.0f - (_calcActive ? (CalcCardH + 10.0f) : 0.0f);
            return Math.Max(3, (int)MathF.Floor(avail / RowH));
        }

        private void EnsureSelectedVisible()
        {
            int maxVis = MaxVisibleRows();
            if (_selectedIndex < _scrollOffset) _scrollOffset = _selectedIndex;
            else if (_selectedIndex >= _scrollOffset + maxVis) _scrollOffset = _selectedIndex - maxVis + 1;
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, _uiScale)) return;
            _renderer.ClearHitRegions();

            float lw = Width / _uiScale;
            float lh = Height / _uiScale;
            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            bool light = theme.IsLight;

            // 1. Raycast-exact rounded floating shell following OpenPixel's active theme
            var shell = new RectangleF(0.5f, 0.5f, lw - 1.0f, lh - 1.0f);
            bool drewGlass = false;
            if (_state.Settings.Theme is SurfaceTheme.LiquidGlass or SurfaceTheme.CandyGlass or SurfaceTheme.Acrylic)
            {
                using var clipPath = RoundedPath(shell, 16.0f);
                var clipState = _renderer.G.Save();
                _renderer.G.SetClip(clipPath, CombineMode.Replace);
                drewGlass = _renderer.RenderLiquidGlassBackdrop(Bounds, 0, 0, lw, lh,
                    Math.Clamp(_state.Settings.GlassBlurRadius, 12.0f, 34.0f),
                    _state.Settings.Theme, cornerRadiusPx: 16.0f * _uiScale, cornerSheen: 0.0f);
                if (drewGlass)
                {
                    Color scrim = _state.Settings.Theme switch
                    {
                        SurfaceTheme.CandyGlass => Color.FromArgb(165, 38, 14, 32),
                        SurfaceTheme.Acrylic    => Color.FromArgb(185, 22, 24, 30),
                        _                       => Color.FromArgb(172, 16, 17, 22)
                    };
                    _renderer.FillRoundedRect(shell, 16.0f, scrim);
                }
                _renderer.G.Restore(clipState);
            }
            if (!drewGlass)
            {
                Color bg = theme.IsGlass ? Color.FromArgb(246, 20, 20, 24) : Color.FromArgb(248, theme.Fill.R, theme.Fill.G, theme.Fill.B);
                _renderer.FillRoundedRect(shell, 16.0f, bg);
            }

            Color borderCol = light ? Color.FromArgb(46, 12, 12, 14) : Color.FromArgb(52, 255, 255, 255);
            Color dividerCol = light ? Color.FromArgb(28, 12, 12, 14) : Color.FromArgb(28, 255, 255, 255);
            Color textPrimary = light ? Color.FromArgb(255, 18, 18, 22) : Color.FromArgb(255, 244, 244, 248);
            Color textMuted = light ? Color.FromArgb(255, 96, 98, 106) : Color.FromArgb(255, 146, 148, 158);
            Color textFaint = light ? Color.FromArgb(255, 136, 138, 146) : Color.FromArgb(255, 102, 104, 114);
            _renderer.DrawRoundedRect(shell, 16.0f, borderCol, 1.0f);

            // 2. Raycast Top Search Bar (56px)
            float searchX = 20.0f;
            var queryRect = new RectangleF(searchX, 0.0f, lw - 120.0f, SearchBarH);
            if (string.IsNullOrEmpty(_query))
            {
                _renderer.DrawTextStr("Search for apps and commands...", queryRect, 15.5f, false, textFaint);
                if (_caretOn)
                    _renderer.FillRoundedRect(new RectangleF(searchX, 17.0f, 1.8f, 22.0f), 1.0f, theme.Accent);
            }
            else
            {
                _renderer.DrawTextStr(_query, queryRect, 15.5f, false, textPrimary);
                if (_caretOn)
                {
                    float tw = MeasureTextW(_query, 15.5f, false);
                    float cx = Math.Min(queryRect.Right - 4.0f, searchX + tw + 1.0f);
                    _renderer.FillRoundedRect(new RectangleF(cx, 17.0f, 1.8f, 22.0f), 1.0f, theme.Accent);
                }
                // Clear query pill
                var clrR = new RectangleF(lw - 74.0f, 16.0f, 54.0f, 24.0f);
                _renderer.FillRoundedRect(clrR, 6.0f, Color.FromArgb(22, textPrimary.R, textPrimary.G, textPrimary.B));
                _renderer.DrawTextStr("Clear", clrR, 9.2f, true, textMuted, hAlign: StringAlignment.Center);
                _renderer.AddHitRegion("qs-clear", clrR, () => { _query = ""; RecomputeResults(); RenderNow(); });
            }

            _renderer.DrawLine(1.0f, SearchBarH, lw - 1.0f, SearchBarH, dividerCol, 1.0f);

            // 3. Content Area: Optional Raycast Split Calculator Card + Grouped Results List
            float cy = SearchBarH + 10.0f;
            if (_calcActive)
            {
                var calcCard = new RectangleF(12.0f, cy, lw - 24.0f, CalcCardH);
                Color cardBg = light ? Color.FromArgb(20, 12, 12, 14) : Color.FromArgb(24, 255, 255, 255);
                _renderer.FillRoundedRect(calcCard, 11.0f, cardBg);
                _renderer.DrawRoundedRect(calcCard, 11.0f, Color.FromArgb(36, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.0f);

                float midX = calcCard.X + calcCard.Width * 0.5f;
                // Left side: Expression
                _renderer.DrawTextStr(_query.Trim(), new RectangleF(calcCard.X + 16.0f, calcCard.Y + 14.0f, calcCard.Width * 0.44f, 36.0f),
                    17.5f, true, textPrimary, mono: true, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr("Expression", new RectangleF(calcCard.X + 16.0f, calcCard.Y + 54.0f, calcCard.Width * 0.44f, 18.0f),
                    9.4f, false, textMuted, hAlign: StringAlignment.Center);

                // Center Raycast arrow badge
                _renderer.DrawTextStr("\u2192", new RectangleF(midX - 18.0f, calcCard.Y + 22.0f, 36.0f, 34.0f),
                    17.0f, true, textFaint, hAlign: StringAlignment.Center);

                // Right side: Evaluated answer
                _renderer.DrawTextStr(_calcResult, new RectangleF(midX + 16.0f, calcCard.Y + 14.0f, calcCard.Width * 0.44f, 36.0f),
                    19.5f, true, theme.Accent, mono: true, hAlign: StringAlignment.Center);
                _renderer.DrawTextStr($"{_calcLabel} \u00B7 Click or Ctrl+C to copy",
                    new RectangleF(midX + 16.0f, calcCard.Y + 54.0f, calcCard.Width * 0.44f, 18.0f),
                    9.4f, false, textMuted, hAlign: StringAlignment.Center);

                string capturedAns = _calcResult;
                _renderer.AddHitRegion("qs-calc", calcCard, () => { CopyToClipboard(capturedAns); HidePalette(); });
                cy += CalcCardH + 10.0f;
            }

            // Section header
            string secTitle = string.IsNullOrEmpty(_query) ? "Suggestions" : "Results";
            _renderer.DrawTextStr(secTitle, new RectangleF(20.0f, cy, lw - 40.0f, 18.0f), 9.6f, true, textFaint);
            cy += 22.0f;

            int maxVis = MaxVisibleRows();
            int endIdx = Math.Min(_visibleItems.Count, _scrollOffset + maxVis);
            for (int i = _scrollOffset; i < endIdx; ++i)
            {
                var item = _visibleItems[i];
                var rowRect = new RectangleF(10.0f, cy, lw - 20.0f, RowH);
                bool sel = i == _selectedIndex;
                bool hov = _renderer.IsHovered(rowRect, _mouseX, _mouseY);

                if (sel)
                {
                    Color selFill = light ? Color.FromArgb(30, 12, 12, 14) : Color.FromArgb(36, 255, 255, 255);
                    _renderer.FillRoundedRect(rowRect, 8.0f, selFill);
                }
                else if (hov)
                {
                    Color hovFill = light ? Color.FromArgb(14, 12, 12, 14) : Color.FromArgb(16, 255, 255, 255);
                    _renderer.FillRoundedRect(rowRect, 8.0f, hovFill);
                }

                // Left 22x22 icon (OpenPixel logo, real app icon, or crisp vector icon)
                var iconRect = new RectangleF(rowRect.X + 10.0f, rowRect.Y + (RowH - 22.0f) * 0.5f, 22.0f, 22.0f);
                if (item.UseBrandLogo)
                {
                    _renderer.FillRoundedRect(iconRect, 6.0f, Color.FromArgb(light ? 24 : 46, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                    _renderer.DrawRoundedRect(iconRect, 6.0f, Color.FromArgb(90, 255, 255, 255), 0.8f);
                    _renderer.DrawLucideIcon("sparkles", iconRect.X + 11.0f, iconRect.Y + 11.0f, 13.0f,
                        light ? theme.TextPrimary : Color.FromArgb(255, 246, 248, 255), 1.8f);
                }
                else if (item.Kind == ItemKind.Application && !string.IsNullOrEmpty(item.TargetPath))
                {
                    Bitmap ico = AppIcons.ForShortcut(item.TargetPath);
                    if (ico != null)
                    {
                        _renderer.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        try { _renderer.G.DrawImage(ico, iconRect); } catch { }
                    }
                    else
                    {
                        _renderer.FillRoundedRect(iconRect, 5.0f, Color.FromArgb(34, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                        _renderer.DrawLucideIcon("app-window", iconRect.X + 11.0f, iconRect.Y + 11.0f, 13.0f, theme.Accent, 1.7f);
                    }
                }
                else
                {
                    Color badgeTint = item.Kind switch
                    {
                        ItemKind.Window    => Color.FromArgb(255, 168, 120, 255),
                        ItemKind.System    => Color.FromArgb(255, 255, 159, 64),
                        ItemKind.Clipboard => Color.FromArgb(255, 48, 209, 88),
                        ItemKind.Web       => Color.FromArgb(255, 64, 156, 255),
                        _                  => theme.Accent
                    };
                    _renderer.FillRoundedRect(iconRect, 6.0f, Color.FromArgb(36, badgeTint.R, badgeTint.G, badgeTint.B));
                    _renderer.DrawLucideIcon(item.IconName, iconRect.X + 11.0f, iconRect.Y + 11.0f, 12.5f, badgeTint, 1.75f);
                }

                // Raycast single-line Title + muted inline Subtitle
                float titleX = iconRect.Right + 11.0f;
                float badgeW = 92.0f;
                float maxTextW = rowRect.Right - badgeW - titleX - 10.0f;
                float titleW = Math.Min(maxTextW, MeasureTextW(item.Title, 11.4f, true) + 6.0f);
                _renderer.DrawTextStr(item.Title, new RectangleF(titleX, rowRect.Y, titleW, RowH), 11.4f, true, textPrimary);

                if (!string.IsNullOrEmpty(item.Subtitle) && maxTextW - titleW > 40.0f)
                {
                    _renderer.DrawTextStr(item.Subtitle, new RectangleF(titleX + titleW + 6.0f, rowRect.Y, maxTextW - titleW - 6.0f, RowH),
                        10.2f, false, textMuted);
                }

                // Right-aligned type badge
                _renderer.DrawTextStr(item.TypeBadge, new RectangleF(rowRect.Right - badgeW - 10.0f, rowRect.Y, badgeW, RowH),
                    9.8f, false, textFaint, hAlign: StringAlignment.Far);

                int capIdx = i;
                QuickItem capItem = item;
                _renderer.AddHitRegion($"qs-row-{i}", rowRect, () =>
                {
                    _selectedIndex = capIdx;
                    ExecuteItem(capItem);
                });

                cy += RowH;
            }

            // 4. Bottom Raycast Action Bar (38px) — OpenPixel logo on left, Primary + Ctrl+K Actions on right
            float footY = lh - FooterH;
            _renderer.DrawLine(1.0f, footY, lw - 1.0f, footY, dividerCol, 1.0f);

            var brandR = new RectangleF(14.0f, footY + 9.0f, 20.0f, 20.0f);
            _renderer.FillRoundedRect(brandR, 5.5f, Color.FromArgb(light ? 24 : 46, theme.Accent.R, theme.Accent.G, theme.Accent.B));
            _renderer.DrawRoundedRect(brandR, 5.5f, Color.FromArgb(88, 255, 255, 255), 0.8f);
            _renderer.DrawLucideIcon("sparkles", brandR.X + 10.0f, brandR.Y + 10.0f, 12.0f,
                light ? theme.TextPrimary : Color.FromArgb(255, 246, 248, 255), 1.8f);
            string footCtx = _calcActive ? "Quick Start \u00B7 Calculator" : "Quick Start";
            _renderer.DrawTextStr(footCtx, new RectangleF(brandR.Right + 8.0f, footY, 220.0f, FooterH), 10.0f, true, textMuted);

            // Right side: [Primary Action] [↵]  |  Actions [Ctrl] [K]
            QuickItem selItem = (_selectedIndex >= 0 && _selectedIndex < _visibleItems.Count) ? _visibleItems[_selectedIndex] : null;
            string primLabel = PrimaryActionLabel(selItem);

            float rx = lw - 14.0f;
            rx = DrawKeycap(rx, footY + 9.0f, "K", light, textPrimary);
            rx = DrawKeycap(rx - 4.0f, footY + 9.0f, "Ctrl", light, textPrimary);
            float actLblW = MeasureTextW("Actions", 10.0f, false) + 8.0f;
            var actBtnRect = new RectangleF(rx - actLblW - 6.0f, footY + 4.0f, lw - 10.0f - (rx - actLblW - 6.0f), FooterH - 8.0f);
            _renderer.DrawTextStr("Actions", new RectangleF(rx - actLblW - 4.0f, footY, actLblW, FooterH), 10.0f, false, textMuted, hAlign: StringAlignment.Far);
            _renderer.AddHitRegion("qs-actions-btn", actBtnRect, () =>
            {
                _actionsOpen = !_actionsOpen;
                if (_actionsOpen) BuildActionsForSelection();
                RenderNow();
            });

            rx = rx - actLblW - 14.0f;
            _renderer.DrawLine(rx, footY + 11.0f, rx, footY + FooterH - 11.0f, dividerCol, 1.0f);
            rx -= 10.0f;

            rx = DrawKeycap(rx, footY + 9.0f, "\u21B5", light, textPrimary);
            float primW = MeasureTextW(primLabel, 10.2f, true) + 8.0f;
            var primRect = new RectangleF(rx - primW - 4.0f, footY, primW, FooterH);
            _renderer.DrawTextStr(primLabel, primRect, 10.2f, true, textPrimary, hAlign: StringAlignment.Far);
            _renderer.AddHitRegion("qs-primary-btn", new RectangleF(primRect.X, footY + 4.0f, primW + 32.0f, FooterH - 8.0f), ExecuteSelection);

            // 5. Raycast Ctrl+K Floating Action Panel Overlay
            if (_actionsOpen && _currentActions.Count > 0)
            {
                float apW = 286.0f;
                float apRowH = 34.0f;
                float apH = _currentActions.Count * apRowH + 16.0f;
                var apRect = new RectangleF(lw - apW - 12.0f, footY - apH - 8.0f, apW, apH);
                Color apBg = light ? Color.FromArgb(250, 246, 246, 250) : Color.FromArgb(250, 28, 29, 34);
                _renderer.FillRoundedRect(apRect, 12.0f, apBg);
                _renderer.DrawRoundedRect(apRect, 12.0f, borderCol, 1.0f);

                float ay = apRect.Y + 8.0f;
                for (int i = 0; i < _currentActions.Count; ++i)
                {
                    var a = _currentActions[i];
                    var ar = new RectangleF(apRect.X + 6.0f, ay, apRect.Width - 12.0f, apRowH);
                    if (i == _actionIndex)
                        _renderer.FillRoundedRect(ar, 7.0f, light ? Color.FromArgb(28, 12, 12, 14) : Color.FromArgb(36, 255, 255, 255));
                    _renderer.DrawLucideIcon(a.Icon, ar.X + 16.0f, ar.Y + apRowH * 0.5f, 12.5f, textMuted, 1.7f);
                    _renderer.DrawTextStr(a.Label, new RectangleF(ar.X + 32.0f, ar.Y, ar.Width - 100.0f, apRowH), 10.2f, i == _actionIndex, textPrimary);
                    _renderer.DrawTextStr(a.Shortcut, new RectangleF(ar.Right - 68.0f, ar.Y, 60.0f, apRowH), 9.0f, false, textFaint, mono: true, hAlign: StringAlignment.Far);
                    int capA = i;
                    _renderer.AddHitRegion($"qs-act-{i}", ar, () =>
                    {
                        _actionIndex = capA;
                        ExecuteSelection();
                    });
                    ay += apRowH;
                }
            }

            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        private float MeasureTextW(string text, float size, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return 0.0f;
            try
            {
                var f = UiFonts.Get(size, bold);
                return _renderer.G.MeasureString(text, f, new PointF(0, 0), StringFormat.GenericTypographic).Width;
            }
            catch { return text.Length * size * 0.56f; }
        }

        private float DrawKeycap(float rightX, float y, string label, bool light, Color textCol)
        {
            float w = Math.Max(22.0f, MeasureTextW(label, 9.0f, true) + 12.0f);
            var r = new RectangleF(rightX - w, y, w, 20.0f);
            Color bg = light ? Color.FromArgb(24, 12, 12, 14) : Color.FromArgb(26, 255, 255, 255);
            Color br = light ? Color.FromArgb(38, 12, 12, 14) : Color.FromArgb(40, 255, 255, 255);
            _renderer.FillRoundedRect(r, 5.0f, bg);
            _renderer.DrawRoundedRect(r, 5.0f, br, 1.0f);
            _renderer.DrawTextStr(label, r, 9.0f, true, textCol, mono: true, hAlign: StringAlignment.Center);
            return r.X;
        }

        private static GraphicsPath RoundedPath(RectangleF r, float rad)
        {
            float d = Math.Min(rad * 2.0f, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _caretTimer.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
