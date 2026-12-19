using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenPixel.Services
{
    /// <summary>
    /// Live state of local Claude Code sessions, read from the small status file each
    /// running CLI keeps at ~/.claude/sessions/&lt;pid&gt;.json ("busy" while working,
    /// "idle" when it is waiting for your next prompt). Windows and running WSL distros
    /// are both read; a stopped distro is never touched. Nothing is sent anywhere.
    /// </summary>
    public static class ClaudeCodeSessions
    {
        public sealed class Session
        {
            public string Name = "";
            public string Status = "";   // raw value from the file
            public DateTime SinceUtc;     // when the status last changed
            public bool JustFinished;     // went busy -> idle in the last minute
            public bool IsBusy => Status.Equals("busy", StringComparison.OrdinalIgnoreCase);
            public bool IsIdle => Status.Equals("idle", StringComparison.OrdinalIgnoreCase);
        }

        private static readonly object Gate = new();
        private static List<Session> _sessions = new();
        private static readonly Dictionary<string, (string Status, DateTime FinishedUtc)> _last = new();
        private static long _checkedMs;
        private static int _running;

        /// <summary>Latest sessions, busy first. Starts a background refresh at most every 3 s.</summary>
        public static List<Session> Snapshot()
        {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref _checkedMs) > 3000 && Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            {
                Volatile.Write(ref _checkedMs, now);
                Task.Run(() =>
                {
                    try { Refresh(); }
                    finally { Interlocked.Exchange(ref _running, 0); }
                });
            }
            lock (Gate) return new List<Session>(_sessions);
        }

        private static void Refresh()
        {
            var found = new List<(string Key, Session S)>();
            string winDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "sessions");
            ReadDir(winDir, pid => IsWindowsPidAlive(pid), "win", found);

            foreach (string distro in WslPaths.RunningDistros())
            {
                string root = @"\\wsl.localhost\" + distro;
                foreach (string claudeDir in WslPaths.HomeFolders(new[] { distro }, ".claude"))
                    ReadDir(Path.Combine(claudeDir, "sessions"), pid => Directory.Exists(Path.Combine(root, "proc", pid.ToString())), distro, found);
            }

            DateTime nowUtc = DateTime.UtcNow;
            var list = new List<Session>();
            bool changed;
            lock (Gate)
            {
                var seen = new HashSet<string>();
                foreach (var (key, s) in found)
                {
                    seen.Add(key);
                    if (_last.TryGetValue(key, out var prev))
                    {
                        DateTime finished = prev.FinishedUtc;
                        if (prev.Status.Equals("busy", StringComparison.OrdinalIgnoreCase) && s.IsIdle) finished = nowUtc;
                        _last[key] = (s.Status, finished);
                        s.JustFinished = s.IsIdle && nowUtc - finished < TimeSpan.FromMinutes(1);
                    }
                    else _last[key] = (s.Status, DateTime.MinValue);
                    list.Add(s);
                }
                foreach (string gone in new List<string>(_last.Keys)) if (!seen.Contains(gone)) _last.Remove(gone);

                list.Sort((a, b) =>
                {
                    int rank(Session x) => x.IsBusy ? 0 : x.JustFinished ? 1 : x.IsIdle ? 3 : 2;
                    int c = rank(a).CompareTo(rank(b));
                    return c != 0 ? c : b.SinceUtc.CompareTo(a.SinceUtc);
                });
                changed = !SameAs(_sessions, list);
                _sessions = list;
            }
            if (changed) WindowsSystemHooks.RequestUiWake();
        }

        private static bool SameAs(List<Session> a, List<Session> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; ++i)
                if (a[i].Name != b[i].Name || a[i].Status != b[i].Status || a[i].JustFinished != b[i].JustFinished) return false;
            return true;
        }

        private static void ReadDir(string dir, Func<int, bool> isAlive, string domain, List<(string, Session)> into)
        {
            string[] files;
            try
            {
                if (!Directory.Exists(dir)) return;
                files = Directory.GetFiles(dir, "*.json");
            }
            catch { return; }

            foreach (string file in files)
            {
                try
                {
                    // The file is tiny and only these fields are read; it holds no credentials.
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
                    JsonElement r = doc.RootElement;
                    if (!r.TryGetProperty("pid", out JsonElement pidEl) || !pidEl.TryGetInt32(out int pid)) continue;
                    // A crashed CLI leaves its file behind: only list live processes.
                    if (!isAlive(pid)) continue;
                    string status = r.TryGetProperty("status", out JsonElement st) ? st.GetString() ?? "" : "";
                    string name = r.TryGetProperty("name", out JsonElement nm) ? nm.GetString() ?? "" : "";
                    if (name.Length == 0 && r.TryGetProperty("cwd", out JsonElement cwd))
                        name = Path.GetFileName((cwd.GetString() ?? "").TrimEnd('/', '\\'));
                    long sinceMs = r.TryGetProperty("statusUpdatedAt", out JsonElement su) && su.TryGetInt64(out long v) ? v : 0;
                    into.Add(($"{domain}:{pid}", new Session
                    {
                        Name = name.Length > 0 ? name : "Claude Code",
                        Status = status,
                        SinceUtc = sinceMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(sinceMs).UtcDateTime : DateTime.MinValue
                    }));
                }
                catch { }
            }
        }

        private static bool IsWindowsPidAlive(int pid)
        {
            try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
            catch { return false; }
        }

        public static string Ago(DateTime sinceUtc)
        {
            if (sinceUtc == DateTime.MinValue) return "";
            TimeSpan t = DateTime.UtcNow - sinceUtc;
            if (t.TotalMinutes < 1) return "now";
            if (t.TotalHours < 1) return $"{(int)t.TotalMinutes}m";
            if (t.TotalDays < 1) return $"{(int)t.TotalHours}h";
            return $"{(int)t.TotalDays}d";
        }
    }
}
