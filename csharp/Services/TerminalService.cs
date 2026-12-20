using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // A small local shell. Each command runs in its own short-lived process with
    // redirected stdio, so a hung command can be timed out and never freezes the
    // island. The working directory is carried between commands.
    public static class TerminalService
    {
        private static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
        private const int MaxLines = 260;
        private const int MaxCharsPerLine = 4000;
        private const int TimeoutMs = 25000;

        public static void EnsureTabs(GlobalAppState state)
        {
            if (state == null) return;
            lock (state.SyncRoot)
            {
                if (state.TerminalTabs.Count == 0)
                {
                    var tab = new TerminalTabSession
                    {
                        Shell = string.Equals(state.Settings.TerminalShell, "CMD", StringComparison.OrdinalIgnoreCase) ? "CMD" : "PowerShell",
                        Cwd = string.IsNullOrWhiteSpace(state.TerminalCwd) ? (state.Settings.TerminalWorkingDirectory ?? "") : state.TerminalCwd,
                        Scroll = state.TerminalScroll,
                        Busy = state.TerminalBusy
                    };
                    if (state.TerminalLines.Count > 0) tab.Lines.AddRange(state.TerminalLines);
                    state.TerminalTabs.Add(tab);
                    state.ActiveTerminalTabIndex = 0;
                }
                state.ActiveTerminalTabIndex = Math.Clamp(state.ActiveTerminalTabIndex, 0, state.TerminalTabs.Count - 1);
            }
        }

        private static void SaveActiveTab(GlobalAppState state)
        {
            lock (state.SyncRoot)
            {
                if (state.TerminalTabs.Count == 0) return;
                int idx = Math.Clamp(state.ActiveTerminalTabIndex, 0, state.TerminalTabs.Count - 1);
                var tab = state.TerminalTabs[idx];
                tab.Shell = string.Equals(state.Settings.TerminalShell, "CMD", StringComparison.OrdinalIgnoreCase) ? "CMD" : "PowerShell";
                tab.Cwd = state.TerminalCwd ?? "";
                tab.Scroll = state.TerminalScroll;
                tab.Busy = state.TerminalBusy;
                tab.Lines.Clear();
                tab.Lines.AddRange(state.TerminalLines);
            }
        }

        private static void LoadActiveTab(GlobalAppState state)
        {
            lock (state.SyncRoot)
            {
                if (state.TerminalTabs.Count == 0) return;
                int idx = Math.Clamp(state.ActiveTerminalTabIndex, 0, state.TerminalTabs.Count - 1);
                var tab = state.TerminalTabs[idx];
                state.Settings.TerminalShell = tab.Shell;
                state.TerminalCwd = tab.Cwd;
                state.TerminalScroll = tab.Scroll;
                state.TerminalBusy = tab.Busy;
                state.TerminalLines.Clear();
                state.TerminalLines.AddRange(tab.Lines);
            }
        }

        public static void SwitchTab(GlobalAppState state, int newIndex)
        {
            if (state == null) return;
            EnsureTabs(state);
            lock (state.SyncRoot)
            {
                int clamped = Math.Clamp(newIndex, 0, state.TerminalTabs.Count - 1);
                if (clamped == state.ActiveTerminalTabIndex) return;
                SaveActiveTab(state);
                state.ActiveTerminalTabIndex = clamped;
                LoadActiveTab(state);
            }
            WindowsSystemHooks.RequestUiWake();
        }

        public static void NewTab(GlobalAppState state, string shell = null)
        {
            if (state == null) return;
            EnsureTabs(state);
            lock (state.SyncRoot)
            {
                if (state.TerminalTabs.Count >= 5) return;
                SaveActiveTab(state);
                string chosenShell = !string.IsNullOrWhiteSpace(shell)
                    ? shell
                    : (string.Equals(state.Settings.TerminalShell, "CMD", StringComparison.OrdinalIgnoreCase) ? "CMD" : "PowerShell");
                state.TerminalTabs.Add(new TerminalTabSession
                {
                    Shell = chosenShell,
                    Cwd = state.Settings.TerminalWorkingDirectory ?? ""
                });
                state.ActiveTerminalTabIndex = state.TerminalTabs.Count - 1;
                LoadActiveTab(state);
            }
            WindowsSystemHooks.RequestUiWake();
        }

        public static void CloseTab(GlobalAppState state, int idx)
        {
            if (state == null) return;
            EnsureTabs(state);
            lock (state.SyncRoot)
            {
                if (state.TerminalTabs.Count <= 1 || idx < 0 || idx >= state.TerminalTabs.Count) return;
                SaveActiveTab(state);
                state.TerminalTabs.RemoveAt(idx);
                if (state.ActiveTerminalTabIndex >= state.TerminalTabs.Count)
                    state.ActiveTerminalTabIndex = state.TerminalTabs.Count - 1;
                LoadActiveTab(state);
            }
            WindowsSystemHooks.RequestUiWake();
        }

        public static void Run(GlobalAppState state, string raw)
        {
            if (state == null) return;
            EnsureTabs(state);
            string command = (raw ?? "").Trim();
            if (command.Length == 0) return;

            lock (state.SyncRoot)
            {
                state.InlineInputText = "";
                state.TerminalScroll = 0;
            }

            if (command.Equals("clear", StringComparison.OrdinalIgnoreCase) ||
                command.Equals("cls", StringComparison.OrdinalIgnoreCase))
            {
                lock (state.SyncRoot) state.TerminalLines.Clear();
                WindowsSystemHooks.RequestUiWake();
                return;
            }

            if (TryChangeDirectory(state, command)) return;
            if (state.TerminalBusy)
            {
                AddLine(state, "A command is still running. Wait for it to finish.", false, true);
                WindowsSystemHooks.RequestUiWake();
                return;
            }

            AddLine(state, "> " + command, true, false);
            state.TerminalBusy = true;
            string cwd = ResolveCwd(state);
            string shell = state.Settings.TerminalShell ?? "PowerShell";
            WindowsSystemHooks.RequestUiWake();

            _ = Task.Run(async () =>
            {
                string stdout = "";
                string stderr = "";
                int exitCode = -1;
                try
                {
                    (stdout, stderr, exitCode) = await ExecuteAsync(command, cwd, shell).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    stderr = ex.Message;
                }

                lock (state.SyncRoot)
                {
                    state.TerminalBusy = false;
                    AppendOutput(state, stdout, false);
                    AppendOutput(state, stderr, true);
                    if (exitCode > 0 && string.IsNullOrWhiteSpace(stderr))
                        AddLine(state, "Process exited with code " + exitCode + ".", false, true);
                    TrimLines(state);
                }
                WindowsSystemHooks.RequestUiWake();
            });
        }

        public static string ResolveCwd(GlobalAppState state)
        {
            string cwd = state?.TerminalCwd;
            if (string.IsNullOrWhiteSpace(cwd))
                cwd = state?.Settings?.TerminalWorkingDirectory;
            if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
                cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return cwd;
        }

        private static bool TryChangeDirectory(GlobalAppState state, string command)
        {
            string trimmed = command.Trim();
            string rest;
            if (trimmed.Equals("cd", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("chdir", StringComparison.OrdinalIgnoreCase))
            {
                rest = "";
            }
            else if (trimmed.StartsWith("cd ", StringComparison.OrdinalIgnoreCase))
            {
                rest = trimmed.Substring(3).Trim();
            }
            else if (trimmed.StartsWith("chdir ", StringComparison.OrdinalIgnoreCase))
            {
                rest = trimmed.Substring(6).Trim();
            }
            else
            {
                return false;
            }

            if (rest.Length >= 2 && ((rest[0] == '"' && rest[^1] == '"') || (rest[0] == '\'' && rest[^1] == '\'')))
                rest = rest.Substring(1, rest.Length - 2);

            string cwd = ResolveCwd(state);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (rest.Length == 0 || rest == "~")
            {
                rest = home;
            }
            else if (rest.StartsWith("~/", StringComparison.Ordinal) || rest.StartsWith("~\\", StringComparison.Ordinal))
            {
                rest = Path.Combine(home, rest.Substring(2));
            }
            else if (!Path.IsPathRooted(rest))
            {
                rest = Path.Combine(cwd, rest);
            }

            try
            {
                string target = Path.GetFullPath(rest);
                if (!Directory.Exists(target))
                {
                    AddLine(state, "cd: no such folder: " + target, false, true);
                }
                else
                {
                    state.TerminalCwd = target;
                    state.Settings.TerminalWorkingDirectory = target;
                    AddLine(state, target, false, false);
                    ConfigManager.SaveAtomic(state);
                }
            }
            catch (Exception ex)
            {
                AddLine(state, "cd: " + ex.Message, false, true);
            }
            WindowsSystemHooks.RequestUiWake();
            return true;
        }

        public static Task<(string stdout, string stderr, int exitCode)> ExecuteForTest(string command, string shell, string cwd)
            => ExecuteAsync(command, cwd, shell);

        private static async Task<(string stdout, string stderr, int exitCode)> ExecuteAsync(string command, string cwd, string shell)
        {
            bool cmd = shell.Equals("CMD", StringComparison.OrdinalIgnoreCase) ||
                       shell.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);

            var psi = new ProcessStartInfo
            {
                FileName = cmd ? "cmd.exe" : "powershell.exe",
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (cmd)
            {
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/s");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add("chcp 65001>nul & " + command);
            }
            else
            {
                psi.ArgumentList.Add("-NoLogo");
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add("[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; " + command);
            }

            using var process = new Process { StartInfo = psi };
            process.Start();
            try { process.StandardInput.Close(); } catch { }

            Task<string> outTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errTask = process.StandardError.ReadToEndAsync();
            bool exited = process.WaitForExit(TimeoutMs);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }

            string stdout = "";
            string stderr = "";
            try { stdout = await outTask.ConfigureAwait(false); } catch { }
            try { stderr = await errTask.ConfigureAwait(false); } catch { }
            if (!exited)
                stderr = (stderr + Environment.NewLine + "Timed out after " + (TimeoutMs / 1000) + "s.").Trim();

            int code = -1;
            try { code = exited ? process.ExitCode : -1; } catch { }
            return (Clean(stdout), Clean(stderr), code);
        }

        private static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            text = Ansi.Replace(text, "");
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text.Length > 24000) text = text.Substring(0, 24000) + "\n… output truncated";
            return text.TrimEnd();
        }

        private static void AppendOutput(GlobalAppState state, string text, bool isError)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Length > MaxCharsPerLine ? raw.Substring(0, MaxCharsPerLine) + "…" : raw;
                AddLine(state, line, false, isError);
            }
        }

        private static void AddLine(GlobalAppState state, string text, bool command, bool error)
        {
            state.TerminalLines.Add(new TerminalLine { Text = text ?? "", IsCommand = command, IsError = error });
            TrimLines(state);
        }

        private static void TrimLines(GlobalAppState state)
        {
            while (state.TerminalLines.Count > MaxLines)
                state.TerminalLines.RemoveAt(0);
        }
    }
}
