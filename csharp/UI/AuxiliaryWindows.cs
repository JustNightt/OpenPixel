using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;
using SkiaSharp;

namespace OpenPixel.UI
{
    // ========================================================================
    // Auxiliary window manager.
    //   1. Desktop widgets (desktop-layer hosted, per-type renderers)
    //   2. Live .mp4/.mkv video wallpaper (Media Foundation decode)
    //   3. Bottom notch taskbar (real icons, tray, status cluster)
    //   4. Detachable drawers (lyrics, stream chat, no-focus web)
    // ========================================================================
    public static class AuxiliaryWindows
    {
        private static readonly List<DesktopWidgetForm> _widgets = new();
        private static LiveVideoWallpaperForm _wallpaperForm;
        private static BottomTaskbarForm _taskbarForm;
        private static DrawerForm _lyricsDrawer;
        private static DrawerForm _chatDrawer;
        private static WebViewWindow _webWindow;
        private static string _lastWallpaperKey = "";
        private static string _lastWallpaperStamp = "";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, System.Text.StringBuilder pvParam, uint fWinIni);

        public static IReadOnlyList<DesktopWidgetForm> ActiveWidgets => _widgets;
        public static LiveVideoWallpaperForm WallpaperForm => _wallpaperForm;

        public static bool TryGetWallpaperColor(out Color color)
        {
            color = Color.Black;
            LiveVideoWallpaperForm form = _wallpaperForm;
            if (form == null || form.IsDisposed) return false;
            return form.TryGetAverageColor(out color);
        }

        public static bool IsDesktopWidgetPinned(GlobalAppState state, WidgetType type)
        {
            if (_widgets.Exists(w => !w.IsDisposed && w.WidgetType == type)) return true;
            return state?.Settings?.PinnedWidgets != null && state.Settings.PinnedWidgets.Exists(p => p != null && p.Type == (int)type);
        }

        public static void ApplyDayClockSettings(GlobalAppState state)
        {
            if (state == null) return;
            int scale = Math.Clamp(state.Settings.DayClockScalePercent, 50, 200);
            var rec = state.Settings.PinnedWidgets?.Find(p => p != null && p.Type == (int)WidgetType.DayClock);
            if (rec != null) rec.ScalePercent = scale;
            Color widgetCol = Color.FromArgb(state.Settings.DayClockAccentColorArgb);
            foreach (var form in _widgets)
            {
                if (form == null || form.IsDisposed) continue;
                form.CustomAccent = widgetCol;
                if (form.WidgetType == WidgetType.DayClock && form.ScalePercent != scale)
                    form.ApplyScale(scale);
                form.RenderNow();
            }
        }

        private static readonly Dictionary<WidgetType, WidgetPinRecord> _lastWidgetLayout = new();

        public static bool HasDesktopWidget(WidgetType type) => _widgets.Exists(w => !w.IsDisposed && w.WidgetType == type);

        // One short note, used wherever a battery widget is picked on a machine that has none.
        public static void ShowNoBatteryNote(GlobalAppState state)
        {
            if (state == null) return;
            lock (state.SyncRoot)
            {
                state.ToastPopupType = TopPopupType.Notice;
                state.ToastTitle = "This PC has no battery";
                state.ToastSubtitle = "System stats added instead";
                state.ToastProgress01 = 0.0f;
                state.ToastIsReminder = false;
                state.ToastStartMs = Environment.TickCount64;
                state.ToastExpireMs = Environment.TickCount64 + 2600;
                state.ToastActive = true;
            }
            try { WindowsSystemHooks.RequestUiWake(); } catch { }
        }

        public static void ToggleDesktopWidget(GlobalAppState state, WidgetType type)
        {
            // A desktop has no battery. Say so and give the user a widget that works
            // instead of an empty card.
            if (type == WidgetType.Batteries && !WindowsSystemHooks.HasBattery)
            {
                ShowNoBatteryNote(state);
                type = WidgetType.PcStats;
            }
            DesktopWidgetForm existing = _widgets.Find(w => w.WidgetType == type);
            if (existing != null)
            {
                // Remember exact position, scale, style & per-widget color so re-enabling restores its spot!
                _lastWidgetLayout[type] = new WidgetPinRecord
                {
                    Type = (int)type,
                    X = existing.ScreenX,
                    Y = existing.ScreenY,
                    ScalePercent = existing.ScalePercent,
                    StyleMode = existing.StyleMode,
                    CustomAccentArgb = existing.CustomColorArgb != 0 ? existing.CustomColorArgb : existing.CustomAccent.ToArgb()
                };
                _widgets.Remove(existing);
                existing.Close();
                existing.Dispose();
                state.Settings.PinnedWidgets.RemoveAll(p => p.Type == (int)type);
                SaveCurrentWallpaperLayout(state);
                ConfigManager.SaveAtomic(state);
                return;
            }

            int x = 48 + _widgets.Count * 40;
            int y = 96 + _widgets.Count * 30;
            WidgetPinRecord saved = _lastWidgetLayout.TryGetValue(type, out var rec) ? rec : null;
            if (saved != null)
            {
                x = saved.X;
                y = saved.Y;
            }

            var form = new DesktopWidgetForm(state, type, x, y);
            if (saved != null)
            {
                if (saved.StyleMode != 0) form.StyleMode = saved.StyleMode;
                if (saved.ScalePercent != 100 && saved.ScalePercent >= 50) form.ApplyScale(saved.ScalePercent, keepTopLeft: true);
            }
            _widgets.Add(form);
            form.Show();
            form.AttachAndRender();
            state.Settings.PinnedWidgets.RemoveAll(p => p.Type == (int)type);
            state.Settings.PinnedWidgets.Add(new WidgetPinRecord
            {
                Type = (int)type,
                X = form.ScreenX,
                Y = form.ScreenY,
                ScalePercent = form.ScalePercent,
                StyleMode = form.StyleMode
            });
            SaveCurrentWallpaperLayout(state);
            ConfigManager.SaveAtomic(state);
        }

        // Re-creates the desktop widgets recorded in settings on launch.
        public static void RestorePinnedWidgets(GlobalAppState state)
        {
            foreach (WidgetPinRecord pin in new List<WidgetPinRecord>(state.Settings.PinnedWidgets))
            {
                if (pin == null || !Enum.IsDefined(typeof(WidgetType), pin.Type)) continue;
                WidgetType type = (WidgetType)pin.Type;
                if (_widgets.Exists(w => w.WidgetType == type)) continue;

                var form = new DesktopWidgetForm(state, type, pin.X, pin.Y);
                if (pin.StyleMode != 0) form.StyleMode = pin.StyleMode;
                if (pin.CustomAccentArgb != 0) form.CustomAccent = Color.FromArgb(pin.CustomAccentArgb);
                if (pin.ScalePercent != 100) form.ApplyScale(pin.ScalePercent, keepTopLeft: true);
                _widgets.Add(form);
                form.Show();
                form.AttachAndRender();
            }
        }

        // Puts the widgets recorded in settings on screen at their recorded spot. A config
        // profile calls this so its widget layout takes effect without a restart.
        public static void ApplyWidgetLayout(GlobalAppState state)
        {
            if (state?.Settings?.PinnedWidgets == null) return;
            ApplySavedWidgetRecords(state, new List<WidgetPinRecord>(state.Settings.PinnedWidgets));
            SaveCurrentWallpaperLayout(state);
            ForceRepaintAllWidgets();
            WindowsSystemHooks.RequestUiWake();
        }

        public static void NotifyWidgetLayoutChanged(GlobalAppState state, DesktopWidgetForm form)
        {
            WidgetPinRecord record = state.Settings.PinnedWidgets.Find(p => p.Type == (int)form.WidgetType);
            if (record == null)
            {
                record = new WidgetPinRecord { Type = (int)form.WidgetType };
                state.Settings.PinnedWidgets.Add(record);
            }
            record.X = form.ScreenX;
            record.Y = form.ScreenY;
            record.ScalePercent = form.ScalePercent;
            record.StyleMode = form.StyleMode;
            record.CustomAccentArgb = form.CustomAccent.ToArgb();
            SaveCurrentWallpaperLayout(state);
        }

        public static void ForceRepaintAllWidgets(GlobalAppState state = null)
        {
            if (state != null) SaveCurrentWallpaperLayout(state);
            for (int i = _widgets.Count - 1; i >= 0; --i)
            {
                DesktopWidgetForm w = _widgets[i];
                if (w.IsDisposed) { _widgets.RemoveAt(i); continue; }
                if (w.Visible) w.ForceRenderNow();
            }
            if (_taskbarForm != null && !_taskbarForm.IsDisposed && _taskbarForm.Visible)
                _taskbarForm.RenderNow();
        }

