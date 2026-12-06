using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace OpenPixel.Services
{
    public sealed class MemoryAppEntry
    {
        public string Name = "";
        public long Bytes;
        public int ProcessCount;
    }

    public sealed class MemorySnapshot
    {
        public long TotalBytes;
        public long UsedBytes;
        public long AvailableBytes;
        public int LoadPercent;
        public long LastFreedBytes;
        public long SessionFreedBytes;
        public long LastCleanedMs;
        public bool IsCleaning;
        public bool IsElevated;
        public string StatusText = "";
        public List<MemoryAppEntry> TopApps = new();
    }

    [Flags]
    public enum MemoryCleanAreas
    {
        None = 0,
        WorkingSets = 1 << 0,
        StandbyList = 1 << 1,
        ModifiedPages = 1 << 2,
        SystemFileCache = 1 << 3,
        CombinedPages = 1 << 4,
        RegistryCache = 1 << 5,
        SmartDefault = WorkingSets | StandbyList | ModifiedPages | SystemFileCache | CombinedPages | RegistryCache
    }

    /// <summary>
    /// Native Windows RAM optimizer combining safe foreground-aware process working-set trimming
    /// with NTAPI kernel memory list commands (Standby List, Modified Pages, System File Cache,
    /// Combined Page List, Registry Cache). Works without elevation for user apps and supports
    /// full kernel-level Deep Clean when elevated (or via one-click elevated --clean-ram helper).
    /// </summary>
    public static class MemoryOptimizerService
    {
        private const int SystemFileCacheInformation = 21;
        private const int SystemMemoryListInformation = 80;
        private const int SystemCombinePhysicalMemoryInformation = 130;
        private const int SystemRegistryReconciliationInformation = 155;

        private const int MemoryEmptyWorkingSets = 2;
        private const int MemoryFlushModifiedList = 3;
        private const int MemoryPurgeStandbyList = 4;
        private const int MemoryPurgeLowPriorityStandbyList = 5;

        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;

        private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "Idle", "System", "Registry", "smss", "csrss", "wininit", "services", "lsass",
            "dwm", "audiodg", "Memory Compression", "fontdrvhost", "sihost"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct TOKEN_PRIVILEGES
        {
            public int PrivilegeCount;
            public long Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_FILECACHE_INFORMATION_64
        {
            public long CurrentSize;
            public long PeakSize;
            public uint PageFaultCount;
            public long MinimumWorkingSet;
            public long MaximumWorkingSet;
            public long CurrentSizeIncludingTransitionInPages;
            public long PeakSizeIncludingTransitionInPages;
            public uint TransitionRePurposeCount;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_COMBINE_INFORMATION_EX
        {
            public IntPtr Handle;
            public UIntPtr PagesCombined;
            public uint Flags;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("ntdll.dll", SetLastError = true)]
        private static extern int NtSetSystemInformation(int systemInformationClass, IntPtr systemInformation, uint systemInformationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetSystemFileCacheSize(IntPtr minimumFileCacheSize, IntPtr maximumFileCacheSize, int flags);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out long lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private static readonly object Sync = new();
        private static readonly MemorySnapshot _snapshot = new() { IsElevated = CheckIsElevated() };
        private static long _lastScanMs;
        private static long _lastAutoCleanMs;
        private static int _cleanRunning;

        public static bool IsElevated => _snapshot.IsElevated;

        private static bool CheckIsElevated()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static MemorySnapshot GetSnapshot(bool refreshTopApps = false)
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                lock (Sync)
                {
                    _snapshot.TotalBytes = (long)ms.ullTotalPhys;
                    _snapshot.AvailableBytes = (long)ms.ullAvailPhys;
                    _snapshot.UsedBytes = Math.Max(0, _snapshot.TotalBytes - _snapshot.AvailableBytes);
                    _snapshot.LoadPercent = (int)Math.Clamp(ms.dwMemoryLoad, 0u, 100u);
                }
            }

            long now = Environment.TickCount64;
            if (refreshTopApps && now - Interlocked.Read(ref _lastScanMs) >= 2400)
            {
                Interlocked.Exchange(ref _lastScanMs, now);
                _ = Task.Run(RefreshTopAppsBackground);
            }

            lock (Sync)
            {
                return new MemorySnapshot
                {
                    TotalBytes = _snapshot.TotalBytes,
                    UsedBytes = _snapshot.UsedBytes,
                    AvailableBytes = _snapshot.AvailableBytes,
                    LoadPercent = _snapshot.LoadPercent,
                    LastFreedBytes = _snapshot.LastFreedBytes,
                    SessionFreedBytes = _snapshot.SessionFreedBytes,
                    LastCleanedMs = _snapshot.LastCleanedMs,
                    IsCleaning = _snapshot.IsCleaning,
                    IsElevated = _snapshot.IsElevated,
                    StatusText = _snapshot.StatusText,
                    TopApps = new List<MemoryAppEntry>(_snapshot.TopApps)
                };
            }
        }

        private static void RefreshTopAppsBackground()
        {
            try
            {
                var grouped = new Dictionary<string, (long Bytes, int Count)>(StringComparer.OrdinalIgnoreCase);
                int ownPid = Environment.ProcessId;
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id <= 4) continue;
                        string name = p.ProcessName;
                        if (ProtectedProcesses.Contains(name)) continue;
                        long ws = p.WorkingSet64;
                        if (ws < 24L * 1024 * 1024) continue; // Skip tiny <24 MB helpers
                        string display = p.Id == ownPid ? "OpenPixel" : FormatAppName(name);
                        if (grouped.TryGetValue(display, out var cur))
                            grouped[display] = (cur.Bytes + ws, cur.Count + 1);
                        else
                            grouped[display] = (ws, 1);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                var top = grouped
                    .OrderByDescending(kv => kv.Value.Bytes)
                    .Take(3)
                    .Select(kv => new MemoryAppEntry { Name = kv.Key, Bytes = kv.Value.Bytes, ProcessCount = kv.Value.Count })
                    .ToList();

                lock (Sync) { _snapshot.TopApps = top; }
                WindowsSystemHooks.RequestUiWake();
            }
            catch { }
        }

        public static void CleanAsync(MemoryCleanAreas areas, bool protectForeground = true, Action onComplete = null)
        {
            if (Interlocked.CompareExchange(ref _cleanRunning, 1, 0) != 0) return;
            lock (Sync)
            {
                _snapshot.IsCleaning = true;
                _snapshot.StatusText = "Cleaning RAM...";
            }
            WindowsSystemHooks.RequestUiWake();

            _ = Task.Run(() =>
            {
                try
                {
                    long freed = RunCleanSync(areas, protectForeground);
                    lock (Sync)
                    {
                        _snapshot.LastFreedBytes = Math.Max(0, freed);
                        _snapshot.SessionFreedBytes += Math.Max(0, freed);
                        _snapshot.LastCleanedMs = Environment.TickCount64;
                        _snapshot.IsCleaning = false;
                        _snapshot.StatusText = freed > 2L * 1024 * 1024
                            ? $"Freed {FormatBytes(freed)}"
                            : "RAM already clean";
                    }
                    RefreshTopAppsBackground();
                }
                catch
                {
                    lock (Sync)
                    {
                        _snapshot.IsCleaning = false;
                        _snapshot.StatusText = "Clean finished";
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _cleanRunning, 0);
                    WindowsSystemHooks.RequestUiWake();
                    try { onComplete?.Invoke(); } catch { }
                }
            });
        }

        public static void TrimAppAsync(string appDisplayName)
        {
            if (string.IsNullOrWhiteSpace(appDisplayName)) return;
            if (Interlocked.CompareExchange(ref _cleanRunning, 1, 0) != 0) return;
            lock (Sync)
            {
                _snapshot.IsCleaning = true;
                _snapshot.StatusText = $"Trimming {appDisplayName}...";
            }
            WindowsSystemHooks.RequestUiWake();

            _ = Task.Run(() =>
            {
                try
                {
                    long beforeAvail = QueryAvailableBytes();
                    int trimmed = 0;
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            if (p.Id <= 4) continue;
                            string disp = p.Id == Environment.ProcessId ? "OpenPixel" : FormatAppName(p.ProcessName);
                            if (string.Equals(disp, appDisplayName, StringComparison.OrdinalIgnoreCase))
                            {
                                if (EmptyWorkingSet(p.Handle)) trimmed++;
                            }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }

                    Thread.Sleep(90);
                    long afterAvail = QueryAvailableBytes();
                    long freed = Math.Max(0, afterAvail - beforeAvail);
                    lock (Sync)
                    {
                        _snapshot.LastFreedBytes = freed;
                        _snapshot.SessionFreedBytes += freed;
                        _snapshot.LastCleanedMs = Environment.TickCount64;
                        _snapshot.IsCleaning = false;
                        _snapshot.StatusText = freed > 1024 * 1024
                            ? $"Trimmed {appDisplayName} · {FormatBytes(freed)}"
                            : (trimmed > 0 ? $"Trimmed {appDisplayName}" : $"Access limited on {appDisplayName}");
                    }
                    RefreshTopAppsBackground();
                }
                catch
                {
                    lock (Sync) { _snapshot.IsCleaning = false; }
                }
                finally
                {
                    Interlocked.Exchange(ref _cleanRunning, 0);
                    WindowsSystemHooks.RequestUiWake();
                }
            });
        }

        /// <summary>
        /// Triggers a one-click elevated deep clean (Standby List, Modified Pages, System File Cache,
        /// Combined Pages, Working Sets) via a short-lived elevated OpenPixel --clean-ram subprocess
        /// when not already running as admin.
        /// </summary>
        public static void DeepCleanElevatedAsync()
        {
            if (_snapshot.IsElevated)
            {
                CleanAsync(MemoryCleanAreas.SmartDefault, protectForeground: false);
                return;
            }
            if (Interlocked.CompareExchange(ref _cleanRunning, 1, 0) != 0) return;
            lock (Sync)
            {
                _snapshot.IsCleaning = true;
                _snapshot.StatusText = "Deep cleaning (Admin)...";
            }
            WindowsSystemHooks.RequestUiWake();

            _ = Task.Run(() =>
            {
                try
                {
                    long beforeAvail = QueryAvailableBytes();
                    string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exe))
                    {
                        var psi = new ProcessStartInfo(exe, "--clean-ram")
                        {
                            UseShellExecute = true,
                            Verb = "runas",
                            WindowStyle = ProcessWindowStyle.Hidden
                        };
                        using var proc = Process.Start(psi);
                        proc?.WaitForExit(15000);
                    }
                    Thread.Sleep(120);
                    long afterAvail = QueryAvailableBytes();
                    long freed = Math.Max(0, afterAvail - beforeAvail);
                    lock (Sync)
                    {
                        _snapshot.LastFreedBytes = freed;
                        _snapshot.SessionFreedBytes += freed;
                        _snapshot.LastCleanedMs = Environment.TickCount64;
                        _snapshot.IsCleaning = false;
                        _snapshot.StatusText = freed > 2L * 1024 * 1024
                            ? $"Deep cleaned · {FormatBytes(freed)}"
                            : "Deep clean finished";
                    }
                    RefreshTopAppsBackground();
                }
                catch
                {
                    lock (Sync)
                    {
                        _snapshot.IsCleaning = false;
                        _snapshot.StatusText = "Admin prompt cancelled";
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _cleanRunning, 0);
                    WindowsSystemHooks.RequestUiWake();
                }
            });
        }

        /// <summary>
        /// Continuous "Keep RAM Low" mode: gently trims idle background app working sets
        /// (and kernel standby/cache if elevated) every 25s while protecting the active foreground app & games.
        /// </summary>
        public static void CheckAutoClean(bool enabled, int thresholdPercent, bool isFullscreenGame)
        {
            if (!enabled || isFullscreenGame) return;
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastAutoCleanMs) < 25000) return;
            Interlocked.Exchange(ref _lastAutoCleanMs, now);
            CleanAsync(MemoryCleanAreas.SmartDefault, protectForeground: true);
        }

        public static long RunCleanSync(MemoryCleanAreas areas, bool protectForeground)
        {
            long beforeAvail = QueryAvailableBytes();

            // 1. Safe user-mode & kernel working-set trimming
            if ((areas & MemoryCleanAreas.WorkingSets) != 0)
            {
                uint fgPid = 0;
                if (protectForeground)
                {
                    IntPtr fg = GetForegroundWindow();
                    if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fgPid);
                }

                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id <= 4) continue;
                        if (protectForeground && fgPid != 0 && (uint)p.Id == fgPid) continue;
                        if (ProtectedProcesses.Contains(p.ProcessName)) continue;
                        EmptyWorkingSet(p.Handle);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                // Kernel-level EmptyWorkingSets (succeeds when elevated)
                TryNtMemoryListCommand(MemoryEmptyWorkingSets);
            }

            // 2. Modified Page List flush (flushes dirty pages before purging standby)
            if ((areas & MemoryCleanAreas.ModifiedPages) != 0)
                TryNtMemoryListCommand(MemoryFlushModifiedList);

            // 3. Standby List purge (low-priority first, then full standby list — biggest RAM win on Windows!)
            if ((areas & MemoryCleanAreas.StandbyList) != 0)
            {
                TryNtMemoryListCommand(MemoryPurgeLowPriorityStandbyList);
                TryNtMemoryListCommand(MemoryPurgeStandbyList);
            }

            // 4. System File Cache flush
            if ((areas & MemoryCleanAreas.SystemFileCache) != 0)
                TryFlushSystemFileCache();

            // 5. Combined Page List (deduplicates identical memory pages across processes)
            if ((areas & MemoryCleanAreas.CombinedPages) != 0)
                TryCombinePhysicalMemory();

            // 6. Registry Cache reconciliation
            if ((areas & MemoryCleanAreas.RegistryCache) != 0)
            {
                try { NtSetSystemInformation(SystemRegistryReconciliationInformation, IntPtr.Zero, 0); } catch { }
            }

            // Compact OpenPixel's own managed heap as well
            try { GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true); } catch { }

            Thread.Sleep(100);
            long afterAvail = QueryAvailableBytes();
            return Math.Max(0, afterAvail - beforeAvail);
        }

        private static long QueryAvailableBytes()
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref ms) ? (long)ms.ullAvailPhys : 0;
        }

        private static bool EnablePrivilege(string privilegeName)
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                    return false;
                if (!LookupPrivilegeValue(null, privilegeName, out long luid))
                    return false;
                var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) &&
                       Marshal.GetLastWin32Error() == 0;
            }
            catch { return false; }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        private static void TryNtMemoryListCommand(int command)
        {
            if (!EnablePrivilege("SeProfileSingleProcessPrivilege")) return;
            GCHandle h = GCHandle.Alloc(command, GCHandleType.Pinned);
            try
            {
                NtSetSystemInformation(SystemMemoryListInformation, h.AddrOfPinnedObject(), sizeof(int));
            }
            catch { }
            finally { if (h.IsAllocated) h.Free(); }
        }

        private static void TryFlushSystemFileCache()
        {
            if (!EnablePrivilege("SeIncreaseQuotaPrivilege")) return;
            try
            {
                if (Environment.Is64BitOperatingSystem)
                {
                    var info = new SYSTEM_FILECACHE_INFORMATION_64 { MinimumWorkingSet = -1L, MaximumWorkingSet = -1L };
                    GCHandle h = GCHandle.Alloc(info, GCHandleType.Pinned);
                    try
                    {
                        NtSetSystemInformation(SystemFileCacheInformation, h.AddrOfPinnedObject(), (uint)Marshal.SizeOf<SYSTEM_FILECACHE_INFORMATION_64>());
                    }
                    finally { if (h.IsAllocated) h.Free(); }
                }
                SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0);
            }
            catch { }
        }

        private static void TryCombinePhysicalMemory()
        {
            if (!EnablePrivilege("SeProfileSingleProcessPrivilege")) return;
            var info = new MEMORY_COMBINE_INFORMATION_EX();
            GCHandle h = GCHandle.Alloc(info, GCHandleType.Pinned);
            try
            {
                NtSetSystemInformation(SystemCombinePhysicalMemoryInformation, h.AddrOfPinnedObject(), (uint)Marshal.SizeOf<MEMORY_COMBINE_INFORMATION_EX>());
            }
            catch { }
            finally { if (h.IsAllocated) h.Free(); }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 MB";
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            if (gb >= 1.0) return $"{gb:0.00} GB";
            double mb = bytes / (1024.0 * 1024.0);
            return $"{mb:0} MB";
        }

        private static string FormatAppName(string procName)
        {
            if (string.IsNullOrWhiteSpace(procName)) return "App";
            return procName.ToLowerInvariant() switch
            {
                "msedge" => "Edge",
                "msedgewebview2" => "WebView2",
                "chrome" => "Chrome",
                "firefox" => "Firefox",
                "opera" => "Opera",
                "brave" => "Brave",
                "discord" => "Discord",
                "spotify" => "Spotify",
                "code" => "VS Code",
                "explorer" => "Explorer",
                "antigravity" => "Antigravity",
                _ => char.ToUpperInvariant(procName[0]) + procName.Substring(1)
            };
        }
    }
}
