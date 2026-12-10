using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using OpenPixel.Core;
using OpenPixel.Services;

namespace OpenPixel.UI
{
    public static class FeatureActions
    {
        public static void BeginInput(GlobalAppState state, NotchInputKind kind)
        {
            if (state == null) return;
            if (state.InlineInputKind != kind) state.InlineInputText = "";
            state.InlineInputKind = kind;
            state.InlineInputActive = true;
            state.InlineInputFocusMs = ConfigManager.GetTickMs();
            WindowsSystemHooks.RequestUiWake();
        }

        public static void SubmitInlineInput(GlobalAppState state)
        {
            if (state == null || !state.InlineInputActive) return;
            string text = state.InlineInputText;
            if (string.IsNullOrWhiteSpace(text)) return;
            if (state.InlineInputKind == NotchInputKind.Terminal)
                TerminalService.Run(state, text);
            else if (state.InlineInputKind == NotchInputKind.AiChat)
                AiChatService.Send(state, text);
        }

        public static void SetGitHubUsername(GlobalAppState state)
        {
            string value = TextPromptForm.Ask("GitHub username", "Your public GitHub username, without the @. The contribution graph is read from github.com.", state.Settings.GitHubUsername);
            if (value == null) return;
            value = value.Trim().TrimStart('@').Trim();
            state.Settings.GitHubUsername = value;
            state.GitHub.Username = value;
            state.GitHub.HasData = false;
            state.GitHub.Error = "";
            state.GitHub.Days.Clear();
            Save(state);
            GitHubService.EnsureFresh(state, force: true);
        }

        public static void RefreshGitHub(GlobalAppState state) => GitHubService.EnsureFresh(state, force: true);

        public static void CycleTerminalShell(GlobalAppState state)
        {
            state.Settings.TerminalShell = string.Equals(state.Settings.TerminalShell, "CMD", StringComparison.OrdinalIgnoreCase)
                ? "PowerShell" : "CMD";
            Save(state);
        }

