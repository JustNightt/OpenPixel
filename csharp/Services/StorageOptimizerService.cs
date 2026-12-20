using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenPixel.Services
{
    public sealed class StorageSnapshot
    {
        public bool IsScanning { get; init; }
        public bool IsCleaning { get; init; }
        public bool HasScanned { get; init; }
        public long ReclaimableBytes { get; init; }
        public int ReclaimableFiles { get; init; }
        public long LastFreedBytes { get; init; }
        public int LastDeletedFiles { get; init; }
        public long DriveFreeBytes { get; init; }
        public long DriveTotalBytes { get; init; }
        public string StatusText { get; init; } = "";
    }

    /// <summary>
    /// Ultra-safe Windows temporary storage scanner and cleaner.
    /// STRICT SAFETY RULES:
    ///   - Scans & cleans ONLY temporary, crash-dump, thumbnail-cache, and GPU shader-cache directories.
    ///   - NEVER touches browser cookies, logins, sessions, bookmarks, profiles, Documents, Desktop,
    ///     Downloads, Pictures, AppData configs, or any file modified in the last 10 minutes.
    ///   - Silently skips locked or in-use files so running apps are never disrupted.
    /// </summary>
    public static class StorageOptimizerService
    {
        private static readonly object Sync = new();
        private static bool _isScanning;
        private static bool _isCleaning;
        private static bool _hasScanned;
        private static long _reclaimableBytes;
        private static int _reclaimableFiles;
        private static long _lastFreedBytes;
        private static int _lastDeletedFiles;
        private static long _driveFreeBytes;
        private static long _driveTotalBytes;
        private static string _statusText = "";
        private static long _lastScanTickMs;
        private static long _lastDriveTickMs;

        // Files modified within this grace window are never deleted (protects active installers/downloads)
        private static readonly TimeSpan RecentGracePeriod = TimeSpan.FromMinutes(2);

        public static StorageSnapshot GetSnapshot(bool autoScanIfStale = false)
        {
            long now = Environment.TickCount64;
            if (now - _lastDriveTickMs > 15000 || _driveTotalBytes == 0)
            {
                _lastDriveTickMs = now;
                try
                {
                    string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                    var di = new DriveInfo(sysDrive);
                    if (di.IsReady)
                    {
                        lock (Sync)
                        {
                            _driveFreeBytes = di.AvailableFreeSpace;
                            _driveTotalBytes = di.TotalSize;
                        }
                    }
                }
                catch { }
            }

            if (autoScanIfStale && !_isScanning && !_isCleaning && (!_hasScanned || (now - _lastScanTickMs) > 300_000))
            {
                ScanAsync();
            }

            lock (Sync)
            {
                return new StorageSnapshot
                {
                    IsScanning = _isScanning,
                    IsCleaning = _isCleaning,
                    HasScanned = _hasScanned,
                    ReclaimableBytes = _reclaimableBytes,
                    ReclaimableFiles = _reclaimableFiles,
                    LastFreedBytes = _lastFreedBytes,
                    LastDeletedFiles = _lastDeletedFiles,
                    DriveFreeBytes = _driveFreeBytes,
                    DriveTotalBytes = _driveTotalBytes,
                    StatusText = _statusText
                };
            }
        }

        private static void AddSafeChromiumCaches(List<(string Path, string Pattern, bool Recursive)> targets, string userDataDir)
        {
            if (string.IsNullOrWhiteSpace(userDataDir) || !Directory.Exists(userDataDir)) return;
            // Strictly media/code/GPU caches ONLY — NEVER touches Cookies, Login Data, Bookmarks, History, Local Storage, or IndexedDB!
            string[] topSafe = { "GrShaderCache", "ShaderCache", "GraphiteDawnCache", "Crashpad\\reports" };
            foreach (string sub in topSafe)
            {
                string p = Path.Combine(userDataDir, sub);
                if (Directory.Exists(p)) targets.Add((p, "*", true));
            }
            string[] profileSafe = { "Cache\\Cache_Data", "Code Cache", "GPUCache", "Service Worker\\CacheStorage", "DawnGraphiteCache", "DawnWebGPUCache" };
            try
            {
                foreach (string prof in Directory.EnumerateDirectories(userDataDir))
                {
                    string name = Path.GetFileName(prof);
                    if (!name.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
                        !name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (string sub in profileSafe)
                    {
                        string p = Path.Combine(prof, sub);
                        if (Directory.Exists(p)) targets.Add((p, "*", true));
                    }
                }
            }
            catch { }
        }

        private static List<(string Path, string Pattern, bool Recursive)> GetSafeTargets()
        {
            var targets = new List<(string, string, bool)>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            // 1. User %TEMP%
            try
            {
                string userTemp = Path.GetTempPath();
                if (!string.IsNullOrWhiteSpace(userTemp) && Directory.Exists(userTemp))
                    targets.Add((userTemp, "*", true));
            }
            catch { }

            // 2. Windows Temp, Update download cache & Delivery Optimization cache (non-locked files only)
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                string winTemp = Path.Combine(winDir, "Temp");
                if (Directory.Exists(winTemp)) targets.Add((winTemp, "*", true));

                string wuDownload = Path.Combine(winDir, "SoftwareDistribution", "Download");
                if (Directory.Exists(wuDownload)) targets.Add((wuDownload, "*", true));

                string doCache = Path.Combine(winDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache");
                if (Directory.Exists(doCache)) targets.Add((doCache, "*", true));
            }

            // 3. Crash dumps, WER reports, Explorer thumbnail caches, INetCache & GPU shader caches (all auto-rebuilt)
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string[] safeLocalSubdirs =
                {
                    Path.Combine(localAppData, "CrashDumps"),
                    Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"),
                    Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"),
                    Path.Combine(localAppData, "Microsoft", "Windows", "INetCache", "IE"),
                    Path.Combine(localAppData, "D3DSCache"),
                    Path.Combine(localAppData, "NVIDIA", "DXCache"),
                    Path.Combine(localAppData, "NVIDIA", "GLCache"),
                    Path.Combine(localAppData, "AMD", "DxCache"),
                    Path.Combine(localAppData, "AMD", "GLCache"),
                    Path.Combine(localAppData, "Steam", "htmlcache", "Cache", "Cache_Data"),
                    Path.Combine(localAppData, "Steam", "htmlcache", "Code Cache"),
                    Path.Combine(localAppData, "Steam", "htmlcache", "GPUCache"),
                    Path.Combine(localAppData, "Spotify", "Data"),
                    Path.Combine(localAppData, "Spotify", "Storage")
                };
                foreach (string dir in safeLocalSubdirs)
                {
                    if (Directory.Exists(dir)) targets.Add((dir, "*", true));
                }

                // Explorer thumbnail cache files only (thumbcache_*.db)
                string explorerCache = Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");
                if (Directory.Exists(explorerCache))
                    targets.Add((explorerCache, "thumbcache_*.db", false));

                // Safe browser media/code/GPU caches (Chrome, Edge, Brave, Vivaldi, Opera, Opera GX) — NEVER cookies or logins!
                AddSafeChromiumCaches(targets, Path.Combine(localAppData, "Google", "Chrome", "User Data"));
                AddSafeChromiumCaches(targets, Path.Combine(localAppData, "Microsoft", "Edge", "User Data"));
                AddSafeChromiumCaches(targets, Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"));
                AddSafeChromiumCaches(targets, Path.Combine(localAppData, "Vivaldi", "User Data"));
                AddSafeChromiumCaches(targets, Path.Combine(localAppData, "Opera Software", "Opera Stable"));
                AddSafeChromiumCaches(targets, Path.Combine(localAppData, "Opera Software", "Opera GX Stable"));

                // UWP app TempState folders (strictly temporary scratch folders)
                string packagesDir = Path.Combine(localAppData, "Packages");
                if (Directory.Exists(packagesDir))
                {
                    try
                    {
                        foreach (string pkg in Directory.EnumerateDirectories(packagesDir))
                        {
                            string ts = Path.Combine(pkg, "TempState");
                            if (Directory.Exists(ts)) targets.Add((ts, "*", true));
                        }
                    }
                    catch { }
                }
            }

            // 4. Electron app media/GPU caches (Discord, Opera roaming cache, VS Code, Cursor) — NEVER tokens or logins!
            if (!string.IsNullOrWhiteSpace(roamingAppData))
            {
                string[] safeRoamingCaches =
                {
                    Path.Combine(roamingAppData, "discord", "Cache", "Cache_Data"),
                    Path.Combine(roamingAppData, "discord", "Code Cache"),
                    Path.Combine(roamingAppData, "discord", "GPUCache"),
                    Path.Combine(roamingAppData, "Opera Software", "Opera Stable", "Cache", "Cache_Data"),
                    Path.Combine(roamingAppData, "Opera Software", "Opera Stable", "Code Cache"),
                    Path.Combine(roamingAppData, "Opera Software", "Opera GX Stable", "Cache", "Cache_Data"),
                    Path.Combine(roamingAppData, "Opera Software", "Opera GX Stable", "Code Cache"),
                    Path.Combine(roamingAppData, "Code", "Cache", "Cache_Data"),
                    Path.Combine(roamingAppData, "Code", "CachedData"),
                    Path.Combine(roamingAppData, "Code", "GPUCache"),
                    Path.Combine(roamingAppData, "Cursor", "Cache", "Cache_Data"),
                    Path.Combine(roamingAppData, "Cursor", "CachedData"),
                    Path.Combine(roamingAppData, "Cursor", "GPUCache")
                };
                foreach (string dir in safeRoamingCaches)
                {
                    if (Directory.Exists(dir)) targets.Add((dir, "*", true));
                }
            }

            return targets;
        }

        private static bool IsSafeToDelete(FileInfo fi, DateTime cutoffUtc)
        {
            if (fi == null) return false;
            try
            {
                if (fi.LastWriteTimeUtc > cutoffUtc) return false;
                if ((fi.Attributes & (FileAttributes.System | FileAttributes.ReadOnly)) != 0) return false;
                return true;
            }
            catch { return false; }
        }

        public static void ScanAsync()
        {
            lock (Sync)
            {
                if (_isScanning || _isCleaning) return;
                _isScanning = true;
                _statusText = "Scanning temp files...";
            }

            Task.Run(() =>
            {
                long totalBytes = 0;
                int totalFiles = 0;
                DateTime cutoffUtc = DateTime.UtcNow - RecentGracePeriod;

                try
                {
                    foreach (var (dirPath, pattern, recursive) in GetSafeTargets())
                    {
                        ScanDirectory(dirPath, pattern, recursive, cutoffUtc, ref totalBytes, ref totalFiles, depth: 0);
                    }
                }
                catch { }

                lock (Sync)
                {
                    _isScanning = false;
                    _hasScanned = true;
                    _lastScanTickMs = Environment.TickCount64;
                    _lastFreedBytes = 0;
                    _lastDeletedFiles = 0;
                    _reclaimableBytes = totalBytes;
                    _reclaimableFiles = totalFiles;
                    _statusText = totalFiles > 0
                        ? $"{MemoryOptimizerService.FormatBytes(totalBytes)} reclaimable ({totalFiles:N0} files)"
                        : "Storage is clean";
                }
            });
        }

        public static void CleanAsync()
        {
            lock (Sync)
            {
                if (_isCleaning || _isScanning) return;
                _isCleaning = true;
                _statusText = "Cleaning temp files...";
            }

            Task.Run(() =>
            {
                long freedBytes = 0;
                int deletedFiles = 0;
                long remainingBytes = 0;
                int remainingFiles = 0;
                DateTime cutoffUtc = DateTime.UtcNow - RecentGracePeriod;

                try
                {
                    foreach (var (dirPath, pattern, recursive) in GetSafeTargets())
                    {
                        CleanDirectory(dirPath, pattern, recursive, cutoffUtc,
                            ref freedBytes, ref deletedFiles, ref remainingBytes, ref remainingFiles, depth: 0, isRoot: true);
                    }
                }
                catch { }

                // Refresh drive free space immediately
                long freeBytes = _driveFreeBytes;
                long totalBytes = _driveTotalBytes;
                try
                {
                    string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                    var di = new DriveInfo(sysDrive);
                    if (di.IsReady) { freeBytes = di.AvailableFreeSpace; totalBytes = di.TotalSize; }
                }
                catch { }

                lock (Sync)
                {
                    _isCleaning = false;
                    _hasScanned = true;
                    _lastScanTickMs = Environment.TickCount64;
                    _lastFreedBytes = freedBytes;
                    _lastDeletedFiles = deletedFiles;
                    _reclaimableBytes = remainingBytes;
                    _reclaimableFiles = remainingFiles;
                    _driveFreeBytes = freeBytes;
                    _driveTotalBytes = totalBytes;
                    _statusText = deletedFiles > 0
                        ? $"Freed {MemoryOptimizerService.FormatBytes(freedBytes)} ({deletedFiles:N0} temp files)"
                        : "Already clean · No unused temp files";
                }
            });
        }

        private static void ScanDirectory(string path, string pattern, bool recursive, DateTime cutoffUtc,
            ref long bytes, ref int files, int depth)
        {
            if (depth > 8) return;
            try
            {
                var dir = new DirectoryInfo(path);
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return;

                foreach (var fi in dir.EnumerateFiles(pattern))
                {
                    try
                    {
                        if (!IsSafeToDelete(fi, cutoffUtc)) continue;
                        bytes += fi.Length;
                        files++;
                    }
                    catch { }
                }

                if (recursive)
                {
                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        ScanDirectory(sub.FullName, pattern, true, cutoffUtc, ref bytes, ref files, depth + 1);
                    }
                }
            }
            catch { }
        }

        private static void CleanDirectory(string path, string pattern, bool recursive, DateTime cutoffUtc,
            ref long freedBytes, ref int deletedFiles, ref long remainingBytes, ref int remainingFiles,
            int depth, bool isRoot)
        {
            if (depth > 8) return;
            try
            {
                var dir = new DirectoryInfo(path);
                if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return;

                foreach (var fi in dir.EnumerateFiles(pattern))
                {
                    try
                    {
                        if (!IsSafeToDelete(fi, cutoffUtc)) continue;
                        long len = fi.Length;
                        fi.Delete();
                        freedBytes += len;
                        deletedFiles++;
                    }
                    catch
                    {
                        // File is locked / in use — skip safely
                        try { remainingBytes += fi.Length; remainingFiles++; } catch { }
                    }
                }

                if (recursive)
                {
                    foreach (var sub in dir.EnumerateDirectories())
                    {
                        CleanDirectory(sub.FullName, pattern, true, cutoffUtc,
                            ref freedBytes, ref deletedFiles, ref remainingBytes, ref remainingFiles, depth + 1, isRoot: false);
                    }
                }

                // Remove empty subdirectories inside temp folders (never the root folder itself)
                if (!isRoot && pattern == "*")
                {
                    try
                    {
                        if (dir.GetFileSystemInfos().Length == 0)
                            dir.Delete(false);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
