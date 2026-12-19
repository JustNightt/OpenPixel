using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace OpenPixel.Services
{
    /// <summary>
    /// Finds home folders inside WSL distros. \\wsl.localhost\ cannot be listed, so the
    /// distro names come from the registry. Opening a distro's path starts it if it is
    /// stopped, so callers that poll use <see cref="RunningDistros"/> to leave stopped ones alone.
    /// </summary>
    public static class WslPaths
    {
        private static readonly object Gate = new();
        private static long _runningCheckedMs;
        private static List<string> _running = new();

        public static List<string> RegisteredDistros()
        {
            var distros = new List<string>();
            try
            {
                using RegistryKey lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
                if (lxss == null) return distros;
                foreach (string id in lxss.GetSubKeyNames())
                {
                    using RegistryKey d = lxss.OpenSubKey(id);
                    if (d?.GetValue("DistributionName") is string name && name.Length > 0) distros.Add(name);
                }
            }
            catch { }
            return distros;
        }

        /// <summary>Distros running right now ("wsl --list --running" never starts one). Cached 60 s.</summary>
        public static List<string> RunningDistros()
        {
            lock (Gate)
            {
                long now = Environment.TickCount64;
                if (_runningCheckedMs != 0 && now - _runningCheckedMs < 60_000) return new List<string>(_running);
                _runningCheckedMs = now;
                var result = new List<string>();
                // No registered distro means WSL is not set up: do not spawn wsl.exe at all.
                if (RegisteredDistros().Count > 0)
                {
                    try
                    {
                        var psi = new ProcessStartInfo("wsl.exe", "--list --running --quiet")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            StandardOutputEncoding = Encoding.Unicode // wsl.exe writes UTF-16
                        };
                        using var p = Process.Start(psi);
                        if (p != null)
                        {
                            string text = p.StandardOutput.ReadToEnd();
                            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } }
                            else if (p.ExitCode == 0)
                            {
                                foreach (string line in text.Split('\n'))
                                {
                                    string name = line.Trim().Trim('\0');
                                    if (name.Length > 0) result.Add(name);
                                }
                            }
                        }
                    }
                    catch { }
                }
                _running = result;
                return new List<string>(result);
            }
        }

        /// <summary>Every ~/.claude (or other dot-folder) in the given distros: /home/* and /root.</summary>
        public static IEnumerable<string> HomeFolders(IEnumerable<string> distros, string dotFolder)
        {
            foreach (string distro in distros)
            {
                string root = @"\\wsl.localhost\" + distro;
                string[] homes;
                try { homes = Directory.GetDirectories(Path.Combine(root, "home")); }
                catch { continue; } // not reachable
                foreach (string home in homes) yield return Path.Combine(home, dotFolder);
                yield return Path.Combine(root, "root", dotFolder);
            }
        }
    }
}