        public static void PickTerminalFolder(GlobalAppState state)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Folder the terminal starts in",
                SelectedPath = TerminalService.ResolveCwd(state),
                UseDescriptionForTitle = true
            };
            if (dialog.ShowDialog() != DialogResult.OK) return;
            state.TerminalCwd = dialog.SelectedPath;
            state.Settings.TerminalWorkingDirectory = dialog.SelectedPath;
            Save(state);
        }

        public static void ClearTerminal(GlobalAppState state)
        {
            lock (state.SyncRoot) state.TerminalLines.Clear();
            state.TerminalScroll = 0;
            WindowsSystemHooks.RequestUiWake();
        }

        public static void CycleAiProvider(GlobalAppState state)
        {
            string next = AiProviderPresets.Next(state.Settings.AiProvider);
            var preset = AiProviderPresets.For(next);
            state.Settings.AiProvider = next;
            if (!next.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            {
                state.Settings.AiBaseUrl = preset.BaseUrl;
                state.Settings.AiModel = preset.Model;
            }
            else
            {
                string baseUrl = TextPromptForm.Ask("Custom provider", "OpenAI-compatible base URL, for example http://127.0.0.1:1234/v1", state.Settings.AiBaseUrl);
                if (baseUrl != null) state.Settings.AiBaseUrl = baseUrl.Trim();
                string model = TextPromptForm.Ask("Model", "Model name to send to your endpoint", state.Settings.AiModel);
                if (model != null) state.Settings.AiModel = model.Trim();
            }
            state.AiChatError = "";
            Save(state);
        }

        public static void EditAiModel(GlobalAppState state)
        {
            string value = TextPromptForm.Ask("AI model", "Model name for " + state.Settings.AiProvider, state.Settings.AiModel);
            if (value == null) return;
            state.Settings.AiModel = value.Trim();
            Save(state);
        }

        public static void EditAiBaseUrl(GlobalAppState state)
        {
            string value = TextPromptForm.Ask("AI base URL", "OpenAI-compatible base URL", state.Settings.AiBaseUrl);
            if (value == null) return;
            state.Settings.AiBaseUrl = value.Trim();
            Save(state);
        }

        public static void EditAiKey(GlobalAppState state)
        {
            string provider = state.Settings.AiProvider;
            string current = CredentialStore.Read(FeatureCredentialTargets.AiApiKey(provider));
            string value = TextPromptForm.AskSecret("AI API key", "Stored in Windows Credential Manager for " + provider + ". Leave empty to remove it.",
                string.IsNullOrEmpty(current) ? "" : "saved");
            if (value == null) return;
            if (value == "saved" && !string.IsNullOrEmpty(current)) return;
            if (!CredentialStore.Save(FeatureCredentialTargets.AiApiKey(provider), value))
            {
                state.AiChatError = "Windows could not store that key.";
                WindowsSystemHooks.RequestUiWake();
                return;
            }
            state.AiChatError = "";
            WindowsSystemHooks.RequestUiWake();
        }

        public static void ClearAiChat(GlobalAppState state)
        {
            lock (state.SyncRoot) state.AiChatMessages.Clear();
            state.AiChatError = "";
            state.AiChatScroll = 0;
            WindowsSystemHooks.RequestUiWake();
        }

        public static void ScrollAiChat(GlobalAppState state, int delta)
        {
            int max = Math.Max(0, state.AiChatMessages.Count - 1);
            state.AiChatScroll = Math.Clamp(state.AiChatScroll + delta, 0, max);
            WindowsSystemHooks.RequestUiWake();
        }

        public static void EditDiscordClientId(GlobalAppState state)
        {
            SetupDiscordWizard(state);
        }

        public static void EditDiscordSecret(GlobalAppState state)
        {
            SetupDiscordWizard(state);
        }

        public static void CopyDiscordRedirectUrl()
        {
            try
            {
                WindowsSystemHooks.SuppressNextClipboardUpdate(1200);
                Clipboard.SetText("http://localhost");
            }
            catch { }
        }

        public static void SetupDiscordWizard(GlobalAppState state)
        {
            if (state == null) return;
            using var dlg = new Form
            {
                Text = "Connect Discord to OpenPixel",
                Width = 480,
                Height = 400,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                MaximizeBox = false,
                MinimizeBox = false,
                TopMost = true,
                BackColor = Color.FromArgb(20, 20, 24),
                ForeColor = Color.FromArgb(242, 242, 246),
                Font = new Font("Segoe UI", 9.5f)
            };

            var title = new Label
            {
                Text = "Quick 4-Step Discord Setup (1 time only)",
                Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
                ForeColor = Color.White,
                Left = 20,
                Top = 16,
                Width = 430,
                Height = 24
            };

            var steps = new Label
            {
                Text =
                    "1. Click 'Open Discord Portal' → click 'New Application' → name it OpenPixel.\n" +
                    "2. In the left menu click 'OAuth2' → under 'Redirects' click 'Add Redirect',\n" +
                    "    paste  http://localhost  (click Copy URL below) → click 'Save Changes'.\n" +
                    "3. Still on 'OAuth2', copy your Client ID and click 'Reset Secret' to copy Secret.\n" +
                    "4. Paste both below and click 'Save & Connect' (make sure Discord desktop is open).",
                ForeColor = Color.FromArgb(205, 208, 218),
                Left = 20,
                Top = 44,
                Width = 435,
                Height = 104
            };

            var portalBtn = new Button
            {
                Text = "1. Open Discord Portal",
                Left = 20,
                Top = 152,
                Width = 175,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(88, 101, 242),
                ForeColor = Color.White
            };
            portalBtn.FlatAppearance.BorderSize = 0;
            portalBtn.Click += (_, _) => OpenDiscordDeveloper();

            var copyUrlBtn = new Button
            {
                Text = "2. Copy http://localhost",
                Left = 204,
                Top = 152,
                Width = 175,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(44, 46, 54),
                ForeColor = Color.White
            };
            copyUrlBtn.FlatAppearance.BorderSize = 0;
            copyUrlBtn.Click += (_, _) =>
            {
                CopyDiscordRedirectUrl();
                copyUrlBtn.Text = "Copied http://localhost!";
            };

            var cidLbl = new Label { Text = "Client ID (Application ID):", Left = 20, Top = 194, Width = 430, Height = 18, ForeColor = Color.FromArgb(225, 226, 232) };
            var cidBox = new TextBox
            {
                Left = 20,
                Top = 214,
                Width = 430,
                Text = state.Settings.DiscordClientId ?? "",
                BackColor = Color.FromArgb(32, 33, 38),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            string existingSecret = CredentialStore.Read(FeatureCredentialTargets.DiscordClientSecret);
            var secLbl = new Label { Text = "Client Secret (from OAuth2 → Reset Secret):", Left = 20, Top = 248, Width = 430, Height = 18, ForeColor = Color.FromArgb(225, 226, 232) };
            var secBox = new TextBox
            {
                Left = 20,
                Top = 268,
                Width = 430,
                Text = existingSecret ?? "",
                UseSystemPasswordChar = true,
                BackColor = Color.FromArgb(32, 33, 38),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };

            var saveBtn = new Button
            {
                Text = "Save & Connect",
                Left = 270,
                Top = 312,
                Width = 180,
                Height = 34,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(48, 209, 88),
                ForeColor = Color.FromArgb(12, 14, 16),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
            };
            saveBtn.FlatAppearance.BorderSize = 0;
            saveBtn.Click += (_, _) =>
            {
                string cid = (cidBox.Text ?? "").Trim();
                string sec = (secBox.Text ?? "").Trim();
                state.Settings.DiscordClientId = cid;
                if (!string.IsNullOrEmpty(sec))
                    CredentialStore.Save(FeatureCredentialTargets.DiscordClientSecret, sec);
                Save(state);
                dlg.DialogResult = DialogResult.OK;
                dlg.Close();
                if (!string.IsNullOrWhiteSpace(cid))
                    DiscordService.Connect(state);
            };

            var cancelBtn = new Button
            {
                Text = "Cancel",
                Left = 176,
                Top = 312,
                Width = 86,
                Height = 34,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 40, 46),
                ForeColor = Color.White
            };
            cancelBtn.FlatAppearance.BorderSize = 0;
            cancelBtn.Click += (_, _) => dlg.Close();

            dlg.Controls.AddRange(new Control[] { title, steps, portalBtn, copyUrlBtn, cidLbl, cidBox, secLbl, secBox, saveBtn, cancelBtn });
            dlg.AcceptButton = saveBtn;
            dlg.CancelButton = cancelBtn;
            dlg.ShowDialog();
        }

        public static void ConnectDiscord(GlobalAppState state) => DiscordService.Connect(state);
        public static void DisconnectDiscord(GlobalAppState state) => DiscordService.Disconnect(state);

        public static void OpenDiscord()
        {
            try { Process.Start(new ProcessStartInfo("discord://") { UseShellExecute = true }); } catch { }
        }

        public static void OpenDiscordDeveloper()
        {
            try { Process.Start(new ProcessStartInfo("https://discord.com/developers/applications") { UseShellExecute = true }); } catch { }
        }

        public static void SetConversionSource(GlobalAppState state, string path)
        {
            if (state == null || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            state.Conversion.SourcePath = path;
            state.Conversion.Status = "";
            state.Conversion.Error = "";
            state.Conversion.LastOutputPath = "";
            state.Conversion.ProgressPercent = -1;
            string[] allowed = FileConversionService.FormatsFor(path);
            bool ok = false;
            foreach (string format in allowed)
                if (string.Equals(format, state.Conversion.TargetFormat, StringComparison.OrdinalIgnoreCase)) ok = true;
            if (!ok) state.Conversion.TargetFormat = allowed[0];
            WindowsSystemHooks.RequestUiWake();
        }

        public static void ChooseConversionFile(GlobalAppState state)
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Choose a file to convert",
                Filter = "Images and PDF|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.pdf|Images|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|PDF|*.pdf|All files|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog() == DialogResult.OK)
                SetConversionSource(state, dialog.FileName);
        }

        public static void SetConversionFormat(GlobalAppState state, string format)
        {
            state.Conversion.TargetFormat = format;
            WindowsSystemHooks.RequestUiWake();
        }

        public static void StepQuality(GlobalAppState state, int delta)
        {
            state.Settings.FileConversionQuality = Math.Clamp(state.Settings.FileConversionQuality + delta, 40, 100);
            Save(state);
        }

        public static void StepMaxDimension(GlobalAppState state)
        {
            int[] values = { 0, 4096, 2048, 1080 };
            int current = state.Settings.FileConversionMaxDimension;
            int index = Array.IndexOf(values, current);
            state.Settings.FileConversionMaxDimension = values[(Math.Max(0, index) + 1) % values.Length];
            Save(state);
        }

        public static void PickConversionOutput(GlobalAppState state)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Where converted files are saved",
                SelectedPath = FileConversionService.DefaultOutputFolder(state),
                UseDescriptionForTitle = true
            };
            if (dialog.ShowDialog() != DialogResult.OK) return;
            state.Settings.FileConversionOutputFolder = dialog.SelectedPath;
            Save(state);
        }

        public static void ConvertFile(GlobalAppState state) => FileConversionService.Start(state);

        public static void OpenPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                else if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch { }
        }

        public static void OpenConversionOutput(GlobalAppState state)
        {
            string path = state.Conversion.LastOutputPath;
            OpenPath(string.IsNullOrWhiteSpace(path) ? FileConversionService.DefaultOutputFolder(state) : path);
        }

        public static void PickWallpaperFolder(GlobalAppState state)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Folder of wallpapers",
                SelectedPath = WallpaperService.CurrentFolder(state),
                UseDescriptionForTitle = true
            };
            if (dialog.ShowDialog() != DialogResult.OK) return;
            state.Settings.WallpaperFolder = dialog.SelectedPath;
            state.Settings.WallpaperIndex = 0;
            state.WallpaperPage = 0;
            state.WallpaperScanMs = 0;
            state.WallpaperError = "";
            WallpaperService.EnsureFiles(state, force: true);
            Save(state);
        }

        public static void SetWallpaperFit(GlobalAppState state, string fit) => WallpaperService.SetFit(state, fit);

        public static void ApplyWallpaper(GlobalAppState state, int index)
        {
            state.WallpaperPage = Math.Max(0, index) / 6;
            WallpaperService.Apply(state, index);
        }

        public static void NextWallpaper(GlobalAppState state) => WallpaperService.Next(state);

        public static void PageWallpapers(GlobalAppState state, int delta)
        {
            int pages = Math.Max(1, (state.WallpaperFiles.Count + 5) / 6);
            state.WallpaperPage = Math.Clamp(state.WallpaperPage + delta, 0, pages - 1);
            WindowsSystemHooks.RequestUiWake();
        }

        public static void SetWallpaperRotation(GlobalAppState state, int minutes)
        {
            state.Settings.WallpaperRotationMinutes = minutes;
            if (minutes > 0 && state.Settings.WallpaperLastChangeMs <= 0)
                state.Settings.WallpaperLastChangeMs = ConfigManager.GetTickMs();
            Save(state);
        }

        private static void Save(GlobalAppState state)
        {
            try { ConfigManager.SaveAtomic(state); } catch { }
            WindowsSystemHooks.RequestUiWake();
        }
    }
}
