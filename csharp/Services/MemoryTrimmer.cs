using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenPixel.Services
{
    /// <summary>
    /// Gently returns freed managed heap segments and unused native working-set pages
    /// back to Windows when heavy popups (Settings, Wallpaper Picker, Quick Look, Video)
    /// close or when the app is idle, without ever blocking the UI thread.
    /// </summary>
    internal static class MemoryTrimmer
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        private static long _lastTrimMs;
        private static int _trimRunning;

        public static void RequestTrim(bool collect = true, int minIntervalMs = 10000)
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastTrimMs);
            if (now - prev < minIntervalMs) return;
            if (Interlocked.CompareExchange(ref _trimRunning, 1, 0) != 0) return;
            Interlocked.Exchange(ref _lastTrimMs, now);

            _ = Task.Run(() =>
            {
                try
                {
                    if (collect)
                    {
                        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                        GC.WaitForPendingFinalizers();
                        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    }
                    SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _trimRunning, 0);
                }
            });
        }
    }
}