        private static (string Key, string Stamp) GetCurrentWallpaperIdentity(GlobalAppState state)
        {
            if (state?.Settings?.LiveVideoWallpaperEnabled == true && !string.IsNullOrWhiteSpace(state.Settings.LiveVideoWallpaperPath))
            {
                string vp = state.Settings.LiveVideoWallpaperPath.Trim();
                return ("video:" + vp, "video:" + vp);
            }
            string path = "";
            try
            {
                var sb = new System.Text.StringBuilder(520);
                if (SystemParametersInfoW(0x0073, (uint)sb.Capacity, sb, 0))
                    path = sb.ToString().TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    string transcoded = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                    if (File.Exists(transcoded)) path = transcoded;
                }
            }
            catch { }
            if (string.IsNullOrWhiteSpace(path)) return ("", "");
            long ticks = 0;
            try { if (File.Exists(path)) ticks = File.GetLastWriteTimeUtc(path).Ticks; } catch { }
            // Key distinguishes distinct wallpaper files; if Windows only exposes TranscodedWallpaper, include ticks
            string key = path.EndsWith("TranscodedWallpaper", StringComparison.OrdinalIgnoreCase)
                ? path + "#" + ticks
                : path;
            return (key, path + "#" + ticks);
        }

        private static void SaveCurrentWallpaperLayout(GlobalAppState state)
        {
            if (state == null || !state.Settings.PerWallpaperWidgetLayouts) return;
            var (key, _) = GetCurrentWallpaperIdentity(state);
            if (string.IsNullOrWhiteSpace(key)) return;
            state.Settings.WallpaperLayouts ??= new Dictionary<string, WallpaperLayoutProfile>(StringComparer.OrdinalIgnoreCase);
            var copy = new List<WidgetPinRecord>();
            foreach (var p in state.Settings.PinnedWidgets)
            {
                if (p == null) continue;
                copy.Add(new WidgetPinRecord
                {
                    Type = p.Type,
                    X = p.X,
                    Y = p.Y,
                    ScalePercent = p.ScalePercent,
                    StyleMode = p.StyleMode,
                    CustomAccentArgb = p.CustomAccentArgb
                });
            }
            state.Settings.WallpaperLayouts[key] = new WallpaperLayoutProfile
            {
                Theme = state.Settings.Theme,
                PinnedWidgets = copy
            };
        }

        public static void SyncWallpaperChangeIfNeeded(GlobalAppState state, bool force = false)
        {
            if (state == null) return;
            var (key, stamp) = GetCurrentWallpaperIdentity(state);
            if (string.IsNullOrEmpty(stamp)) return;

            if (string.IsNullOrEmpty(_lastWallpaperStamp))
            {
                _lastWallpaperKey = key;
                _lastWallpaperStamp = stamp;
                return;
            }

            bool stampChanged = !string.Equals(stamp, _lastWallpaperStamp, StringComparison.OrdinalIgnoreCase);
            if (!stampChanged && !force) return;

            string prevKey = _lastWallpaperKey;
            _lastWallpaperKey = key;
            _lastWallpaperStamp = stamp;

            // Always invalidate Skia wallpaper glass cache so every widget re-syncs immediately
            SkiaLiquidGlass.InvalidateWallpaperCache();

            // Per-wallpaper widget positions & theme
            if (state.Settings.PerWallpaperWidgetLayouts &&
                !string.IsNullOrEmpty(prevKey) &&
                !string.Equals(prevKey, key, StringComparison.OrdinalIgnoreCase))
            {
                state.Settings.WallpaperLayouts ??= new Dictionary<string, WallpaperLayoutProfile>(StringComparer.OrdinalIgnoreCase);
                // Save outgoing wallpaper layout
                var outCopy = new List<WidgetPinRecord>();
                foreach (var p in state.Settings.PinnedWidgets)
                {
                    if (p == null) continue;
                    outCopy.Add(new WidgetPinRecord
                    {
                        Type = p.Type,
                        X = p.X,
                        Y = p.Y,
                        ScalePercent = p.ScalePercent,
                        StyleMode = p.StyleMode,
                        CustomAccentArgb = p.CustomAccentArgb
                    });
                }
                state.Settings.WallpaperLayouts[prevKey] = new WallpaperLayoutProfile
                {
                    Theme = state.Settings.Theme,
                    PinnedWidgets = outCopy
                };

                // Restore incoming wallpaper layout if previously saved
                if (state.Settings.WallpaperLayouts.TryGetValue(key, out WallpaperLayoutProfile saved) && saved != null)
                {
                    state.Settings.Theme = saved.Theme;
                    state.SnapThemeBlend(saved.Theme);
                    if (saved.PinnedWidgets != null)
                    {
                        ApplySavedWidgetRecords(state, saved.PinnedWidgets);
                    }
                }
                ConfigManager.SaveAtomic(state);
            }

            ForceRepaintAllWidgets();
            WindowsSystemHooks.RequestUiWake();
        }

        private static void ApplySavedWidgetRecords(GlobalAppState state, List<WidgetPinRecord> records)
        {
            var wantedTypes = new HashSet<int>();
            foreach (var r in records) if (r != null) wantedTypes.Add(r.Type);

            // Remove widgets not in the saved layout
            for (int i = _widgets.Count - 1; i >= 0; --i)
            {
                var w = _widgets[i];
                if (w.IsDisposed || !wantedTypes.Contains((int)w.WidgetType))
                {
                    _widgets.RemoveAt(i);
                    try { w.Close(); w.Dispose(); } catch { }
                }
            }

            state.Settings.PinnedWidgets.Clear();
            foreach (var rec in records)
            {
                if (rec == null || !Enum.IsDefined(typeof(WidgetType), rec.Type)) continue;
                WidgetType wt = (WidgetType)rec.Type;
                state.Settings.PinnedWidgets.Add(new WidgetPinRecord
                {
                    Type = rec.Type,
                    X = rec.X,
                    Y = rec.Y,
                    ScalePercent = rec.ScalePercent,
                    StyleMode = rec.StyleMode,
                    CustomAccentArgb = rec.CustomAccentArgb
                });

                var existing = _widgets.Find(w => !w.IsDisposed && w.WidgetType == wt);
                if (existing != null)
                {
                    existing.StyleMode = rec.StyleMode;
                    if (rec.CustomAccentArgb != 0) existing.CustomAccent = Color.FromArgb(rec.CustomAccentArgb);
                    existing.MoveAndScale(rec.X, rec.Y, rec.ScalePercent);
                }
                else
                {
                    var form = new DesktopWidgetForm(state, wt, rec.X, rec.Y);
                    form.StyleMode = rec.StyleMode;
                    if (rec.CustomAccentArgb != 0) form.CustomAccent = Color.FromArgb(rec.CustomAccentArgb);
                    if (rec.ScalePercent != 100) form.ApplyScale(rec.ScalePercent);
                    _widgets.Add(form);
                    form.Show();
                    form.AttachAndRender();
                }
            }
        }

        // Display mode / DPI changes re-clamp every desktop surface instead of
        // leaving widgets at stale coordinates.
        public static void HookDisplayReclamp(GlobalAppState state)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) =>
            {
                try
                {
                    foreach (DesktopWidgetForm w in _widgets)
                    {
                        if (!w.IsDisposed) w.RenderNow();
                    }
                    UpdateBottomTaskbar(state);
                }
                catch { }
            };
        }

        public static void RefreshAllDesktopWidgets(GlobalAppState state)
        {
            TelemetryHistory.Sample(state.Telemetry);
            StockQuotes.Refresh(state.Settings.StockSymbols, state);
            WeatherService.EnsureFresh(state);
            SyncWallpaperChangeIfNeeded(state);
            // Keep Claude Code session state current while its island tile is in use; a status
            // change wakes the island to repaint.
            if (state.Settings.IslandWidgets != null && state.Settings.IslandWidgets.Contains("claudecode"))
                ClaudeCodeSessions.Snapshot();

            for (int i = _widgets.Count - 1; i >= 0; --i)
            {
                DesktopWidgetForm w = _widgets[i];
                if (w.IsDisposed) { _widgets.RemoveAt(i); continue; }
                if (w.Visible) w.RefreshIfStale();
            }
        }

        public static void ClearPerWidgetColorOverrides()
        {
            foreach (DesktopWidgetForm w in _widgets)
            {
                if (!w.IsDisposed)
                {
                    w.CustomColorArgb = 0;
                    w.ForceRenderNow();
                }
            }
        }

        private static Process _wallpaperProc;
        private static string _wallpaperProcPath = "";
        private static readonly object _wallpaperLock = new();

        public static void UpdateLiveVideoWallpaper(GlobalAppState state)
        {
            if (state.Settings.LiveVideoWallpaperEnabled)
            {
                string path = state.Settings.LiveVideoWallpaperPath ?? "";
                bool hasPerMonitor = state.Settings.MonitorVideoWallpapers != null &&
                                     state.Settings.MonitorVideoWallpapers.Values.Any(v => !string.IsNullOrWhiteSpace(v) && File.Exists(v));
                bool hasDefault = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
                if (!hasDefault && !hasPerMonitor) return;

                string sig = path + "|" + (state.Settings.MonitorVideoWallpapers == null
                    ? ""
                    : string.Join(";", state.Settings.MonitorVideoWallpapers.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")));
                lock (_wallpaperLock)
                {
                    if (_wallpaperProc != null && !_wallpaperProc.HasExited &&
                        string.Equals(_wallpaperProcPath, sig, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                StopLiveVideoWallpaper();

                // Launch Live Video Wallpaper as a completely separate "OpenPlayer" process in Task Manager
                // ("OpenPlayer.exe --wallpaper <parentPid> <path>") hosting ALL active monitors cleanly!
                try
                {
                    string exe = Environment.ProcessPath;
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        string exeDir = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory;
                        string playerExe = Path.Combine(exeDir, "OpenPlayer.exe");
                        try
                        {
                            var srcInfo = new FileInfo(exe);
                            var dstInfo = File.Exists(playerExe) ? new FileInfo(playerExe) : null;
                            if (dstInfo == null || dstInfo.Length != srcInfo.Length || dstInfo.LastWriteTimeUtc != srcInfo.LastWriteTimeUtc)
                            {
                                File.Copy(exe, playerExe, overwrite: true);
                            }
                        }
                        catch
                        {
                            playerExe = exe;
                        }

                        var psi = new ProcessStartInfo(playerExe)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = false,
                            WorkingDirectory = exeDir
                        };
                        psi.ArgumentList.Add("--wallpaper");
                        psi.ArgumentList.Add(Environment.ProcessId.ToString());
                        psi.ArgumentList.Add(hasDefault ? path : state.Settings.MonitorVideoWallpapers.Values.First(v => !string.IsNullOrWhiteSpace(v) && File.Exists(v)));
                        Process proc = Process.Start(psi);
                        lock (_wallpaperLock)
                        {
                            _wallpaperProc = proc;
                            _wallpaperProcPath = sig;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ConfigManager.LogDiagnostic("live-wallpaper spawn failed: " + ex.Message);
                }
            }
            else
            {
                StopLiveVideoWallpaper();
            }
        }

        public static void StopLiveVideoWallpaper()
        {
            Process proc;
            lock (_wallpaperLock)
            {
                proc = _wallpaperProc;
                _wallpaperProc = null;
                _wallpaperProcPath = "";
            }
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited) proc.Kill();
                    proc.Dispose();
                }
                catch { }
            }
            DesktopLayer.RestoreStaticWallpaper();
            try
            {
                string frameFile = Path.Combine(ConfigManager.GetAppDataDirectory(), "live_wallpaper_frame.jpg");
                if (File.Exists(frameFile)) File.Delete(frameFile);
            }
            catch { }
            SkiaLiquidGlass.InvalidateWallpaperCache();
        }

        public static void HideWindowsNativeTaskbar()
        {
            IntPtr hTray = Win32Layered.FindWindowW("Shell_TrayWnd", null);
            if (hTray != IntPtr.Zero) Win32Layered.ShowWindow(hTray, 0); // SW_HIDE
            IntPtr hSec = Win32Layered.FindWindowW("Shell_SecondaryTrayWnd", null);
            while (hSec != IntPtr.Zero)
            {
                Win32Layered.ShowWindow(hSec, 0);
                hSec = Win32Layered.FindWindowExW(IntPtr.Zero, hSec, "Shell_SecondaryTrayWnd", null);
            }
        }

        public static void UpdateBottomTaskbar(GlobalAppState state)
        {
            if (state.Settings.BottomTaskbarEnabled)
            {
                if (_taskbarForm == null || _taskbarForm.IsDisposed)
                {
                    _taskbarForm = new BottomTaskbarForm(state);
                    SpawnTaskbarWatchdogProcess();
                }
                HideWindowsNativeTaskbar();
                _taskbarForm.Show();
                _taskbarForm.RenderNow();
            }
            else
            {
                if (_taskbarForm != null && !_taskbarForm.IsDisposed)
                {
                    _taskbarForm.Close();
                    _taskbarForm.Dispose();
                    _taskbarForm = null;
                }
                RestoreWindowsNativeTaskbar();
            }
        }

        public static void RestoreWindowsNativeTaskbar()
        {
            IntPtr hTray = Win32Layered.FindWindowW("Shell_TrayWnd", null);
            if (hTray != IntPtr.Zero) Win32Layered.ShowWindow(hTray, 5); // SW_SHOW
            IntPtr hSec = Win32Layered.FindWindowW("Shell_SecondaryTrayWnd", null);
            while (hSec != IntPtr.Zero)
            {
                Win32Layered.ShowWindow(hSec, 5);
                hSec = Win32Layered.FindWindowExW(IntPtr.Zero, hSec, "Shell_SecondaryTrayWnd", null);
            }
        }

        private static bool _watchdogSpawned;

        public static void SpawnTaskbarWatchdogProcess()
        {
            // Spawn a detached watchdog outside OpenPixel's process tree so even if
            // OpenPixel is killed via Task Manager ("End task" / "End process tree"),
            // the original Windows taskbar is immediately restored.
            if (_watchdogSpawned) return;
            _watchdogSpawned = true;
            try
            {
                string exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    int pid = Environment.ProcessId;
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"\" /b \"{exe}\" --watchdog {pid}")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });
                }
            }
            catch { }
        }

        public static void UpdateDrawers(GlobalAppState state)
        {
            if (state.LyricsDrawerVisible)
            {
                _lyricsDrawer ??= new DrawerForm(state, 0);
                _lyricsDrawer.Show();
                _lyricsDrawer.RenderNow();
            }
            else if (_lyricsDrawer != null) _lyricsDrawer.Hide();

            if (state.ChatDrawerVisible)
            {
                _chatDrawer ??= new DrawerForm(state, 1);
                _chatDrawer.Show();
                _chatDrawer.RenderNow();
            }
            else if (_chatDrawer != null) _chatDrawer.Hide();

            if (state.WebDrawerVisible)
            {
                if (_webWindow == null || _webWindow.IsDisposed) _webWindow = new WebViewWindow(state);
                _webWindow.Navigate(state.CurrentWebDrawerUrl, state.CurrentWebDrawerTitle);
                _webWindow.Present();
            }
            else if (_webWindow != null)
            {
                // Stay completely dormant (and free) when closed.
                _webWindow.Close();
                _webWindow.Dispose();
                _webWindow = null;
            }
        }

        public static void CloseAll(GlobalAppState state)
        {
            foreach (DesktopWidgetForm w in _widgets) { try { w.Close(); w.Dispose(); } catch { } }
            _widgets.Clear();
            StopLiveVideoWallpaper();
            try { _taskbarForm?.Close(); _taskbarForm?.Dispose(); } catch { }
            try { _lyricsDrawer?.Close(); _lyricsDrawer?.Dispose(); } catch { }
            try { _chatDrawer?.Close(); _chatDrawer?.Dispose(); } catch { }
            try { _webWindow?.Close(); _webWindow?.Dispose(); } catch { }
            _wallpaperForm = null;
            _taskbarForm = null;
            _lyricsDrawer = null;
            _chatDrawer = null;
            _webWindow = null;
            RestoreWindowsNativeTaskbar();
        }
    }

    // ========================================================================
    // Live video wallpaper — WebView2 Hardware Direct3D11 / DirectComposition
    // (Same GPU swapchain architecture Lively Wallpaper uses on Windows 11 24H2+
    //  so DWM composites live video reliably inside Progman behind desktop icons!)
    // ========================================================================
    public sealed class LiveVideoWallpaperForm : Form
    {
        [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);

        private readonly GlobalAppState _state;
        private readonly WebView2 _webView;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 150 };
        private readonly int _monitorIndex;
        private string _path = "";
        private string _loadedPath = "";
        private Rectangle _lastAttachedScreen;
        private bool _webReady;
        private bool _webInitStarted;
        private bool _closing;
        private bool _paused;
        private bool _lastSentPaused;

        private Screen ResolveTargetScreen()
        {
            Screen[] all = Screen.AllScreens;
            if (_monitorIndex >= 0 && _monitorIndex < all.Length) return all[_monitorIndex];
            return Screen.PrimaryScreen ?? (all.Length > 0 ? all[0] : null);
        }

        public LiveVideoWallpaperForm(GlobalAppState state, int monitorIndex = -1)
        {
            _state = state;
            _monitorIndex = monitorIndex;
            Text = "OpenPlayer";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            BackColor = Color.Black;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Rectangle scr = ResolveTargetScreen()?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            Bounds = new Rectangle(scr.Left, scr.Top, scr.Width, scr.Height);

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.Black,
                Enabled = false // strictly click-through to desktop icons
            };
            Controls.Add(_webView);

            _timer.Tick += (_, _) => StepAndRenderFrame();
            _timer.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // Non-layered WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE:
                // Chromium WebView2 creates its own native Direct3D11/DirectComposition visual!
                cp.ExStyle |= 0x00000020 | 0x00000080 | 0x08000000;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084) // WM_NCHITTEST -> HTTRANSPARENT so desktop icons stay 100% clickable
            {
                m.Result = new IntPtr(-1);
                return;
            }
            if (m.Msg == 0x007E || m.Msg == 0x001A)
            {
                DesktopLayer.Reset();
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed) DesktopLayer.Attach(Handle, asWallpaper: true, targetBounds: ResolveTargetScreen()?.Bounds);
                }));
            }
            base.WndProc(ref m);
        }

        private async void EnsureWebViewInitializedAsync()
        {
            if (_webInitStarted || IsDisposed) return;
            _webInitStarted = true;
            try
            {
                string dataFolder = Path.Combine(ConfigManager.GetAppDataDirectory(), "WebView2Wallpaper");
                Directory.CreateDirectory(dataFolder);
                // Lean Chromium flags: hardware GPU video decode only, no background networking/extensions/sync/audio
                var opts = new CoreWebView2EnvironmentOptions(
                    "--autoplay-policy=no-user-gesture-required " +
                    "--disable-features=PreloadMediaEngagementData,MediaEngagementBypassAutoplayPolicies,Translate,OptimizationHints,MediaRouter " +
                    "--disable-extensions --disable-background-networking --disable-sync --disable-default-apps " +
                    "--disable-component-update --renderer-process-limit=1 --mute-audio");
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, dataFolder, opts);
                if (IsDisposed) return;
                await _webView.EnsureCoreWebView2Async(env);
                if (IsDisposed || _webView.CoreWebView2 == null) return;

                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
                _webView.CoreWebView2.IsMuted = true;
                try { _webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; } catch { }
                _webView.CoreWebView2.WebMessageReceived += OnLiveFrameMessage;
                _webReady = true;
                ConfigManager.LogDiagnostic("live-wallpaper WebView2 DirectComposition ready");

                if (!string.IsNullOrEmpty(_path))
                    LoadVideoIntoWebView(_path);
            }
            catch (Exception ex)
            {
                // Closing the window aborts a pending init (E_ABORT); that is a normal
                // shutdown, not a fault, so it must not fill the log with errors.
                bool aborted = ex is System.Runtime.InteropServices.COMException com && (uint)com.HResult == 0x80004004;
                if (!IsDisposed && !_closing && !aborted)
                    ConfigManager.LogDiagnostic("live-wallpaper WebView2 init failed: " + ex.Message);
            }
        }

        public void UpdateSource(string path)
        {
            path ??= "";
            _path = path;
            if (!_webInitStarted && IsHandleCreated)
                EnsureWebViewInitializedAsync();
            if (_webReady && !string.Equals(_loadedPath, _path, StringComparison.OrdinalIgnoreCase))
                LoadVideoIntoWebView(_path);
        }

        private void LoadVideoIntoWebView(string path)
        {
            if (!_webReady || _webView.CoreWebView2 == null || IsDisposed) return;
            _loadedPath = path;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                _webView.CoreWebView2.NavigateToString("<html><body style='margin:0;background:#000'></body></html>");
                return;
            }
            try
            {
                string dir = Path.GetDirectoryName(path) ?? "";
                string file = Path.GetFileName(path);
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "openpixel.wallpaper", dir, CoreWebView2HostResourceAccessKind.Allow);

                string url = "https://openpixel.wallpaper/" + Uri.EscapeDataString(file);
                var s = _state.Settings;
                float hue = ((s.WallpaperHue % 360.0f) + 360.0f) % 360.0f;
                float sat = Math.Clamp(s.WallpaperSaturation, 0.0f, 200.0f);
                float bright = Math.Clamp(s.WallpaperBrightness, 20.0f, 200.0f);
                float contrast = Math.Clamp(s.WallpaperContrast, 20.0f, 200.0f);
                string filter = $"hue-rotate({hue:F0}deg) saturate({sat:F0}%) brightness({bright:F0}%) contrast({contrast:F0}%)";

                // Dual-video ping-pong buffer: standby video sits pre-decoded at t=0 in GPU VRAM and
                // crossfades seamlessly 0.14s before the active video ends -> 100% gapless infinite loop!
                string html =
                    "<!DOCTYPE html><html><head><style>" +
                    "html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;background:#000;}" +
                    $"video{{position:fixed;inset:0;width:100vw;height:100vh;object-fit:cover;display:block;filter:{filter};transition:opacity 90ms linear;}}" +
                    "#v1{z-index:2;opacity:1;}#v2{z-index:1;opacity:0;}" +
                    "</style></head><body>" +
                    $"<video id='v1' src='{url}' autoplay muted playsinline preload='auto'></video>" +
                    $"<video id='v2' src='{url}' muted playsinline preload='auto'></video>" +
                    "<script>" +
                    "let a=document.getElementById('v1'),b=document.getElementById('v2'),paused=false,swapping=false;" +
                    "a.muted=true;b.muted=true;a.play().catch(()=>{});" +
                    "function tick(){" +
                    "  if(!paused&&!swapping&&a.duration&&isFinite(a.duration)&&a.duration>0.5&&a.currentTime>=a.duration-0.14){" +
                    "    swapping=true;b.currentTime=0;b.play().catch(()=>{});" +
                    "    b.style.zIndex='3';b.style.opacity='1';" +
                    "    const prev=a;a=b;b=prev;" +
                    "    setTimeout(()=>{b.style.zIndex='1';b.style.opacity='0';b.pause();b.currentTime=0;a.style.zIndex='2';swapping=false;},110);" +
                    "  }" +
                    "  requestAnimationFrame(tick);" +
                    "}" +
                    "requestAnimationFrame(tick);" +
                    "window.__opSetPaused=function(p){paused=!!p;if(paused){a.pause();b.pause();}else{a.play().catch(()=>{});}};" +
                    "const cv=document.createElement('canvas');cv.width=480;cv.height=270;const cx=cv.getContext('2d');" +
                    "function snap(){try{if(!paused&&a.readyState>=2){cx.filter=getComputedStyle(a).filter||'none';cx.drawImage(a,0,0,480,270);const d=cv.toDataURL('image/jpeg',0.68);if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage(d);}}catch(e){}}" +
                    "setTimeout(snap,450);setInterval(snap,1200);" +
                    "</script></body></html>";

                _webView.CoreWebView2.NavigateToString(html);
                ConfigManager.LogDiagnostic($"live-wallpaper WebView2 playing: {file}");
            }
            catch (Exception ex)
            {
                ConfigManager.LogDiagnostic("live-wallpaper WebView2 load error: " + ex.Message);
            }
        }

        private void OnLiveFrameMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string msg = e.TryGetWebMessageAsString();
                if (string.IsNullOrEmpty(msg) || !msg.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)) return;
                byte[] jpg = Convert.FromBase64String(msg.Substring("data:image/jpeg;base64,".Length));
                string dir = ConfigManager.GetAppDataDirectory();
                string tmp = Path.Combine(dir, "live_wallpaper_frame.tmp");
                string dst = Path.Combine(dir, "live_wallpaper_frame.jpg");
                File.WriteAllBytes(tmp, jpg);
                File.Move(tmp, dst, overwrite: true);
            }
            catch { }
        }

        public bool TryGetAverageColor(out Color color)
        {
            color = Color.Black;
            return false;
        }

        private bool ShouldPause()
        {
            if (_state.IsFullscreenGameActive) return true;
            if (_state.Settings.PauseVideoWallpaperWhenCovered && IsCoveredByMaximizedWindow()) return true;
            if (ExternalWallpaperToolRunning()) return true;
            return false;
        }

        private bool IsCoveredByMaximizedWindow()
        {
            try
            {
                Rectangle wallMon = ResolveTargetScreen()?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                long monArea = (long)Math.Max(1, wallMon.Width) * Math.Max(1, wallMon.Height);
                uint ownPid = (uint)Environment.ProcessId;
                IntPtr cur = GetTopWindow(IntPtr.Zero);
                int guard = 0;
                while (cur != IntPtr.Zero && ++guard < 60)
                {
                    if (Win32Layered.IsWindowVisible(cur) && !IsIconic(cur))
                    {
                        bool cloaked = DwmGetWindowAttribute(cur, 14, out int cVal, sizeof(int)) == 0 && cVal != 0;
                        if (!cloaked)
                        {
                            Win32Layered.GetWindowThreadProcessId(cur, out uint pid);
                            if (pid != ownPid && pid != 0)
                            {
                                var cls = new System.Text.StringBuilder(64);
                                Win32Layered.GetClassNameW(cur, cls, cls.Capacity);
                                string cn = cls.ToString();
                                if (!cn.Equals("Progman", StringComparison.OrdinalIgnoreCase) &&
                                    !cn.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) &&
                                    !cn.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) &&
                                    !cn.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) &&
                                    !cn.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Win32Layered.GetWindowRect(cur, out var wr))
                                    {
                                        var r = Rectangle.FromLTRB(wr.left, wr.top, wr.right, wr.bottom);
                                        var inter = Rectangle.Intersect(wallMon, r);
                                        if (inter.Width > 0 && inter.Height > 0 &&
                                            (long)inter.Width * inter.Height >= (long)(monArea * 0.90))
                                            return true;
                                    }
                                }
                            }
                        }
                    }
                    cur = Win32Layered.GetWindow(cur, 2);
                }
            }
            catch { }
            return false;
        }

        private static long _externalCheckMs;
        private static bool _externalRunning;

        private static bool ExternalWallpaperToolRunning()
        {
            if (Environment.TickCount64 - _externalCheckMs < 10000) return _externalRunning;
            _externalCheckMs = Environment.TickCount64;
            _externalRunning = false;
            foreach (string name in new[] { "Lively", "livelywpf", "wallpaper32", "wallpaper64" })
            {
                try
                {
                    if (Process.GetProcessesByName(name).Length > 0) { _externalRunning = true; break; }
                }
                catch { }
            }
            return _externalRunning;
        }

        public void StepAndRenderFrame()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_webInitStarted) EnsureWebViewInitializedAsync();

            Rectangle scr = ResolveTargetScreen()?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            if (!Visible)
            {
                Show();
                DesktopLayer.Attach(Handle, asWallpaper: true, targetBounds: scr);
                _lastAttachedScreen = scr;
            }
            else if (scr != _lastAttachedScreen || Width != scr.Width || Height != scr.Height)
            {
                DesktopLayer.Attach(Handle, asWallpaper: true, targetBounds: scr);
                _lastAttachedScreen = scr;
            }

            _paused = ShouldPause();
            if (_webReady && _webView.CoreWebView2 != null && _paused != _lastSentPaused)
            {
                _lastSentPaused = _paused;
                try
                {
                    _ = _webView.CoreWebView2.ExecuteScriptAsync(_paused
                        ? "window.__opSetPaused && window.__opSetPaused(true);"
                        : "window.__opSetPaused && window.__opSetPaused(false);");
                }
                catch { }
            }
        }

        protected override void Dispose(bool disposing)
        {
            _closing = true;
            if (disposing)
            {
                _timer.Stop();
                _timer.Dispose();
                try { if (IsHandleCreated) DesktopLayer.Detach(Handle); } catch { }
                DesktopLayer.RestoreStaticWallpaper();
                try { _webView?.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Bottom notch taskbar
    // ========================================================================
    public sealed class BottomTaskbarForm : Form
    {
        private const int BarHeight = 56;
        private const int BottomMargin = 0;
        private const int FlarePad = 18;

        private const uint ABM_NEW = 0x00000000;
        private const uint ABM_REMOVE = 0x00000001;
        private const uint ABM_QUERYPOS = 0x00000002;
        private const uint ABM_SETPOS = 0x00000003;
        private const uint ABE_BOTTOM = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public Win32Layered.RECT rc;
            public int lParam;
        }

        [DllImport("shell32.dll")]
        private static extern uint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        private bool _appBarRegistered;
        private Rectangle _appBarMonitor = Rectangle.Empty;
        private float _hideSlide01;       // 0 = docked visible, 1 = slid down off-screen
        private const float TopWavePad = 8.0f;
        private float _tbScale = 1.0f;
        private float _waveX = -1000.0f;
        private float _waveAmp = 0.0f;
        private float _waveTargetAmp = 0.0f;
        private float _hideSlideTarget;

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private float _mouseX = -1000;
        private float _mouseY = -1000;

        private readonly Dictionary<string, float> _animValues = new();
        private readonly Dictionary<string, float> _animTargets = new();
        private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 12 };
        private readonly System.Windows.Forms.Timer _visibilityTimer = new() { Interval = 120 };
        private readonly System.Windows.Forms.Timer _dragHoverTimer = new() { Interval = 450 };
        private List<TaskbarApp> _cachedDockApps = new();
        private IReadOnlyList<TrayEntry> _cachedTray = Array.Empty<TrayEntry>();
        private long _lastAppsRefreshMs;
        private readonly List<(RectangleF Rect, TaskbarApp App, bool IsShowDesktop)> _dragZones = new();
        private readonly List<(RectangleF Rect, string Label, TaskbarApp App)> _hoverZones = new();
        private TaskbarApp _dragHoverApp;
        private bool _dragHoverShowDesktop;
        private StartMenuForm _startMenu;
        private TaskbarHoverPopupForm _hoverPopup;
        private TrayOverflowPopupForm _trayOverflowPopup;
        private int _chevronScreenX;
        private string _lastHoverKey = "";
        private bool _trayExpanded;
        private long _lastAnimMs;
        private long _lastPaintMs;
        private long _lastNativeHideMs;
        private bool _paintPending;
        private int _clockSecond = -1;
        private bool _forceHidden;

        private static long _netCheckMs;
        private static bool _netWired;
        private static bool _netWireless;
        private static bool _netAvailable;

        public BottomTaskbarForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            AllowDrop = true;
            StartPosition = FormStartPosition.Manual;
            Rectangle mon = TargetMonitor().Bounds;
            int initW = 560;
            Bounds = new Rectangle(mon.Left + (mon.Width - initW) / 2, mon.Bottom - BarHeight - BottomMargin, initW, BarHeight);

            _animTimer.Tick += (_, _) => StepTaskbarAnimations();
            _animTimer.Start();
            _visibilityTimer.Tick += (_, _) => TickVisibility();
            _visibilityTimer.Start();
            _dragHoverTimer.Tick += (_, _) =>
            {
                _dragHoverTimer.Stop();
                if (_dragHoverShowDesktop)
                {
                    TriggerShowDesktop();
                    _dragHoverShowDesktop = false;
                }
                else if (_dragHoverApp != null)
                {
                    TaskbarApps.Activate(_dragHoverApp);
                    _dragHoverApp = null;
                }
            };
        }

        private MonitorInfo TargetMonitor()
        {
            Screen[] screens = Screen.AllScreens;
            int idx = Math.Clamp(_state.Settings.MonitorIndex, 0, Math.Max(0, screens.Length - 1));
            Rectangle b = screens.Length > 0 ? screens[idx].Bounds : new Rectangle(0, 0, 1920, 1080);
            return new MonitorInfo { Bounds = b };
        }

        private struct MonitorInfo { public Rectangle Bounds; }

        private float Animate(string key, float target)
        {
            _animTargets[key] = target;
            if (!_animValues.TryGetValue(key, out float value))
            {
                _animValues[key] = target;
                return target;
            }
            return value;
        }

        private long _lastAnimTicks;
        private System.Windows.Forms.Timer _hoverDwellTimer;
        private string _pendingHoverKey = "";
        private string _pendingHoverLabel = "";
        private TaskbarApp _pendingHoverApp;
        private int _pendingHoverX;
        private int _pendingHoverTop;

        private void StepTaskbarAnimations()
        {
            if (IsDisposed) { _animTimer.Stop(); return; }
            long nowTicks = Stopwatch.GetTimestamp();
            float dt = _lastAnimTicks > 0
                ? Math.Clamp((float)Stopwatch.GetElapsedTime(_lastAnimTicks, nowTicks).TotalSeconds, 0.001f, 0.05f)
                : 0.016f;
            _lastAnimTicks = nowTicks;

            bool moved = false;
            // Match island.js exponential easing: v + (t - v) * (1 - exp(-dt * rate))
            float hoverAlpha = 1.0f - MathF.Exp(-dt * 14.0f);
            foreach (KeyValuePair<string, float> pair in _animTargets)
            {
                _animValues.TryGetValue(pair.Key, out float current);
                float next = current + (pair.Value - current) * hoverAlpha;
                if (MathF.Abs(next - pair.Value) < 0.004f)
                {
                    next = pair.Value;
                    if (MathF.Abs(current - pair.Value) > 0.001f) moved = true;
                }
                else moved = true;
                _animValues[pair.Key] = next;
            }

            float slideAlpha = 1.0f - MathF.Exp(-dt * 16.0f);
            float slideNext = _hideSlide01 + (_hideSlideTarget - _hideSlide01) * slideAlpha;
            if (MathF.Abs(slideNext - _hideSlideTarget) < 0.004f)
            {
                if (MathF.Abs(_hideSlide01 - _hideSlideTarget) > 0.001f) moved = true;
                slideNext = _hideSlideTarget;
            }
            else moved = true;
            _hideSlide01 = slideNext;

            // Smooth macOS dock-style top-edge wave lift & glide
            float waveAlpha = 1.0f - MathF.Exp(-dt * 14.0f);
            float nextAmp = _waveAmp + (_waveTargetAmp - _waveAmp) * waveAlpha;
            if (MathF.Abs(nextAmp - _waveTargetAmp) < 0.02f)
            {
                if (MathF.Abs(_waveAmp - _waveTargetAmp) > 0.01f) moved = true;
                nextAmp = _waveTargetAmp;
            }
            else moved = true;
            _waveAmp = nextAmp;
            if (_mouseX > 0.0f)
            {
                if (_waveX < 0.0f) _waveX = _mouseX;
                else
                {
                    float nextWx = _waveX + (_mouseX - _waveX) * (1.0f - MathF.Exp(-dt * 18.0f));
                    if (MathF.Abs(nextWx - _waveX) > 0.15f) moved = true;
                    _waveX = nextWx;
                }
            }

            int second = DateTime.Now.Second;
            if (second != _clockSecond) { _clockSecond = second; moved = true; }

            // Idle throttle: 83 Hz only while a wave/hover/slide is actually moving.
            // An idle taskbar wakes 5 times per second instead of 83, which removes
            // most of its idle CPU without changing how it feels.
            bool idleNow = !moved && !_paintPending && _mouseX < 0.0f;
            int wantedInterval = idleNow ? 200 : 12;
            if (_animTimer.Interval != wantedInterval) _animTimer.Interval = wantedInterval;

            if ((moved || _paintPending) && Stopwatch.GetElapsedTime(_lastPaintMs, nowTicks).TotalMilliseconds >= 8.0)
                RenderNow();
        }

        private void SyncAppBarReservation(bool shouldReserve)
        {
            if (!IsHandleCreated) return;
            Rectangle mon = TargetMonitor().Bounds;
            if (!shouldReserve)
            {
                if (_appBarRegistered)
                {
                    var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Handle };
                    try { SHAppBarMessage(ABM_REMOVE, ref abd); } catch { }
                    _appBarRegistered = false;
                    _appBarMonitor = Rectangle.Empty;
                }
                return;
            }

            if (_appBarRegistered && _appBarMonitor == mon) return;

            // If Windows' native taskbar is NOT auto-hidden, Windows already reserves bottom WorkingArea.
            // Registering a second AppBar on top of it stacks 48px + 56px = 104px and pushes maximized
            // windows/browser tabs way too high! Skip double-reserving when WorkingArea is already trimmed.
            Rectangle wa = (Screen.PrimaryScreen ?? Screen.FromPoint(new Point(mon.Left + 10, mon.Top + 10))).WorkingArea;
            if (!_appBarRegistered && (mon.Bottom - wa.Bottom) >= 36)
            {
                return;
            }

            var data = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                hWnd = Handle,
                uCallbackMessage = 0x8000 + 42,
                uEdge = ABE_BOTTOM,
                rc = new Win32Layered.RECT
                {
                    left = mon.Left,
                    right = mon.Right,
                    top = mon.Bottom - BarHeight,
                    bottom = mon.Bottom
                }
            };
            try
            {
                if (!_appBarRegistered)
                {
                    SHAppBarMessage(ABM_NEW, ref data);
                    _appBarRegistered = true;
                }
                SHAppBarMessage(ABM_QUERYPOS, ref data);
                data.rc.bottom = mon.Bottom;
                data.rc.top = mon.Bottom - BarHeight;
                SHAppBarMessage(ABM_SETPOS, ref data);
                _appBarMonitor = mon;
            }
            catch { }
        }

        private bool _autoHideRevealed = false;
        private long _autoHideLeaveMs = 0;

        private void TickVisibility()
        {
            if (IsDisposed) { _visibilityTimer.Stop(); return; }

            // Auto-hide needs a fast 120ms poll; a docked taskbar only needs to
            // notice fullscreen apps, so it polls 4x less often.
            int visInterval = _state.Settings.TaskbarAutoHideMaximized ? 120 : 500;
            if (_visibilityTimer.Interval != visInterval) _visibilityTimer.Interval = visInterval;

            long nowVisibleMs = Environment.TickCount64;
            if (_state.Settings.BottomTaskbarEnabled && nowVisibleMs - _lastNativeHideMs >= 1500)
            {
                _lastNativeHideMs = nowVisibleMs;
                AuxiliaryWindows.HideWindowsNativeTaskbar();
            }

            if (_state.IsFullscreenGameActive || _state.IsAnyFullscreenApp)
            {
                SyncAppBarReservation(false);
                if (Visible) Hide();
                _forceHidden = true;
                _autoHideRevealed = false;
                return;
            }

            _forceHidden = false;
            bool autoHideSetting = _state.Settings.TaskbarAutoHideMaximized;
            SyncAppBarReservation(!autoHideSetting);

            bool maximized = autoHideSetting && IsForegroundMaximized();
            if (!maximized)
            {
                _autoHideRevealed = false;
                _autoHideLeaveMs = 0;
                _hideSlideTarget = 0.0f;
                if (!Visible)
                {
                    Show();
                    RenderNow();
                }
                return;
            }

            // Debounced bottom-edge reveal: trigger at bottom 4px, hold while pointer
            // stays inside taskbar + popup zone, and wait 340ms after leaving before sliding down.
            Rectangle mon = TargetMonitor().Bounds;
            int cy = Cursor.Position.Y;
            long nowMs = Environment.TickCount64;
            bool inTrigger = cy >= mon.Bottom - 4;
            bool inKeepZone = cy >= mon.Bottom - (BarHeight + 24);

            if (inTrigger)
            {
                _autoHideRevealed = true;
                _autoHideLeaveMs = 0;
            }
            else if (_autoHideRevealed)
            {
                if (inKeepZone)
                {
                    _autoHideLeaveMs = 0;
                }
                else
                {
                    if (_autoHideLeaveMs == 0) _autoHideLeaveMs = nowMs;
                    else if (nowMs - _autoHideLeaveMs >= 340)
                    {
                        _autoHideRevealed = false;
                        _autoHideLeaveMs = 0;
                    }
                }
            }

            _hideSlideTarget = _autoHideRevealed ? 0.0f : 1.0f;
            if (!Visible && _hideSlide01 < 0.98f)
            {
                Show();
                RenderNow();
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private bool IsForegroundMaximized()
        {
            Screen mon = Screen.FromRectangle(TargetMonitor().Bounds);
            // Auto-hide when tiled/snapped windows collectively cover the taskbar's monitor
            if (WindowsSystemHooks.IsScreenCoveredByAppWindows(mon.WorkingArea)) return true;

            IntPtr fg = Win32Layered.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle || !IsWindowVisible(fg) || WindowsSystemHooks.IsCloaked(fg)) return false;
            Win32Layered.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == (uint)Environment.ProcessId) return false;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(fg, cls, cls.Capacity);
            string cname = cls.ToString();
            if (cname == "Progman" || cname == "WorkerW" || cname == "Shell_TrayWnd" ||
                cname == "Shell_SecondaryTrayWnd" || cname == "NotifyIconOverflowWindow" ||
                cname == "tooltips_class32" || cname == "Windows.UI.Core.CoreWindow")
                return false;
            // Ignore windows maximized on a DIFFERENT monitor
            Screen fgScreen = Screen.FromHandle(fg);
            if (fgScreen != null && !string.Equals(fgScreen.DeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase))
                return false;
            if (IsZoomed(fg)) return true;
            if (!Win32Layered.GetWindowRect(fg, out Win32Layered.RECT r)) return false;
            Rectangle b = mon.Bounds;
            return r.left <= b.Left + 4 && r.top <= b.Top + 4 && r.right >= b.Right - 4 && r.bottom >= b.Bottom - 4;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        private int MeasureWidth(int apps, int tray)
        {
            int width = FlarePad * 2 + 24; // concave shoulder pads + left/right inner padding
            width += 40 + 8;               // start button
            width += apps * 46;            // app slots
            if (_state.Media.HasSession) width += 62; // inline mini album art + play/pause
            width += 8 + 1 + 8;            // divider
            width += tray * 26;            // tray icons
            width += 24;                   // overflow chevron
            width += 24 + 24 + 26;         // wifi + volume + battery
            width += 8 + 74;               // tight clock block
            width += 8 + 1 + 8;            // divider
            width += 34 + 18;              // bell + show desktop strip + right padding
            return width;
        }

        private static SKPath CreateWavyBottomTaskbarSkPath(float x, float y, float w, float h, float r, float waveX, float waveAmp)
        {
            var path = new SKPath();
            float right = x + w;
            float bottom = y + h;
            float flare = Math.Clamp(FlarePad, 8.0f, 18.0f);
            float rr = Math.Clamp(r, 4.0f, MathF.Min(w * 0.25f, h * 0.45f));

            // Left outer concave shoulder -> left side -> top-left rounded corner
            path.MoveTo(x - flare, bottom);
            path.CubicTo(x - flare * 0.35f, bottom, x, bottom - flare * 0.35f, x, bottom - flare);
            path.LineTo(x, y + rr);
            path.ArcTo(new SKRect(x, y, x + rr * 2.0f, y + rr * 2.0f), 180.0f, 90.0f, false);

            // Top edge: mathematically continuous C1-smooth cubic Bezier macOS bell-curve lift under cursor
            float topStart = x + rr;
            float topEnd = right - rr;
            if (waveAmp > 0.05f && topEnd > topStart + 18.0f)
            {
                float halfSpan = MathF.Min(132.0f, (topEnd - topStart) * 0.48f);
                float clampedPeakX = Math.Clamp(waveX, topStart + 20.0f, topEnd - 20.0f);
                float wL = Math.Max(topStart, clampedPeakX - halfSpan);
                float wR = Math.Min(topEnd, clampedPeakX + halfSpan);
                float leftSpan = clampedPeakX - wL;
                float rightSpan = wR - clampedPeakX;

                // Softly taper amplitude near left/right corners so corner tangents remain seamless
                float edgeRatio = MathF.Min(leftSpan, rightSpan) / MathF.Max(1.0f, halfSpan * 0.55f);
                float amp = waveAmp * Math.Clamp(edgeRatio, 0.25f, 1.0f);
                float peakY = y - amp;

                if (wL > topStart + 0.25f)
                    path.LineTo(wL, y);

                // Smooth rising & descending cubic Beziers with horizontal tangents at base & crest
                path.CubicTo(
                    wL + leftSpan * 0.50f, y,
                    clampedPeakX - leftSpan * 0.48f, peakY,
                    clampedPeakX, peakY);
                path.CubicTo(
                    clampedPeakX + rightSpan * 0.48f, peakY,
                    wR - rightSpan * 0.50f, y,
                    wR, y);

                if (wR < topEnd - 0.25f)
                    path.LineTo(topEnd, y);
            }
            else
            {
                path.LineTo(topEnd, y);
            }

            // Top-right corner -> right side -> right outer concave shoulder -> bottom
            path.ArcTo(new SKRect(right - rr * 2.0f, y, right, y + rr * 2.0f), 270.0f, 90.0f, false);
            path.LineTo(right, bottom - flare);
            path.CubicTo(right, bottom - flare * 0.35f, right + flare * 0.35f, bottom, right + flare, bottom);
            path.Close();
            return path;
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            _lastPaintMs = Stopwatch.GetTimestamp();
            _paintPending = false;

            if (_state.IsFullscreenGameActive || _forceHidden)
            {
                if (Visible) Hide();
                return;
            }

            // Independent Taskbar Size (TaskbarSizePercent, decoupled from Notch Size) and guaranteed to fit the monitor!
            float tbScale = Math.Clamp(_state.Settings.TaskbarSizePercent / 100.0f, 0.70f, 1.30f);
            _tbScale = tbScale;

            Rectangle monitor = TargetMonitor().Bounds;
            long nowTick = Environment.TickCount64;
            int maxLogicalW = (int)MathF.Floor((monitor.Width - 16) / tbScale);
            int maxFitApps = Math.Max(3, Math.Min(16, (maxLogicalW - 430) / 46));
            if (nowTick - _lastAppsRefreshMs >= 1500 || _cachedDockApps.Count == 0 || _cachedDockApps.Count > maxFitApps)
            {
                _lastAppsRefreshMs = nowTick;
                TaskbarApps.Refresh();
                _cachedTray = TrayIcons.SnapshotEntries();
                _cachedDockApps = TaskbarApps.DockItems(maxFitApps);
            }
            IReadOnlyList<TrayEntry> tray = _cachedTray;
            int trayCount = _trayExpanded ? Math.Min(tray.Count, 12) : Math.Min(tray.Count, 4);
            List<TaskbarApp> dockApps = _cachedDockApps;

            int logicalW = MeasureWidth(dockApps.Count, trayCount);
            while (logicalW > maxLogicalW && dockApps.Count > 2)
            {
                dockApps = dockApps.GetRange(0, dockApps.Count - 1);
                logicalW = MeasureWidth(dockApps.Count, trayCount);
            }
            float logicalH = BarHeight + TopWavePad;
            int physW = Math.Min(monitor.Width - 8, (int)MathF.Round(logicalW * tbScale));
            int physH = (int)MathF.Round(logicalH * tbScale);
            int x = monitor.Left + (monitor.Width - physW) / 2;
            int slideOffset = (int)MathF.Round(_hideSlide01 * (physH + 2));
            int y = monitor.Bottom - physH - BottomMargin + slideOffset;
            var target = new Rectangle(x, y, physW, physH);
            if (Bounds != target) Bounds = target;

            if (_hideSlide01 >= 0.99f && _hideSlideTarget >= 0.99f)
            {
                if (Visible) Hide();
                return;
            }

            if (!Visible) Show();
            if (!_renderer.BeginLayeredFrame(Width, Height, tbScale)) return;
            _renderer.ClearHitRegions();
            _dragZones.Clear();
            _hoverZones.Clear();

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            var barRect = new RectangleF(FlarePad, TopWavePad, logicalW - FlarePad * 2, BarHeight);
            float notchR = Math.Min((BarHeight - 4) * 0.45f, 18.0f * Math.Clamp(_state.Settings.CornerRadiusScale, 0.4f, 1.4f));
            bool dockHovered = _mouseX >= barRect.X && _mouseX <= barRect.Right && _mouseY >= 0 && _mouseY <= logicalH;
            _waveTargetAmp = dockHovered ? 6.5f : 0.0f;

            // Flush bottom-docked upside-down notch with sub-pixel 256-level antialiased macOS top wave curve
            using SKPath skPath = CreateWavyBottomTaskbarSkPath(barRect.X, barRect.Y, barRect.Width, barRect.Height, notchR, _waveX, _waveAmp);
            Graphics g = _renderer.G;

            bool drewGlass = false;
            if (theme.IsGlass || _state.Settings.Theme == SurfaceTheme.Acrylic)
            {
                // Hold backdrop capture while hovered so dock magnification never stutters mid-animation
                drewGlass = _renderer.RenderLiquidGlassBackdrop(
                    Bounds, 0, 0, logicalW, logicalH,
                    MathF.Max(8.0f, _state.Settings.GlassBlurRadius),
                    _state.Settings.Theme,
                    notchR, FlarePad,
                    reuseWithoutCaptureMs: dockHovered ? 2000.0f : 250.0f,
                    minRefreshIntervalMs: dockHovered ? 1200.0f : 180.0f);
            }
            if (!drewGlass)
            {
                Color solidFill = _state.Settings.Theme == SurfaceTheme.CandyGlass
                    ? Color.FromArgb(240, 34, 18, 36)
                    : (theme.IsGlass ? Color.FromArgb(236, 14, 15, 20) : theme.Fill);
                using var fillBrush = new SolidBrush(solidFill);
                g.FillRectangle(fillBrush, 0, 0, logicalW, logicalH);
            }
            else if (!theme.IsLight)
            {
                // Adaptive Apple-style Liquid Glass legibility scrim over dark & bright/white windows
                _renderer.ApplyAdaptiveGlassLegibilityScrim(
                    new RectangleF(0, 0, logicalW, logicalH), 1.0f, _state.Settings.Theme, minAlpha: 96, maxAlpha: 188);
            }
            // Apply razor-smooth 256-level Skia DstIn alpha mask (zero jagged GDI+ SetClip pixels!)
            _renderer.ApplyAntialiasedSkiaPathMask(skPath);
            Color tbInk = theme.IsLight ? theme.TextPrimary : Color.FromArgb(255, 246, 246, 250);
            Color tbMuted = theme.IsLight ? theme.TextMuted : Color.FromArgb(210, 214, 218, 228);

            // Keep bar baseline steady (only icons magnify/lift so clock text & dividers never hop pixels)
            float cy = barRect.Y + barRect.Height * 0.5f;
            float cursor = FlarePad + 12.0f;

            // Start button
            var startBtn = new RectangleF(cursor, cy - 20, 40, 40);
            _hoverZones.Add((startBtn, "Start", null));
            float startHover = Animate("tb-start", _renderer.IsHovered(startBtn, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (startHover > 0.01f)
                _renderer.FillRoundedRect(startBtn, 10, Color.FromArgb((int)(40 * startHover), 255, 255, 255));
            _renderer.DrawLucideIcon("layout-grid", startBtn.X + 20, cy, 19, theme.TextPrimary);
            _renderer.AddHitRegion("tb-start", startBtn, OpenStartMenu);
            cursor += 40 + 8;

            // Pinned + running apps with true macOS Dock cosine magnification, neighbor spatial nudge & bottom-anchored lift
            const float macRadius = 112.0f;
            for (int i = 0; i < dockApps.Count; ++i)
            {
                TaskbarApp app = dockApps[i];
                var slot = new RectangleF(cursor, cy - 21, 42, 42);
                _dragZones.Add((slot, app, false));
                float iconCenterX = slot.X + slot.Width * 0.5f;
                float signedDx = iconCenterX - _mouseX;
                float dist = dockHovered ? MathF.Abs(signedDx) : 999.0f;
                float cosT = Math.Clamp(dist / macRadius, 0.0f, 1.0f);
                float proximity = dockHovered ? 0.5f * (1.0f + MathF.Cos(MathF.PI * cosT)) : 0.0f;
                float hover = Animate($"dock-{i}", proximity);
                float mag = (_state.Settings.TaskbarDockMagnification ? 10.5f : 3.5f) * hover;
                // Gentle macOS lateral spatial nudge pushing adjacent icons outward from the magnified center
                float nudge = (_state.Settings.TaskbarDockMagnification && dockHovered && dist > 1.0f && dist < macRadius)
                    ? MathF.Sign(signedDx) * MathF.Sin(MathF.PI * cosT) * 3.8f * Math.Clamp(_waveAmp / 6.5f, 0.0f, 1.0f)
                    : 0.0f;
                // Bottom-anchored upward lift so icons rise smoothly into the dock wave crest
                float liftY = mag * 0.72f;

                Bitmap icon = AppIcons.ForPinnedShortcut(app.LaunchPath, app.Window);
                if (icon != null)
                {
                    float side = 27.0f + mag * 1.15f;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(icon, slot.X + nudge + (slot.Width - side) * 0.5f, slot.Y + (slot.Height - side) * 0.5f - liftY - 1.0f, side, side);
                }
                else
                {
                    _renderer.FillCircle(slot.X + nudge + 21, slot.Y + 20 - liftY, 9.0f + mag * 0.35f,
                        Color.FromArgb(160, 215, 218, 226));
                }

                if (app.Running)
                {
                    float pillW = app.IsActive ? 14.0f : 5.0f;
                    Color indCol = app.IsActive ? tbInk : Color.FromArgb(200, tbInk.R, tbInk.G, tbInk.B);
                    if (app.Windows.Count > 1)
                    {
                        float dotW = 3.5f;
                        float gap = 2.5f;
                        float totalW = pillW + gap + dotW;
                        float startX = slot.X + (slot.Width - totalW) * 0.5f;
                        _renderer.FillRoundedRect(new RectangleF(startX, slot.Bottom - 3.0f, pillW, 2.8f), 1.4f, indCol);
                        _renderer.FillRoundedRect(new RectangleF(startX + pillW + gap, slot.Bottom - 3.0f, dotW, 2.8f), 1.4f,
                            Color.FromArgb(150, tbInk.R, tbInk.G, tbInk.B));
                    }
                    else
                    {
                        _renderer.FillRoundedRect(new RectangleF(slot.X + (slot.Width - pillW) * 0.5f, slot.Bottom - 3.0f, pillW, 2.8f), 1.4f, indCol);
                    }
                }

                if (app.UnreadCount > 0)
                {
                    string badge = app.UnreadCount > 9 ? "9+" : app.UnreadCount.ToString();
                    var bRect = new RectangleF(slot.Right - 15, slot.Top + 1, 15, 15);
                    _renderer.FillRoundedRect(bRect, 7.5f, Color.FromArgb(255, 255, 69, 58));
                    _renderer.DrawTextStr(badge, bRect, 8.2f, true, Color.White, mono: true, hAlign: StringAlignment.Center);
                }

                TaskbarApp captured = app;
                _hoverZones.Add((slot, string.IsNullOrWhiteSpace(app.Label) ? "App" : app.Label, app));
                _renderer.AddHitRegion($"tb-p-{i}", slot, () => TaskbarApps.Activate(captured));
                cursor += 46;
            }

            // Inline mini music widget (album art + play/pause glyph)
            if (_state.Media.HasSession)
            {
                var mediaZone = new RectangleF(cursor, cy - 17, 58, 34);
                float medHover = Animate("tb-media", _renderer.IsHovered(mediaZone, _mouseX, _mouseY) ? 1.0f : 0.0f);
                if (medHover > 0.01f)
                    _renderer.FillRoundedRect(mediaZone, 9, Color.FromArgb((int)(36 * medHover), 255, 255, 255));
                var artRect = new RectangleF(cursor + 3, cy - 14, 28, 28);
                if (_state.Media.AlbumArt != null)
                {
                    using var artClip = _renderer.CreateIslandOrNotchPath(artRect.X, artRect.Y, artRect.Width, artRect.Height, 7, 0, EdgePlacement.TopCenter);
                    Region prevArt = g.Clip;
                    g.SetClip(artClip, CombineMode.Intersect);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    try { g.DrawImage(_state.Media.AlbumArt, artRect); } catch { }
                    g.Clip = prevArt;
                }
                else
                {
                    _renderer.FillRoundedRect(artRect, 7, _state.Media.DominantColor);
                }
                var ppBtn = new RectangleF(cursor + 34, cy - 12, 22, 24);
                _renderer.DrawLucideIcon(_state.Media.IsPlaying ? "pause" : "play", ppBtn.X + 11, cy, 13.5f, theme.TextPrimary);
                string songLabel = string.IsNullOrWhiteSpace(_state.Media.Artist)
                    ? _state.Media.Title
                    : $"{_state.Media.Title} \u2013 {_state.Media.Artist}";
                _hoverZones.Add((mediaZone, string.IsNullOrWhiteSpace(songLabel) ? "Now Playing" : songLabel, null));
                _renderer.AddHitRegion("tb-media-toggle", mediaZone, () =>
                {
                    WindowsSystemHooks.MediaTogglePlayPause(_state);
                    RenderNow();
                });
                cursor += 62;
            }

            // Divider
            cursor += 8;
            _renderer.DrawLine(cursor, cy - 12, cursor, cy + 12, Color.FromArgb(40, 255, 255, 255), 1.0f);
            cursor += 1 + 8;

            // Real notification-area icons + overflow chevron
            for (int i = 0; i < trayCount; ++i)
            {
                TrayEntry entry = tray[i];
                var traySlot = new RectangleF(cursor, cy - 13, 24, 26);
                float tHov = Animate($"tb-tray-{i}", _renderer.IsHovered(traySlot, _mouseX, _mouseY) ? 1.0f : 0.0f);
                if (tHov > 0.01f)
                    _renderer.FillRoundedRect(traySlot, 6, Color.FromArgb((int)(34 * tHov), 255, 255, 255));
                try
                {
                    if (entry.Icon != null)
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(entry.Icon, cursor + 2, cy - 10, 20, 20);
                    }
                }
                catch { }
                if (!string.IsNullOrWhiteSpace(entry.Tooltip))
                    _hoverZones.Add((traySlot, entry.Tooltip, null));
                TrayEntry capturedEntry = entry;
                float clickScreenX = Left + traySlot.X + traySlot.Width * 0.5f;
                float clickScreenY = Top + traySlot.Y + traySlot.Height * 0.5f;
                _renderer.AddHitRegion($"tb-tray-{i}", traySlot, () =>
                    TrayIcons.InvokeClick(capturedEntry, rightClick: false, (int)clickScreenX, (int)clickScreenY));
                cursor += 26;
            }

            var chevron = new RectangleF(cursor, cy - 12, 22, 24);
            _chevronScreenX = Left + (int)((chevron.X + chevron.Width * 0.5f) * tbScale);
            float chevHov = Animate("tb-chev", _renderer.IsHovered(chevron, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (chevHov > 0.01f || _trayExpanded)
                _renderer.FillRoundedRect(chevron, 7, Color.FromArgb((int)(_trayExpanded ? 46 : 34 * chevHov), 255, 255, 255));
            _hoverZones.Add((chevron, _trayExpanded ? "Hide hidden icons" : "Show hidden icons", null));
            _renderer.DrawLucideIcon(_trayExpanded ? "chevron-down" : "chevron-up", chevron.X + chevron.Width * 0.5f, cy, 13.5f,
                _trayExpanded ? theme.TextPrimary : theme.TextMuted, 1.85f);
            _renderer.AddHitRegion("tb-overflow", chevron, ToggleTrayOverflow);
            cursor += 24;

            // Status cluster: Wi-Fi / Ethernet, volume, battery -> Native Windows Quick Settings (Win+A)
            RefreshNetworkState();
            var quickCluster = new RectangleF(cursor, cy - 16, 74, 32);
            _hoverZones.Add((quickCluster, "Quick Settings (Wi-Fi, Volume, Battery)", null));
            float qsHover = Animate("tb-qs", _renderer.IsHovered(quickCluster, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (qsHover > 0.01f) _renderer.FillRoundedRect(quickCluster, 9, Color.FromArgb((int)(36 * qsHover), 255, 255, 255));

            var wifi = new RectangleF(cursor + 2, cy - 10, 20, 20);
            DrawNetworkIcon(wifi, theme.TextPrimary);
            _renderer.AddHitRegion("tb-network", wifi, OpenQuickSettings);
            cursor += 24;

            var volume = new RectangleF(cursor + 2, cy - 10, 20, 20);
            DrawVolumeIcon(volume, theme.TextPrimary, _state.MasterOutputMuted ? 0 : _state.MasterVolume);
            _renderer.AddHitRegion("tb-volume", volume, OpenQuickSettings);
            cursor += 24;

            if (_state.Telemetry.HasBattery)
            {
                var battery = new RectangleF(cursor + 2, cy - 8, 22, 16);
                DrawBatteryIcon(battery, theme.TextPrimary, _state.Telemetry.BatteryPercent,
                    System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online);
                _renderer.AddHitRegion("tb-battery", battery, OpenQuickSettings);
            }
            cursor += 26;

            // Clock: two stacked lines with tight centered hover pill -> click opens Notification Center (Win+N)
            cursor += 8;
            DateTime now = DateTime.Now;
            var clockZone = new RectangleF(cursor, cy - 18, 74, 36);
            _hoverZones.Add((clockZone, now.ToString("dddd, MMMM d, yyyy"), null));
            float clkHover = Animate("tb-clock", _renderer.IsHovered(clockZone, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (clkHover > 0.01f) _renderer.FillRoundedRect(clockZone, 9, Color.FromArgb((int)(36 * clkHover), 255, 255, 255));
            string timeText = _state.Settings.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
            _renderer.DrawTextStr(timeText, new RectangleF(cursor, cy - 17, 74, 18), 11.8f, true, tbInk, mono: false, hAlign: StringAlignment.Center);
            _renderer.DrawTextStr(now.ToString("M/d/yyyy"), new RectangleF(cursor, cy + 2, 74, 15), 9.6f, false, tbMuted, mono: false, hAlign: StringAlignment.Center);
            _renderer.AddHitRegion("tb-clock", clockZone, OpenNotificationCenter);
            cursor += 74;

            cursor += 8;
            _renderer.DrawLine(cursor, cy - 12, cursor, cy + 12, Color.FromArgb(40, 255, 255, 255), 1.0f);
            cursor += 1 + 8;

            var bell = new RectangleF(cursor, cy - 17, 34, 34);
            _hoverZones.Add((bell, "Notifications & Calendar", null));
            float bellHover = Animate("tb-bell", _renderer.IsHovered(bell, _mouseX, _mouseY) ? 1.0f : 0.0f);
            if (bellHover > 0.01f) _renderer.FillRoundedRect(bell, 9, Color.FromArgb((int)(38 * bellHover), 255, 255, 255));
            _renderer.DrawLucideIcon("bell", bell.X + 17, cy, 16.5f, theme.TextPrimary);
            if (_state.Notifications.Count > 0)
                _renderer.FillCircle(bell.Right - 7, bell.Y + 6, 3.5f, Color.FromArgb(255, 255, 69, 58));
            _renderer.AddHitRegion("tb-bell", bell, OpenNotificationCenter);
            cursor += 34;

            // Show Desktop edge strip (click or drag-over reveals desktop)
            var showDesk = new RectangleF(cursor, cy - 15, 12, 30);
            _hoverZones.Add((showDesk, "Show desktop", null));
            _dragZones.Add((showDesk, null, true));
            _renderer.DrawLine(showDesk.X + 5, cy - 8, showDesk.X + 5, cy + 8, Color.FromArgb(46, 255, 255, 255), 1.2f);
            _renderer.AddHitRegion("tb-showdesktop", showDesk, TriggerShowDesktop);

            // macOS Liquid Glass Dock dual-stroke rim: subtle dark outer edge + crisp overhead specular top highlight (sub-pixel Skia AA)
            Color outerRim = theme.IsLight ? Color.FromArgb(32, 0, 0, 0) : Color.FromArgb(84, 0, 0, 0);
            _renderer.StrokeAntialiasedSkiaPath(skPath, 1.8f, outerRim, Color.FromArgb(12, 0, 0, 0), barRect.Y - _waveAmp, barRect.Bottom);

            Color rimTop = theme.IsLight ? Color.FromArgb(120, 255, 255, 255) : Color.FromArgb(drewGlass ? 132 : 86, 255, 255, 255);
            Color rimBot = theme.IsLight ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(14, theme.Edge.R, theme.Edge.G, theme.Edge.B);
            _renderer.StrokeAntialiasedSkiaPath(skPath, 1.15f, rimTop, rimBot, barRect.Y - _waveAmp, barRect.Bottom);
            _renderer.EndLayeredFrame(Handle, Location, 254);
        }

        private void OpenStartMenu()
        {
            // Trigger the real native Windows Start Menu via VK_LWIN.
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // VK_LWIN down
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // VK_LWIN up
            }
            catch { }
        }

        private void ToggleTrayOverflow()
        {
            if (_trayExpanded && _trayOverflowPopup != null && _trayOverflowPopup.Visible)
            {
                _trayOverflowPopup.HidePopup();
                return;
            }
            if (_trayOverflowPopup != null && Environment.TickCount64 - _trayOverflowPopup.LastHiddenMs < 240)
            {
                return;
            }

            _trayExpanded = true;
            RenderNow();

            try
            {
                if (_trayOverflowPopup == null || _trayOverflowPopup.IsDisposed)
                {
                    _trayOverflowPopup = new TrayOverflowPopupForm(_state, () =>
                    {
                        if (_trayExpanded)
                        {
                            _trayExpanded = false;
                            if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(RenderNow));
                        }
                    });
                }
                Rectangle monitor = TargetMonitor().Bounds;
                int anchorX = _chevronScreenX > 0 ? _chevronScreenX : (Left + Width - 180);
                _trayOverflowPopup.ShowAt(anchorX, Top, monitor);
            }
            catch { }
        }

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static void OpenQuickSettings()
        {
            // Native Windows 11 Quick Settings flyout (Wi-Fi, Bluetooth, Volume, Brightness, Battery)
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
                Win32Layered.keybd_event(0x41, 0, 0, UIntPtr.Zero); // A down
                Win32Layered.keybd_event(0x41, 0, 2, UIntPtr.Zero); // A up
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up
            }
            catch { }
        }

        private static void OpenNotificationCenter()
        {
            // Native Windows 11 Notification Center & Calendar (Win + N)
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
                Win32Layered.keybd_event(0x4E, 0, 0, UIntPtr.Zero); // N down
                Win32Layered.keybd_event(0x4E, 0, 2, UIntPtr.Zero); // N up
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up
            }
            catch { }
        }

        private static void OpenUri(string uri)
        {
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
            catch { }
        }

        private static void RefreshNetworkState()
        {
            if (Environment.TickCount64 - _netCheckMs < 5000) return;
            _netCheckMs = Environment.TickCount64;
            try
            {
                _netAvailable = NetworkInterface.GetIsNetworkAvailable();
                _netWired = false;
                _netWireless = false;
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) _netWireless = true;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                             ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) _netWired = true;
                }
            }
            catch { }
        }

        private void DrawNetworkIcon(RectangleF r, Color color)
        {
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            if (_netWireless)
            {
                _renderer.DrawLucideIcon("wifi", cx, cy, 15.5f, color);
            }
            else
            {
                // Ethernet: crisp RJ45/monitor plug silhouette
                _renderer.DrawRoundedRect(new RectangleF(cx - 6.5f, cy - 4.5f, 13, 8.5f), 2.0f, color, 1.35f);
                _renderer.DrawLine(cx - 3.0f, cy + 4.0f, cx - 3.0f, cy + 6.5f, color, 1.35f);
                _renderer.DrawLine(cx + 3.0f, cy + 4.0f, cx + 3.0f, cy + 6.5f, color, 1.35f);
                _renderer.DrawLine(cx - 5.5f, cy + 6.5f, cx + 5.5f, cy + 6.5f, color, 1.35f);
            }
        }

        private void DrawVolumeIcon(RectangleF r, Color color, float volumePercent)
        {
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            string icon = volumePercent <= 0.5f ? "volume-x"
                        : volumePercent > 55.0f ? "volume-2"
                        : "volume1";
            _renderer.DrawLucideIcon(icon, cx, cy, 15.5f, color);
        }

        private void DrawBatteryIcon(RectangleF r, Color color, int percent, bool charging)
        {
            var body = new RectangleF(r.X, r.Y + 2.0f, r.Width - 2.5f, r.Height - 4.0f);
            _renderer.DrawRoundedRect(body, 2.8f, Color.FromArgb(215, color), 1.25f);
            _renderer.FillRoundedRect(new RectangleF(body.Right + 0.8f, body.Y + body.Height * 0.28f, 1.9f, body.Height * 0.44f), 0.9f, Color.FromArgb(200, color));
            float pct01 = Math.Clamp(percent, 0, 100) / 100.0f;
            float innerW = Math.Max(0, (body.Width - 3.6f) * pct01);
            Color fillCol = charging
                ? Color.FromArgb(255, 82, 214, 128)
                : (percent <= 15 ? Color.FromArgb(255, 255, 92, 88) : color);
            if (innerW > 1.0f)
                _renderer.FillRoundedRect(new RectangleF(body.X + 1.8f, body.Y + 1.8f, innerW, body.Height - 3.6f), 1.4f, fillCol);
            if (charging)
            {
                float bx = body.X + body.Width * 0.5f;
                float by = body.Y + body.Height * 0.5f;
                using var boltBrush = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
                _renderer.G.FillPolygon(boltBrush, new[]
                {
                    new PointF(bx + 1.0f, by - 4.0f),
                    new PointF(bx - 2.4f, by + 0.4f),
                    new PointF(bx + 0.1f, by + 0.4f),
                    new PointF(bx - 1.0f, by + 4.0f),
                    new PointF(bx + 2.4f, by - 0.4f),
                    new PointF(bx - 0.1f, by - 0.4f)
                });
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float sc = Math.Max(0.5f, _tbScale);
            _mouseX = e.X / sc;
            _mouseY = e.Y / sc;
            _paintPending = true;
            if (_animTimer.Interval != 12) _animTimer.Interval = 12;
            UpdateHoverPopup(_mouseX, _mouseY);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _mouseX = -1000;
            _mouseY = -1000;
            _waveTargetAmp = 0.0f;
            _paintPending = true;
            ScheduleHideHoverPopup();
        }

        private void UpdateHoverPopup(float mx, float my)
        {
            foreach (var z in _hoverZones)
            {
                if (!z.Rect.Contains(mx, my)) continue;
                string key = z.App != null
                    ? $"app:{z.App.Label}:{z.App.Window}"
                    : $"lbl:{z.Label}";
                if (key == _lastHoverKey && _hoverPopup != null && _hoverPopup.Visible) return;
                if (key == _pendingHoverKey && _hoverDwellTimer != null && _hoverDwellTimer.Enabled) return;

                _pendingHoverKey = key;
                _pendingHoverLabel = z.Label;
                _pendingHoverApp = (_state.Settings.TaskbarLiveHoverPreviews && z.App != null && z.App.Running && z.App.Window != IntPtr.Zero) ? z.App : null;
                _pendingHoverX = Left + (int)((z.Rect.X + z.Rect.Width * 0.5f) * _tbScale);
                _pendingHoverTop = Top + (int)(TopWavePad * _tbScale) - 6;

                // Wait 280ms of hover dwell before capturing live window preview so sweeping across the dock stays silky smooth
                if (_hoverDwellTimer == null)
                {
                    _hoverDwellTimer = new System.Windows.Forms.Timer { Interval = 280 };
                    _hoverDwellTimer.Tick += (_, _) =>
                    {
                        _hoverDwellTimer.Stop();
                        if (IsDisposed || string.IsNullOrEmpty(_pendingHoverKey)) return;
                        _lastHoverKey = _pendingHoverKey;
                        _hoverPopup ??= new TaskbarHoverPopupForm(_state);
                        _hoverPopup.ShowFor(_pendingHoverLabel, _pendingHoverApp, _pendingHoverX, _pendingHoverTop);
                    };
                }
                _hoverDwellTimer.Stop();
                _hoverDwellTimer.Interval = _pendingHoverApp != null ? 280 : 120;
                _hoverDwellTimer.Start();
                return;
            }
            ScheduleHideHoverPopup();
        }

        private void ScheduleHideHoverPopup()
        {
            _hoverDwellTimer?.Stop();
            _pendingHoverKey = "";
            _lastHoverKey = "";
            if (_hoverPopup != null && _hoverPopup.Visible && !_hoverPopup.Bounds.Contains(Cursor.Position))
            {
                _hoverPopup.Hide();
            }
        }

        private static void TriggerShowDesktop()
        {
            try
            {
                Win32Layered.keybd_event(0x5B, 0, 0, UIntPtr.Zero); // LWIN down
                Win32Layered.keybd_event(0x44, 0, 0, UIntPtr.Zero); // D down
                Win32Layered.keybd_event(0x44, 0, 2, UIntPtr.Zero); // D up
                Win32Layered.keybd_event(0x5B, 0, 2, UIntPtr.Zero); // LWIN up
            }
            catch { }
        }

        protected override void OnDragOver(DragEventArgs drgevent)
        {
            base.OnDragOver(drgevent);
            drgevent.Effect = DragDropEffects.Move;
            Point client = PointToClient(new Point(drgevent.X, drgevent.Y));
            foreach (var z in _dragZones)
            {
                if (!z.Rect.Contains(client.X, client.Y)) continue;
                if (z.IsShowDesktop)
                {
                    if (!_dragHoverShowDesktop)
                    {
                        _dragHoverShowDesktop = true;
                        _dragHoverApp = null;
                        _dragHoverTimer.Stop();
                        _dragHoverTimer.Start();
                    }
                    return;
                }
                if (z.App != null && !ReferenceEquals(_dragHoverApp, z.App))
                {
                    _dragHoverApp = z.App;
                    _dragHoverShowDesktop = false;
                    _dragHoverTimer.Stop();
                    _dragHoverTimer.Start();
                }
                return;
            }
            _dragHoverTimer.Stop();
            _dragHoverApp = null;
            _dragHoverShowDesktop = false;
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            _dragHoverTimer.Stop();
            _dragHoverApp = null;
            _dragHoverShowDesktop = false;
        }

        protected override void OnDragDrop(DragEventArgs drgevent)
        {
            base.OnDragDrop(drgevent);
            _dragHoverTimer.Stop();
            _dragHoverApp = null;
            _dragHoverShowDesktop = false;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_hoverPopup != null && _hoverPopup.Visible) _hoverPopup.Hide();
            float sc = Math.Max(0.5f, _tbScale);
            int lx = (int)MathF.Round(e.X / sc);
            int ly = (int)MathF.Round(e.Y / sc);

            if (e.Button == MouseButtons.Right)
            {
                ShowContextMenuAt(lx, ly);
                return;
            }
            _renderer.DispatchClick(lx, ly);
            RenderNow();
        }

        private void ShowContextMenuAt(int x, int y)
        {
            TaskbarApp hitApp = null;
            foreach (var z in _hoverZones)
            {
                if (z.App != null && z.Rect.Contains(x, y))
                {
                    hitApp = z.App;
                    break;
                }
            }

            ContextMenuStrip menu = BuildTaskbarMenu(_state, hitApp, previewOnly: false);
            menu.Closed += (_, _) => BeginInvoke(new Action(() => menu.Dispose()));
            menu.Show(this, new Point(Math.Max(0, x), Math.Max(0, y - 4)), ToolStripDropDownDirection.AboveRight);
        }

        /// <summary>Menu the taskbar shows on right-click. A preview builds the same
        /// items with no actions, so a test can render and measure it.</summary>
        public static ContextMenuStrip BuildTaskbarMenu(GlobalAppState state, TaskbarApp hitApp, bool previewOnly)
        {
            var menu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                BackColor = Color.FromArgb(255, 20, 20, 22),
                ForeColor = Color.FromArgb(255, 240, 240, 244),
                Font = UiFonts.Get(9.5f, false),
                Renderer = new DarkTaskbarMenuRenderer()
            };

            if (hitApp != null)
            {
                string title = string.IsNullOrWhiteSpace(hitApp.Label) ? "Application" : hitApp.Label;
                var hdr = new ToolStripMenuItem(title)
                {
                    Enabled = false,
                    Font = UiFonts.Get(9.5f, true)
                };
                menu.Items.Add(hdr);
                menu.Items.Add(new ToolStripSeparator());

                var openItem = new ToolStripMenuItem(hitApp.Running ? Localization.T("Bring to front") : Localization.T("Open"));
                if (!previewOnly) openItem.Click += (_, _) => TaskbarApps.Activate(hitApp);
                menu.Items.Add(openItem);

                if (!string.IsNullOrWhiteSpace(hitApp.LaunchPath))
                {
                    var newWin = new ToolStripMenuItem(Localization.T("New window"));
                    if (!previewOnly) newWin.Click += (_, _) =>
                    {
                        try { Process.Start(new ProcessStartInfo(hitApp.LaunchPath) { UseShellExecute = true }); } catch { }
                    };
                    menu.Items.Add(newWin);
                }

                if (hitApp.Running && hitApp.Window != IntPtr.Zero)
                {
                    if (hitApp.Windows.Count > 1)
                    {
                        menu.Items.Add(new ToolStripSeparator());
                        foreach (IntPtr winHwnd in hitApp.Windows)
                        {
                            IntPtr wCopy = winHwnd;
                            var sb = new System.Text.StringBuilder(96);
                            Win32Layered.GetWindowTextW(wCopy, sb, sb.Capacity);
                            string wTitle = sb.ToString();
                            if (string.IsNullOrWhiteSpace(wTitle)) wTitle = title;
                            if (wTitle.Length > 34) wTitle = wTitle.Substring(0, 31) + "...";
                            var winItem = new ToolStripMenuItem(wTitle);
                            if (!previewOnly) winItem.Click += (_, _) => TaskbarApps.ActivateWindow(wCopy);
                            menu.Items.Add(winItem);
                        }
                    }

                    menu.Items.Add(new ToolStripSeparator());
                    var closeItem = new ToolStripMenuItem(hitApp.Windows.Count > 1 ? string.Format(Localization.T("Close all windows ({0})"), hitApp.Windows.Count) : Localization.T("Close window"));
                    if (!previewOnly) closeItem.Click += (_, _) =>
                    {
                        if (hitApp.Windows.Count > 1)
                        {
                            foreach (IntPtr w in hitApp.Windows)
                            {
                                try { PostMessageW(w, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); } catch { }
                            }
                        }
                        else
                        {
                            try { PostMessageW(hitApp.Window, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); } catch { }
                        }
                    };
                    menu.Items.Add(closeItem);

                    var endTask = new ToolStripMenuItem(Localization.T("End task"));
                    endTask.ForeColor = Color.FromArgb(255, 255, 96, 92);
                    if (!previewOnly) endTask.Click += (_, _) =>
                    {
                        try
                        {
                            Win32Layered.GetWindowThreadProcessId(hitApp.Window, out uint pid);
                            if (pid > 0 && pid != (uint)Environment.ProcessId)
                            {
                                using var p = Process.GetProcessById((int)pid);
                                p.Kill(entireProcessTree: true);
                            }
                        }
                        catch { }
                    };
                    menu.Items.Add(endTask);
                }
            }
            else
            {
                var tbSettings = new ToolStripMenuItem(Localization.T("Taskbar settings"));
                if (!previewOnly) tbSettings.Click += (_, _) =>
                {
                    state.ActiveSettingsCat = SettingsCategory.Taskbar;
                    try { Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true }); } catch { }
                };
                menu.Items.Add(tbSettings);

                var taskMgr = new ToolStripMenuItem(Localization.T("Task Manager"));
                if (!previewOnly) taskMgr.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
                };
                menu.Items.Add(taskMgr);

                var quickSettings = new ToolStripMenuItem(Localization.T("Quick Settings"));
                menu.Items.Add(quickSettings);

                menu.Items.Add(new ToolStripSeparator());
                var showDesk = new ToolStripMenuItem(Localization.T("Show desktop"));
                menu.Items.Add(showDesk);
            }

            return menu;
        }

        public bool SavePreview(string path) => _renderer.SaveSurfacePng(path);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SyncAppBarReservation(false);
                _animTimer.Dispose();
                _visibilityTimer.Dispose();
                _dragHoverTimer.Dispose();
                _hoverPopup?.Dispose();
                _startMenu?.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class DarkTaskbarMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkTaskbarMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var r = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected && e.Item.Enabled)
            {
                using var br = new SolidBrush(Color.FromArgb(255, 42, 42, 46));
                e.Graphics.FillRectangle(br, r);
            }
        }

        private sealed class DarkColorTable : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Color.FromArgb(255, 20, 20, 22);
            public override Color MenuBorder => Color.FromArgb(255, 48, 48, 54);
            public override Color SeparatorDark => Color.FromArgb(255, 44, 44, 48);
            public override Color SeparatorLight => Color.FromArgb(255, 44, 44, 48);
        }
    }

    // ========================================================================
    // Floating Taskbar Tooltip & Live Window Preview Card (hover above icon)
    // ========================================================================
    public sealed class TaskbarHoverPopupForm : Form
    {
        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private string _label = "";
        private TaskbarApp _app;
        private Bitmap _previewThumb;
        private RectangleF _closeRect;

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        public TaskbarHoverPopupForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 1, 1);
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

        public void ShowFor(string label, TaskbarApp previewApp, int anchorCenterX, int anchorBottomY)
        {
            _label = label ?? "";
            _app = previewApp;
            _previewThumb?.Dispose();
            _previewThumb = null;

            int w, h;
            if (_app != null && _app.Window != IntPtr.Zero)
            {
                _previewThumb = CaptureWindowThumb(_app.Window, 204, 114);
                w = 220;
                h = 148;
            }
            else
            {
                int textW = Math.Clamp(_label.Length * 7 + 26, 64, 280);
                w = textW;
                h = 30;
            }

            Rectangle mon = Screen.FromPoint(new Point(anchorCenterX, anchorBottomY)).Bounds;
            int x = Math.Clamp(anchorCenterX - w / 2, mon.Left + 8, mon.Right - w - 8);
            int y = Math.Max(mon.Top + 8, anchorBottomY - h);
            Bounds = new Rectangle(x, y, w, h);
            if (!Visible) Show();
            RenderNow();
        }

        private static Bitmap CaptureWindowThumb(IntPtr hwnd, int dstW, int dstH)
        {
            try
            {
                if (!Win32Layered.GetWindowRect(hwnd, out Win32Layered.RECT wr)) return null;
                int sw = wr.right - wr.left;
                int sh = wr.bottom - wr.top;
                if (sw < 40 || sh < 40 || sw > 4096 || sh > 4096) return null;

                using var full = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(full))
                {
                    IntPtr hdc = g.GetHdc();
                    bool ok = PrintWindow(hwnd, hdc, 2 /* PW_RENDERFULLCONTENT */);
                    g.ReleaseHdc(hdc);
                    if (!ok) return null;
                }
                var thumb = new Bitmap(dstW, dstH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(thumb))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(full, 0, 0, dstW, dstH);
                }
                return thumb;
            }
            catch { return null; }
        }

        private void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            var box = new RectangleF(1, 1, Width - 2, Height - 2);
            float r = _app != null ? 12.0f : 10.0f;
            _renderer.FillRoundedRect(box, r, Color.FromArgb(242, 16, 16, 18));
            _renderer.DrawRoundedRect(box, r, Color.FromArgb(56, 255, 255, 255), 1.0f);

            if (_app != null)
            {
                Bitmap appIcon = AppIcons.ForPinnedShortcut(_app.LaunchPath, _app.Window);
                float titleX = 10.0f;
                if (appIcon != null)
                {
                    _renderer.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    _renderer.G.DrawImage(appIcon, 10, 7, 15, 15);
                    titleX = 30.0f;
                }
                _renderer.DrawTextStr(_label, new RectangleF(titleX, 6, Width - titleX - 28, 18), 9.2f, true, Color.FromArgb(255, 242, 242, 246));
                _closeRect = new RectangleF(Width - 24, 5, 18, 18);
                _renderer.FillRoundedRect(_closeRect, 5, Color.FromArgb(32, 255, 255, 255));
                _renderer.DrawTextStr("\u00D7", _closeRect, 11.0f, true, Color.FromArgb(255, 200, 200, 208), hAlign: StringAlignment.Center);

                var thumbRect = new RectangleF(8, 29, Width - 16, Height - 37);
                using var thumbClip = _renderer.CreateIslandOrNotchPath(thumbRect.X, thumbRect.Y, thumbRect.Width, thumbRect.Height, 8, 0, EdgePlacement.TopCenter);
                Region prevT = _renderer.G.Clip;
                _renderer.G.SetClip(thumbClip, CombineMode.Replace);
                if (_previewThumb != null)
                {
                    _renderer.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    _renderer.G.DrawImage(_previewThumb, thumbRect);
                }
                else
                {
                    _renderer.FillRoundedRect(thumbRect, 8, Color.FromArgb(255, 26, 26, 30));
                    _renderer.DrawTextStr("Click to bring forward", thumbRect, 8.5f, false, Color.FromArgb(255, 140, 140, 148), hAlign: StringAlignment.Center);
                }
                _renderer.G.Clip = prevT;
                _renderer.DrawRoundedRect(thumbRect, 8, Color.FromArgb(38, 255, 255, 255), 1.0f);
            }
            else
            {
                _closeRect = RectangleF.Empty;
                _renderer.DrawTextStr(_label, new RectangleF(8, 5, Width - 16, Height - 10), 9.0f, false, Color.FromArgb(255, 242, 242, 246), hAlign: StringAlignment.Center);
            }

            _renderer.EndLayeredFrame(Handle, Location, 255);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_app == null) { Hide(); return; }
            if (!_closeRect.IsEmpty && _closeRect.Contains(e.X, e.Y))
            {
                try { PostMessageW(_app.Window, 0x0010, IntPtr.Zero, IntPtr.Zero); } catch { }
                Hide();
                return;
            }
            TaskbarApps.Activate(_app);
            Hide();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            Hide();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _previewThumb?.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Start panel, anchored above the notch so no window is pushed around.
    // ========================================================================
    public sealed class StartMenuForm : Form
    {
        private const float PanelW = 680.0f;
        private const float PanelH = 520.0f;

        private sealed class StartAppEntry
        {
            public string Name = "";
            public string LaunchPath = "";
            public TaskbarApp RunningApp;
            public bool IsPinnedOrRunning;
            public Color Accent = Color.FromArgb(255, 10, 132, 255);
        }

        private readonly GlobalAppState _state;
        private readonly LiquidGlassRenderer _renderer = new();
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
        private readonly Dictionary<string, float> _hover = new();
        private readonly Dictionary<string, float> _hoverTarget = new();
        private readonly List<StartAppEntry> _allApps = new();
        private readonly List<StartAppEntry> _filtered = new();
        private string _searchQuery = "";
        private float _scrollY = 0.0f;
        private long _openedMs;
        private long _lastMs;
        private float _mouseX = -1000.0f;
        private float _mouseY = -1000.0f;

        public StartMenuForm(GlobalAppState state)
        {
            _state = state;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, (int)PanelW, (int)PanelH);

            LoadAllInstalledApps();
            ApplyFilter();
            _openedMs = Environment.TickCount64;
            _timer.Tick += (_, _) => Step();
            _timer.Start();
            Shown += (_, _) => RenderNow();
        }

        private void LoadAllInstalledApps()
        {
            _allApps.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Pinned & running taskbar apps first
            TaskbarApps.Refresh();
            foreach (var app in TaskbarApps.All(24))
            {
                if (string.IsNullOrWhiteSpace(app.Label)) continue;
                if (seen.Add(app.Label))
                {
                    _allApps.Add(new StartAppEntry
                    {
                        Name = app.Label,
                        LaunchPath = app.LaunchPath ?? "",
                        RunningApp = app,
                        IsPinnedOrRunning = true,
                        Accent = app.Accent
                    });
                }
            }

            // 2. Every installed application shortcut from Windows Start Menu (All Users + Current User)
            var installed = new List<StartAppEntry>();
            string[] roots =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
            };
            Color[] palette =
            {
                Color.FromArgb(255, 10, 132, 255), Color.FromArgb(255, 48, 209, 88),
                Color.FromArgb(255, 255, 159, 10), Color.FromArgb(255, 191, 90, 242),
                Color.FromArgb(255, 255, 69, 58),  Color.FromArgb(255, 100, 210, 255)
            };

            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        string lower = name.ToLowerInvariant();
                        if (lower.Contains("uninstall") || lower.Contains("readme") || lower.Contains("help") ||
                            lower.Contains("license") || lower.Contains("website") || lower.Contains("manual"))
                            continue;
                        if (!seen.Add(name)) continue;
                        installed.Add(new StartAppEntry
                        {
                            Name = name,
                            LaunchPath = lnk,
                            IsPinnedOrRunning = false,
                            Accent = palette[Math.Abs(name.GetHashCode()) % palette.Length]
                        });
                    }
                }
                catch { }
            }

            installed.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            _allApps.AddRange(installed);
        }

        private void ApplyFilter()
        {
            _filtered.Clear();
            string q = _searchQuery.Trim();
            foreach (var app in _allApps)
            {
                if (string.IsNullOrEmpty(q) || app.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    _filtered.Add(app);
            }
            _scrollY = 0.0f;
        }

        public void ShowAt(Point location)
        {
            Rectangle wa = Screen.FromPoint(location).WorkingArea;
            int x = Math.Clamp(location.X, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
            int y = Math.Clamp(location.Y, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
            Location = new Point(x, y);
            Show();
            Activate();
            RenderNow();
        }

        private float OpenProgress
        {
            get
            {
                float raw = Math.Clamp((Environment.TickCount64 - _openedMs) / 200.0f, 0.0f, 1.0f);
                return SpringPresets.CubicEaseOut(raw);
            }
        }

        private void Step()
        {
            if (IsDisposed || !Visible) { _timer.Stop(); return; }
            long now = Environment.TickCount64;
            float dt = _lastMs > 0 ? Math.Clamp((now - _lastMs) / 1000.0f, 0.001f, 0.08f) : 0.016f;
            _lastMs = now;

            bool moved = OpenProgress < 1.0f;
            foreach (KeyValuePair<string, float> pair in _hoverTarget)
            {
                _hover.TryGetValue(pair.Key, out float current);
                float next = current + (pair.Value - current) * Math.Min(1.0f, dt * 15.0f);
                if (MathF.Abs(next - pair.Value) < 0.004f) { next = pair.Value; if (MathF.Abs(current - pair.Value) > 0.001f) moved = true; }
                else moved = true;
                _hover[pair.Key] = next;
            }
            if (moved) RenderNow();
        }

        private float Hover(string key, bool hovered)
        {
            _hoverTarget[key] = hovered ? 1.0f : 0.0f;
            if (!_hover.ContainsKey(key)) _hover[key] = 0.0f;
            return _hover[key];
        }

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;
            _renderer.ClearHitRegions();

            ThemeSpec theme = _state.CurrentTheme;
            float t = OpenProgress;
            float offsetY = (1.0f - t) * 14.0f;
            var bgView = new ThemeSpec
            {
                Name = theme.Name,
                Fill = Color.FromArgb(0, 0, 0, 0),
                Edge = Color.FromArgb(0, 0, 0, 0),
                Accent = Color.FromArgb(0, 0, 0, 0),
                TextPrimary = Color.FromArgb(0, 0, 0, 0),
                TextMuted = Color.FromArgb(0, 0, 0, 0),
                TextFaint = Color.FromArgb(0, 0, 0, 0),
                DefaultBar = theme.DefaultBar,
                IsGlass = theme.IsGlass,
                IsLight = theme.IsLight
            };
            ThemeSpec fx = ThemeSpec.Lerp(bgView, theme, t);

            var panel = new RectangleF(4, offsetY + 4, Width - 8, Height - 12);
            bool glass = false;
            if (!_state.Settings.DrawWithProcessor && theme.IsGlass)
                glass = _renderer.RenderLiquidGlassBackdrop(Bounds, 4, 4, Width - 8, Height - 12,
                    _state.Settings.GlassBlurRadius, _state.Settings.Theme == SurfaceTheme.CandyGlass);
            if (!glass) _renderer.FillRoundedRect(panel, 20, theme.IsGlass ? Color.FromArgb(246, 14, 15, 20) : theme.Fill);
            _renderer.DrawRoundedRect(panel, 20, fx.Edge, 1.0f);

            // Header + Live Search bar
            var searchBox = new RectangleF(24, offsetY + 20, Width - 48, 36);
            _renderer.FillRoundedRect(searchBox, 12, Color.FromArgb(24, 255, 255, 255));
            _renderer.DrawRoundedRect(searchBox, 12, Color.FromArgb(40, 255, 255, 255), 1.0f);
            _renderer.DrawLucideIcon("search", searchBox.X + 18, searchBox.Y + 18, 14, fx.TextMuted);
            string searchDisplay = string.IsNullOrEmpty(_searchQuery)
                ? $"Search {_allApps.Count} installed apps..."
                : _searchQuery + "|";
            _renderer.DrawTextStr(searchDisplay, new RectangleF(searchBox.X + 36, searchBox.Y + 7, searchBox.Width - 48, 22),
                11.5f, false, string.IsNullOrEmpty(_searchQuery) ? fx.TextFaint : fx.TextPrimary);

            _renderer.DrawTextStr(string.IsNullOrEmpty(_searchQuery) ? "All Apps" : $"Results ({_filtered.Count})",
                new RectangleF(24, offsetY + 66, 260, 20), 11.5f, true, fx.TextMuted);
            _renderer.DrawTextStr("Scroll to browse  \u00B7  Esc to close",
                new RectangleF(Width - 260, offsetY + 67, 236, 18), 9.0f, false, fx.TextFaint, hAlign: StringAlignment.Far);

            // Scrollable 5-column All-Apps grid
            float gridTop = offsetY + 94;
            float gridBottom = Height - 20;
            float gridH = Math.Max(60.0f, gridBottom - gridTop);
            int cols = 5;
            float tileW = 118.0f;
            float tileH = 76.0f;
            float gap = 10.0f;
            int totalRows = (_filtered.Count + cols - 1) / cols;
            float contentH = totalRows * (tileH + gap);
            float maxScroll = Math.Max(0.0f, contentH - gridH);
            _scrollY = Math.Clamp(_scrollY, 0.0f, maxScroll);

            Region prevClip = _renderer.G.Clip;
            _renderer.G.SetClip(new RectangleF(20, gridTop, Width - 40, gridH), CombineMode.Replace);

            for (int i = 0; i < _filtered.Count; ++i)
            {
                int col = i % cols;
                int row = i / cols;
                float tx = 24 + col * (tileW + gap);
                float ty = gridTop + row * (tileH + gap) - _scrollY;
                if (ty + tileH < gridTop - 8 || ty > gridBottom + 8) continue;

                StartAppEntry entry = _filtered[i];
                var tile = new RectangleF(tx, ty, tileW, tileH);
                float hover = Hover($"tile-{i}", _renderer.IsHovered(tile, _mouseX, _mouseY));
                _renderer.FillRoundedRect(tile, 12, Color.FromArgb((int)(12 + 22 * hover), 255, 255, 255));

                Bitmap icon = AppIcons.ForPinnedShortcut(entry.LaunchPath, entry.RunningApp?.Window ?? IntPtr.Zero);
                if (icon != null)
                {
                    _renderer.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    _renderer.G.DrawImage(icon, tx + (tileW - 30) * 0.5f, ty + 10, 30, 30);
                }
                else
                {
                    _renderer.FillCircle(tx + tileW * 0.5f, ty + 25, 14, entry.Accent);
                    string ini = entry.Name.Length > 0 ? entry.Name.Substring(0, 1).ToUpperInvariant() : "?";
                    _renderer.DrawTextStr(ini, new RectangleF(tx + tileW * 0.5f - 14, ty + 13, 28, 24), 11.5f, true, Color.White, hAlign: StringAlignment.Center);
                }

                string label = entry.Name.Length > 15 ? entry.Name.Substring(0, 14) + "\u2026" : entry.Name;
                _renderer.DrawTextStr(label, new RectangleF(tx + 4, ty + 46, tileW - 8, 20), 9.5f, false, fx.TextPrimary, hAlign: StringAlignment.Center);

                StartAppEntry captured = entry;
                _renderer.AddHitRegion($"start-{i}", tile, () =>
                {
                    if (captured.RunningApp != null)
                    {
                        TaskbarApps.Activate(captured.RunningApp);
                    }
                    else if (!string.IsNullOrWhiteSpace(captured.LaunchPath))
                    {
                        try { Process.Start(new ProcessStartInfo(captured.LaunchPath) { UseShellExecute = true }); } catch { }
                    }
                    Close();
                });
            }

            _renderer.G.Clip = prevClip;

            if (_filtered.Count == 0)
            {
                _renderer.DrawTextStr("No matching apps found", new RectangleF(24, gridTop + 20, Width - 48, 24), 11.5f, false, fx.TextMuted, hAlign: StringAlignment.Center);
            }

            // Subtle vertical scroll indicator
            if (maxScroll > 1.0f)
            {
                float barH = Math.Max(28.0f, gridH * (gridH / contentH));
                float barY = gridTop + (_scrollY / maxScroll) * (gridH - barH);
                _renderer.FillRoundedRect(new RectangleF(Width - 14, barY, 4, barH), 2, Color.FromArgb(95, 255, 255, 255));
            }

            _renderer.EndLayeredFrame(Handle, Location, 254);
        }

        protected override bool ShowWithoutActivation => false;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
                return cp;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) { Close(); return; }
            if (e.KeyCode == Keys.Back && _searchQuery.Length > 0)
            {
                _searchQuery = _searchQuery.Substring(0, _searchQuery.Length - 1);
                ApplyFilter();
                RenderNow();
            }
            else if (e.KeyCode == Keys.Enter && _filtered.Count > 0)
            {
                var first = _filtered[0];
                if (first.RunningApp != null) TaskbarApps.Activate(first.RunningApp);
                else if (!string.IsNullOrWhiteSpace(first.LaunchPath))
                    try { Process.Start(new ProcessStartInfo(first.LaunchPath) { UseShellExecute = true }); } catch { }
                Close();
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (!char.IsControl(e.KeyChar) && _searchQuery.Length < 48)
            {
                _searchQuery += e.KeyChar;
                ApplyFilter();
                RenderNow();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            _scrollY = Math.Max(0.0f, _scrollY - e.Delta * 0.5f);
            RenderNow();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseX = e.X;
            _mouseY = e.Y;
            RenderNow();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _mouseX = e.X;
            _mouseY = e.Y;
            bool handled = false;
            try { handled = _renderer.DispatchClick(e.X, e.Y); } catch { }
            if (!handled) Close();
            else RenderNow();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _renderer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ========================================================================
    // Detachable drawers: synced lyrics, movable stream chat
    // ========================================================================
    public sealed class DrawerForm : Form
    {
        private readonly GlobalAppState _state;
        private readonly int _kind;
        private readonly LiquidGlassRenderer _renderer = new();
        private bool _dragging;
        private int _offX, _offY;

        public DrawerForm(GlobalAppState state, int kind)
        {
            _state = state;
            _kind = kind;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            int scrW = Screen.PrimaryScreen?.Bounds.Width ?? 1920;
            Bounds = kind == 1
                ? new Rectangle(scrW - 340, 90, 310, 210)
                : new Rectangle((scrW - 400) / 2, 244, 400, 210);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; // NOACTIVATE: never steals game focus
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void RenderNow()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!_renderer.BeginLayeredFrame(Width, Height, 1.0f)) return;

            ThemeSpec theme = ThemeSpec.Get(_state.Settings.Theme);
            var box = new RectangleF(2, 2, Width - 4, Height - 4);
            _renderer.FillRoundedRect(box, 18, theme.IsGlass ? Color.FromArgb(238, 14, 16, 22) : theme.Fill);
            _renderer.DrawRoundedRect(box, 18, theme.Edge, 1.0f);

            if (_kind == 0)
            {
                _renderer.DrawTextStr("Synced Lyrics (LRCLIB)", new RectangleF(16, 12, Width - 32, 22), 12.5f, true, theme.Accent, hAlign: StringAlignment.Center);
                string body = _state.Media.HasSession
                    ? $"Playing: {_state.Media.Title} - {_state.Media.Artist}"
                    : "Play a track to display synchronized time-coded lyrics.";
                _renderer.DrawTextStr(body, new RectangleF(16, 48, Width - 32, Height - 64), 12.0f, false, theme.TextMuted, hAlign: StringAlignment.Center, noWrap: false);
            }
            else
            {
                string title = "LIVE CHAT DRAWER";
                float titleW = title.Length * 7.6f;
                float groupX = (Width - (12.0f + 8.0f + titleW)) * 0.5f;
                _renderer.FillCircle(groupX + 5.0f, 22.0f, 4.5f, Color.FromArgb(255, 255, 69, 58));
                _renderer.DrawTextStr(title, new RectangleF(groupX + 16.0f, 11.0f, titleW + 24.0f, 22.0f), 11.5f, true, Color.FromArgb(255, 255, 69, 58));
                string msg = _state.ChatMessages.Count > 0
                    ? $"{_state.ChatMessages[0].Username}: {_state.ChatMessages[0].Message}"
                    : "Connected \u00B7 Waiting for new Twitch / YouTube messages...";
                _renderer.DrawTextStr(msg, new RectangleF(18, 48, Width - 36, Height - 64), 11.5f, false, theme.TextMuted, hAlign: StringAlignment.Center, noWrap: false);
            }

            _renderer.EndLayeredFrame(Handle, Location, 248);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                Point pt = Cursor.Position;
                _offX = pt.X - Left;
                _offY = pt.Y - Top;
                _dragging = true;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                Point pt = Cursor.Position;
                Location = new Point(pt.X - _offX, pt.Y - _offY);
                RenderNow();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
            Capture = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _renderer.Dispose();
            base.Dispose(disposing);
        }
    }
}
