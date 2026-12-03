using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    // Local-first AI assistant: discovers locally installed AI apps & CLIs
    // (Claude, ChatGPT/Codex, Gemini, Freebuff, Ollama) and restricts connections
    // to installed tools on this machine. No anonymous rate-limited endpoints.
    public static class AiChatService
    {
        private static readonly HttpClient Http = CreateClient();
        private static readonly object DiscoveryGate = new();
        private static List<InstalledAiApp> _cachedInstalled = new();
        private static long _lastDiscoveryMs = 0;

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "OpenPixel/" + AutoUpdater.CurrentVersion);
            return client;
        }

        public static List<InstalledAiApp> DetectInstalledApps(bool force = false)
        {
            long now = Environment.TickCount64;
            lock (DiscoveryGate)
            {
                if (!force && _cachedInstalled.Count > 0 && now - _lastDiscoveryMs < 30000)
                    return new List<InstalledAiApp>(_cachedInstalled);
            }

            var found = new List<InstalledAiApp>();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string packagesDir = Path.Combine(localAppData, "Packages");

            // 1. Claude (Claude CLI, Claude Desktop Store/AppData, or ~/.claude)
            // Always prefer Windows executables (.exe/.cmd/.bat/.ps1) before extensionless npm bash shims!
            string claudeCli = FindOnPath("claude.exe", "claude.cmd", "claude.bat", "claude.ps1");
            string claudeDir = Path.Combine(userProfile, ".claude");
            bool claudeInstalled = !string.IsNullOrEmpty(claudeCli) ||
                                   Directory.Exists(claudeDir) ||
                                   Directory.Exists(Path.Combine(localAppData, "AnthropicClaude")) ||
                                   Directory.Exists(Path.Combine(appData, "Claude")) ||
                                   HasPackagePrefix(packagesDir, "Claude_");
            if (claudeInstalled)
            {
                found.Add(new InstalledAiApp
                {
                    Id = "Claude",
                    Name = "Claude",
                    CliPath = claudeCli,
                    DataDir = Directory.Exists(claudeDir) ? claudeDir : "",
                    DefaultModel = "claude-sonnet-4-5",
                    BaseUrl = "https://api.anthropic.com"
                });
            }

            // 2. ChatGPT / Codex (codex CLI, Store packages OpenAI.ChatGPT* / OpenAI.Codex*, or ~/.codex)
            string codexCli = FindOnPath("codex.exe", "codex.cmd", "codex.bat", "codex.ps1");
            string codexDir = Path.Combine(userProfile, ".codex");
            bool chatGptInstalled = !string.IsNullOrEmpty(codexCli) ||
                                    Directory.Exists(codexDir) ||
                                    HasPackagePrefix(packagesDir, "OpenAI.ChatGPT") ||
                                    HasPackagePrefix(packagesDir, "OpenAI.Codex");
            if (chatGptInstalled)
            {
                found.Add(new InstalledAiApp
                {
                    Id = "ChatGPT",
                    Name = "ChatGPT",
                    CliPath = codexCli,
                    DataDir = Directory.Exists(codexDir) ? codexDir : "",
                    DefaultModel = "gpt-4o-mini",
                    BaseUrl = "https://api.openai.com/v1"
                });
            }

            // 3. Gemini (gemini CLI or ~/.gemini)
            string geminiCli = FindOnPath("gemini.exe", "gemini.cmd", "gemini.bat", "gemini.ps1");
            string geminiDir = Path.Combine(userProfile, ".gemini");
            bool geminiInstalled = !string.IsNullOrEmpty(geminiCli) || Directory.Exists(geminiDir);
            if (geminiInstalled)
            {
                found.Add(new InstalledAiApp
                {
                    Id = "Gemini",
                    Name = "Gemini",
                    CliPath = geminiCli,
                    DataDir = Directory.Exists(geminiDir) ? geminiDir : "",
                    DefaultModel = "gemini-2.5-flash",
                    BaseUrl = "https://generativelanguage.googleapis.com/v1beta"
                });
            }

            // 4. Freebuff (freebuff interactive TUI CLI or ~/.freebuff — free, no API key!)
            string freebuffCli = FindOnPath("freebuff.exe", "freebuff.cmd", "freebuff.bat", "freebuff.ps1");
            string freebuffDir = Path.Combine(userProfile, ".freebuff");
            bool freebuffInstalled = !string.IsNullOrEmpty(freebuffCli) || Directory.Exists(freebuffDir);
            if (freebuffInstalled)
            {
                found.Add(new InstalledAiApp
                {
                    Id = "Freebuff",
                    Name = "Freebuff",
                    CliPath = freebuffCli,
                    DataDir = Directory.Exists(freebuffDir) ? freebuffDir : "",
                    DefaultModel = "freebuff",
                    BaseUrl = "",
                    IsInteractiveOnlyCli = true
                });
            }

            // 5. Ollama (free local LLM runner — zero API key, supports vision models!)
            string ollamaCli = FindOnPath("ollama.exe", "ollama.cmd");
            bool ollamaInstalled = !string.IsNullOrEmpty(ollamaCli) ||
                                   Directory.Exists(Path.Combine(localAppData, "Programs", "Ollama"));
            if (ollamaInstalled)
            {
                found.Add(new InstalledAiApp
                {
                    Id = "Ollama",
                    Name = "Ollama",
                    CliPath = ollamaCli,
                    DataDir = Path.Combine(userProfile, ".ollama"),
                    DefaultModel = "llama3.2",
                    BaseUrl = "http://127.0.0.1:11434/v1"
                });
            }

            // 6. LM Studio (free local OpenAI-compatible server — zero API key!)
            bool lmStudioInstalled = Directory.Exists(Path.Combine(localAppData, "LM-Studio")) ||
                                     Directory.Exists(Path.Combine(userProfile, ".cache", "lm-studio")) ||
                                     Directory.Exists(Path.Combine(userProfile, ".lmstudio"));
            if (lmStudioInstalled)
            {
                found.Add(new InstalledAiApp
                {
                    Id = "LMStudio",
                    Name = "LM Studio",
                    CliPath = "",
                    DataDir = Path.Combine(userProfile, ".lmstudio"),
                    DefaultModel = "local-model",
                    BaseUrl = "http://127.0.0.1:1234/v1"
                });
            }

            lock (DiscoveryGate)
            {
                _cachedInstalled = found;
                _lastDiscoveryMs = now;
            }
            return new List<InstalledAiApp>(found);
        }

        public static InstalledAiApp EnsureSelectedApp(GlobalAppState state)
        {
            var installed = DetectInstalledApps();
            if (installed.Count == 0) return null;
            string current = state?.Settings?.AiProvider ?? "";
            var match = installed.FirstOrDefault(a => a.Id.Equals(current, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;

            // Default to first installed app (preferring one with a local CLI or Ollama)
            match = installed.FirstOrDefault(a => a.HasLocalCli || a.Id.Equals("Ollama", StringComparison.OrdinalIgnoreCase)) ?? installed[0];
            if (state?.Settings != null)
            {
                state.Settings.AiProvider = match.Id;
                state.Settings.AiBaseUrl = match.BaseUrl;
                state.Settings.AiModel = match.DefaultModel;
            }
            return match;
        }

        public static void SelectInstalledApp(GlobalAppState state, string appId)
        {
            if (state?.Settings == null) return;
            var installed = DetectInstalledApps();
            var app = installed.FirstOrDefault(a => a.Id.Equals(appId, StringComparison.OrdinalIgnoreCase));
            if (app == null) return;
            lock (state.SyncRoot)
            {
                state.Settings.AiProvider = app.Id;
                state.Settings.AiBaseUrl = app.BaseUrl;
                state.Settings.AiModel = app.DefaultModel;
                state.AiChatError = "";
            }
            ConfigManager.SaveAtomic(state);
            WindowsSystemHooks.RequestUiWake();
        }

        public static string CurrentKey(GlobalAppState state)
        {
            string provider = state?.Settings?.AiProvider ?? "Claude";
            string key = CredentialStore.Read(FeatureCredentialTargets.AiApiKey(provider));
            if (!string.IsNullOrWhiteSpace(key)) return key;
            // Fallback to legacy provider key names if user stored one earlier
            if (provider.Equals("Claude", StringComparison.OrdinalIgnoreCase))
                return CredentialStore.Read(FeatureCredentialTargets.AiApiKey("Anthropic"));
            if (provider.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase))
                return CredentialStore.Read(FeatureCredentialTargets.AiApiKey("OpenAI"));
            return "";
        }

        private static bool IsLocalServerProvider(string provider)
            => provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) ||
               provider.Equals("LMStudio", StringComparison.OrdinalIgnoreCase);

        public static bool RequiresKey(string provider)
        {
            if (string.IsNullOrWhiteSpace(provider)) return true;
            if (IsLocalServerProvider(provider)) return false;
            var app = DetectInstalledApps().FirstOrDefault(a => a.Id.Equals(provider, StringComparison.OrdinalIgnoreCase));
            if (app != null && app.HasLocalCli) return false;
            return true;
        }

        public static bool NeedsKey(GlobalAppState state)
        {
            var app = EnsureSelectedApp(state);
            if (app == null) return false;
            if (IsLocalServerProvider(app.Id)) return false;
            if (app.HasLocalCli) return false;
            return string.IsNullOrWhiteSpace(CurrentKey(state));
        }

        /// <summary>
        /// Captures a read-only downscaled JPEG snapshot of the active monitor so the AI
        /// can see what is on the user's screen and answer questions about it.
        /// </summary>
        public static byte[] CaptureScreenForVision(out string tempPath)
        {
            tempPath = "";
            try
            {
                Screen screen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
                Rectangle bounds = screen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
                using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(full))
                {
                    g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                }

                int maxW = 1280;
                int dstW = bounds.Width > maxW ? maxW : bounds.Width;
                int dstH = Math.Max(1, (int)Math.Round(bounds.Height * (dstW / (double)bounds.Width)));

                using var scaled = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(full, 0, 0, dstW, dstH);
                }

                var jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.MimeType == "image/jpeg");
                using var ms = new MemoryStream();
                if (jpegCodec != null)
                {
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 78L);
                    scaled.Save(ms, jpegCodec, ep);
                }
                else
                {
                    scaled.Save(ms, ImageFormat.Jpeg);
                }

                byte[] bytes = ms.ToArray();
                try
                {
                    tempPath = Path.Combine(Path.GetTempPath(), "openpixel_screen_vision.jpg");
                    File.WriteAllBytes(tempPath, bytes);
                }
                catch { tempPath = ""; }
                return bytes;
            }
            catch
            {
                return null;
            }
        }

        private static void CopyToClipboardSta(string text)
        {
            try
            {
                var t = new Thread(() =>
                {
                    try { Clipboard.SetText(text); } catch { }
                });
                t.SetApartmentState(ApartmentState.STA);
                t.IsBackground = true;
                t.Start();
                t.Join(1000);
            }
            catch { }
        }

        private static void LaunchInteractiveCli(InstalledAiApp app, string prompt, string screenshotPath)
        {
            string clipPrompt = string.IsNullOrWhiteSpace(screenshotPath)
                ? prompt
                : $"{prompt}\n\n[Read-only screen snapshot: {screenshotPath}]";
            CopyToClipboardSta(clipPrompt);

            string exe = app.CliPath;
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/k \"\"{exe}\"\"",
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            Process.Start(psi);
        }

        public static void Send(GlobalAppState state, string raw)
        {
            if (state == null || state.AiChatBusy) return;
            string text = (raw ?? "").Trim();
            if (text.Length == 0) return;

            var app = EnsureSelectedApp(state);
            if (app == null)
            {
                state.AiChatError = "No local AI apps found (install ChatGPT, Claude, Gemini, Freebuff, Ollama, or LM Studio).";
                WindowsSystemHooks.RequestUiWake();
                return;
            }

            string key = CurrentKey(state);
            if (!IsLocalServerProvider(app.Id) &&
                !app.HasLocalCli &&
                string.IsNullOrWhiteSpace(key))
            {
                state.AiChatError = $"{app.Name} has no local CLI installed. Click Connect to add your {app.Name} API key, or use Ollama / LM Studio for free keyless chat.";
                WindowsSystemHooks.RequestUiWake();
                return;
            }

            bool withScreen = state.AiScreenVisionEnabled;
            byte[] screenJpeg = null;
            string screenPath = "";
            if (withScreen)
            {
                screenJpeg = CaptureScreenForVision(out screenPath);
            }

            string displayUserMsg = (withScreen && screenJpeg != null) ? $"[Screen] {text}" : text;
            lock (state.SyncRoot)
            {
                state.AiChatMessages.Add(new AiChatMessage { Role = "user", Content = displayUserMsg, AtMs = ConfigManager.GetTickMs() });
                while (state.AiChatMessages.Count > 30) state.AiChatMessages.RemoveAt(0);
                state.AiChatBusy = true;
                state.AiChatError = "";
                state.AiChatScroll = 0;
                state.InlineInputText = "";
            }
            WindowsSystemHooks.RequestUiWake();

            // Freebuff is an interactive terminal TUI (no single-shot -p flag):
            // copy prompt (+ screen path if enabled) to clipboard and open Freebuff in Terminal.
            if (app.IsInteractiveOnlyCli && app.HasLocalCli && string.IsNullOrWhiteSpace(key))
            {
                try
                {
                    LaunchInteractiveCli(app, text, screenPath);
                    lock (state.SyncRoot)
                    {
                        state.AiChatMessages.Add(new AiChatMessage
                        {
                            Role = "assistant",
                            Content = $"{app.Name} runs interactively in Terminal (free, no API key). Opened {app.Name} and copied your prompt — press Ctrl+V and Enter there.",
                            AtMs = ConfigManager.GetTickMs()
                        });
                        while (state.AiChatMessages.Count > 30) state.AiChatMessages.RemoveAt(0);
                        state.AiChatBusy = false;
                    }
                }
                catch (Exception ex)
                {
                    lock (state.SyncRoot)
                    {
                        state.AiChatError = FriendlyError(ex);
                        state.AiChatBusy = false;
                    }
                }
                WindowsSystemHooks.RequestUiWake();
                return;
            }

            string provider = app.Id;
            string baseUrl = string.IsNullOrWhiteSpace(state.Settings.AiBaseUrl) ? app.BaseUrl : state.Settings.AiBaseUrl;
            string model = string.IsNullOrWhiteSpace(state.Settings.AiModel) ? app.DefaultModel : state.Settings.AiModel;
            int maxTokens = Math.Clamp(state.Settings.AiMaxTokens, 128, 4096);
            var history = new List<AiChatMessage>();
            lock (state.SyncRoot) history.AddRange(state.AiChatMessages);

            _ = Task.Run(async () =>
            {
                try
                {
                    string reply;
                    if (app.HasHeadlessCli && string.IsNullOrWhiteSpace(key) &&
                        !IsLocalServerProvider(app.Id))
                    {
                        reply = await RunLocalCliAsync(app, text, screenPath).ConfigureAwait(false);
                    }
                    else
                    {
                        reply = await CompleteAsync(provider, baseUrl, model, key, maxTokens, history, screenJpeg).ConfigureAwait(false);
                    }

                    lock (state.SyncRoot)
                    {
                        state.AiChatMessages.Add(new AiChatMessage
                        {
                            Role = "assistant",
                            Content = string.IsNullOrWhiteSpace(reply) ? "(empty response)" : reply.Trim(),
                            AtMs = ConfigManager.GetTickMs()
                        });
                        while (state.AiChatMessages.Count > 30) state.AiChatMessages.RemoveAt(0);
                    }
                }
                catch (Exception ex)
                {
                    lock (state.SyncRoot) state.AiChatError = FriendlyError(ex);
                }
                finally
                {
                    lock (state.SyncRoot) state.AiChatBusy = false;
                    WindowsSystemHooks.RequestUiWake();
                }
            });
        }

        private static async Task<string> RunLocalCliAsync(InstalledAiApp app, string prompt, string screenPath = "")
        {
            string exe = app.CliPath;
            string args;
            bool isPs1 = exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
            bool isCmd = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

            string fullPrompt = string.IsNullOrWhiteSpace(screenPath)
                ? prompt
                : $"[Read-only screenshot of the user's current screen is saved at: {screenPath}. Inspect it to answer the user's question without controlling the PC.] {prompt}";
            string escaped = fullPrompt.Replace("\"", "\\\"");
            string cliArgs = app.Id.ToLowerInvariant() switch
            {
                "claude" => $"-p \"{escaped}\"",
                "chatgpt" => $"exec \"{escaped}\"",
                "gemini" => $"-p \"{escaped}\"",
                _ => $"\"{escaped}\""
            };

            string fileName;
            if (isPs1)
            {
                fileName = "powershell.exe";
                args = $"-NoProfile -ExecutionPolicy Bypass -File \"{exe}\" {cliArgs}";
            }
            else if (isCmd)
            {
                fileName = "cmd.exe";
                args = $"/c \"\"{exe}\" {cliArgs}\"";
            }
            else
            {
                fileName = exe;
                args = cliArgs;
            }

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {app.Name} CLI.");
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            var exitTask = proc.WaitForExitAsync();
            var completed = await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(60))).ConfigureAwait(false);
            if (completed != exitTask)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"{app.Name} CLI timed out after 60s.");
            }
            string stdout = (await outTask.ConfigureAwait(false)).Trim();
            string stderr = (await errTask.ConfigureAwait(false)).Trim();
            if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"{app.Name} exited with code {proc.ExitCode}." : stderr);
            return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
        }

        public static async Task<string> CompleteAsync(
            string provider, string baseUrl, string model, string key, int maxTokens, List<AiChatMessage> history,
            byte[] screenJpeg = null)
        {
            string p = (provider ?? "").Trim();
            bool anthropic = p.Equals("Anthropic", StringComparison.OrdinalIgnoreCase) || p.Equals("Claude", StringComparison.OrdinalIgnoreCase);
            bool gemini = p.Equals("Gemini", StringComparison.OrdinalIgnoreCase);

            if (gemini)
                return await CompleteGeminiAsync(baseUrl, model, key, maxTokens, history, screenJpeg).ConfigureAwait(false);

            string root = (baseUrl ?? "").Trim().TrimEnd('/');
            if (root.Length == 0)
                root = anthropic ? "https://api.anthropic.com"
                     : (p.Equals("Ollama", StringComparison.OrdinalIgnoreCase) ? "http://127.0.0.1:11434/v1"
                     : (p.Equals("LMStudio", StringComparison.OrdinalIgnoreCase) ? "http://127.0.0.1:1234/v1"
                     : "https://api.openai.com/v1"));
            string endpoint = EndpointFor(p, root);

            string b64Screen = (screenJpeg != null && screenJpeg.Length > 0) ? Convert.ToBase64String(screenJpeg) : null;
            int lastUserIdx = -1;
            if (history != null && b64Screen != null)
            {
                for (int i = history.Count - 1; i >= 0; i--)
                    if (history[i] != null && history[i].Role != "assistant") { lastUserIdx = i; break; }
            }

            var messages = new List<object>();
            messages.Add(new { role = "system", content = SystemPrompt });
            int start = Math.Max(0, (history?.Count ?? 0) - 16);
            if (history != null)
            {
                for (int i = start; i < history.Count; i++)
                {
                    var m = history[i];
                    if (m == null || string.IsNullOrWhiteSpace(m.Content)) continue;
                    string role = m.Role == "assistant" ? "assistant" : "user";
                    if (i == lastUserIdx && b64Screen != null)
                    {
                        if (anthropic)
                        {
                            messages.Add(new
                            {
                                role = "user",
                                content = new object[]
                                {
                                    new { type = "image", source = new { type = "base64", media_type = "image/jpeg", data = b64Screen } },
                                    new { type = "text", text = m.Content }
                                }
                            });
                        }
                        else
                        {
                            messages.Add(new
                            {
                                role = "user",
                                content = new object[]
                                {
                                    new { type = "text", text = m.Content },
                                    new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + b64Screen } }
                                }
                            });
                        }
                    }
                    else
                    {
                        messages.Add(new { role, content = m.Content });
                    }
                }
            }

            object payload;
            if (anthropic)
            {
                payload = new
                {
                    model = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-5" : model,
                    max_tokens = maxTokens,
                    system = SystemPrompt,
                    messages = messages.GetRange(1, messages.Count - 1)
                };
            }
            else
            {
                payload = new
                {
                    model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model,
                    messages
                };
            }

            string json = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            if (!string.IsNullOrWhiteSpace(key))
                request.Headers.TryAddWithoutValidation(anthropic ? "x-api-key" : "Authorization",
                    anthropic ? key : "Bearer " + key);
            if (anthropic)
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(ReadError(body, (int)response.StatusCode));

            using JsonDocument doc = JsonDocument.Parse(body);
            string text = anthropic ? ExtractAnthropicText(doc.RootElement) : ExtractOpenAiText(doc.RootElement);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("The AI returned no text.");
            return text;
        }

        private static async Task<string> CompleteGeminiAsync(
            string baseUrl, string model, string key, int maxTokens, List<AiChatMessage> history,
            byte[] screenJpeg = null)
        {
            string root = (baseUrl ?? "").Trim().TrimEnd('/');
            if (root.Length == 0) root = "https://generativelanguage.googleapis.com/v1beta";
            string mName = string.IsNullOrWhiteSpace(model) ? "gemini-2.5-flash" : model.Trim();
            string endpoint = $"{root}/models/{Uri.EscapeDataString(mName)}:generateContent?key={Uri.EscapeDataString(key ?? "")}";

            string b64Screen = (screenJpeg != null && screenJpeg.Length > 0) ? Convert.ToBase64String(screenJpeg) : null;
            int lastUserIdx = -1;
            if (history != null && b64Screen != null)
            {
                for (int i = history.Count - 1; i >= 0; i--)
                    if (history[i] != null && history[i].Role != "assistant") { lastUserIdx = i; break; }
            }

            var contents = new List<object>();
            int start = Math.Max(0, (history?.Count ?? 0) - 16);
            if (history != null)
            {
                for (int i = start; i < history.Count; i++)
                {
                    var m = history[i];
                    if (m == null || string.IsNullOrWhiteSpace(m.Content)) continue;
                    if (i == lastUserIdx && b64Screen != null)
                    {
                        contents.Add(new
                        {
                            role = "user",
                            parts = new object[]
                            {
                                new { inline_data = new { mime_type = "image/jpeg", data = b64Screen } },
                                new { text = m.Content }
                            }
                        });
                    }
                    else
                    {
                        contents.Add(new
                        {
                            role = m.Role == "assistant" ? "model" : "user",
                            parts = new[] { new { text = m.Content } }
                        });
                    }
                }
            }

            var payload = new
            {
                system_instruction = new { parts = new[] { new { text = SystemPrompt } } },
                contents,
                generationConfig = new { maxOutputTokens = Math.Clamp(maxTokens, 128, 4096) }
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Http.SendAsync(request).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(ReadError(body, (int)response.StatusCode));

            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
            {
                if (cands[0].TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var part in parts.EnumerateArray())
                        if (part.TryGetProperty("text", out var t)) sb.Append(t.GetString());
                    if (sb.Length > 0) return sb.ToString();
                }
            }
            throw new InvalidOperationException("Gemini returned no text.");
        }

        private const string SystemPrompt =
            "You are OpenPixel's built-in assistant inside a compact Windows notch app. " +
            "Answer directly and concisely in plain text. Keep code short and complete. " +
            "When a screenshot of the user's screen is attached, use it as read-only visual context to answer their question — never attempt to control the computer.";

        public static string EndpointFor(string provider, string baseUrl)
        {
            string p = (provider ?? "").Trim();
            bool anthropic = p.Equals("Anthropic", StringComparison.OrdinalIgnoreCase) || p.Equals("Claude", StringComparison.OrdinalIgnoreCase);
            string root = (baseUrl ?? "").Trim().TrimEnd('/');
            if (root.Length == 0) root = anthropic ? "https://api.anthropic.com" : "https://api.openai.com/v1";
            if (anthropic)
                return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root + "/messages" : root + "/v1/messages";
            return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root + "/chat/completions" : root + "/v1/chat/completions";
        }

        public static string ParseResponseForTest(string provider, string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            bool anthropic = (provider ?? "").Equals("Anthropic", StringComparison.OrdinalIgnoreCase) ||
                             (provider ?? "").Equals("Claude", StringComparison.OrdinalIgnoreCase);
            return anthropic ? ExtractAnthropicText(doc.RootElement) : ExtractOpenAiText(doc.RootElement);
        }

        private static string ExtractOpenAiText(JsonElement root)
        {
            if (root.TryGetProperty("choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                JsonElement first = choices[0];
                if (first.TryGetProperty("message", out JsonElement message) && message.TryGetProperty("content", out JsonElement content))
                {
                    if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
                    if (content.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (JsonElement part in content.EnumerateArray())
                            if (part.TryGetProperty("text", out JsonElement text)) sb.Append(text.GetString());
                        return sb.ToString();
                    }
                }
            }
            return "";
        }

        private static string ExtractAnthropicText(JsonElement root)
        {
            if (!root.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
                return "";
            var sb = new StringBuilder();
            foreach (JsonElement part in content.EnumerateArray())
            {
                if (part.TryGetProperty("type", out JsonElement type) && type.GetString() == "text" &&
                    part.TryGetProperty("text", out JsonElement text))
                    sb.Append(text.GetString());
            }
            return sb.ToString();
        }

        private static string ReadError(string body, int status)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out JsonElement error))
                {
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out JsonElement msg))
                        return "HTTP " + status + ": " + msg.GetString();
                    if (error.ValueKind == JsonValueKind.String)
                        return "HTTP " + status + ": " + error.GetString();
                }
            }
            catch { }
            string clean = (body ?? "").Replace("\n", " ").Trim();
            if (clean.Length > 220) clean = clean.Substring(0, 220) + "…";
            return "HTTP " + status + (clean.Length > 0 ? ": " + clean : "");
        }

        private static string FriendlyError(Exception ex)
        {
            if (ex is TaskCanceledException || ex is TimeoutException) return "The request timed out.";
            if (ex is HttpRequestException http) return "Network error: " + http.Message;
            return ex.Message;
        }

        private static bool HasPackagePrefix(string packagesDir, string prefix)
        {
            try
            {
                if (!Directory.Exists(packagesDir)) return false;
                foreach (string dir in Directory.EnumerateDirectories(packagesDir))
                {
                    string name = Path.GetFileName(dir);
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        private static string FindOnPath(params string[] candidates)
        {
            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                string npmDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
                var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
                if (Directory.Exists(npmDir)) dirs.Add(npmDir);
                foreach (string dir in dirs)
                {
                    foreach (string name in candidates)
                    {
                        string full = Path.Combine(dir.Trim(), name);
                        if (File.Exists(full)) return full;
                    }
                }
            }
            catch { }
            return "";
        }
    }

    public static class AiProviderPresets
    {
        public static (string BaseUrl, string Model) For(string provider)
        {
            var app = AiChatService.DetectInstalledApps()
                .FirstOrDefault(a => a.Id.Equals(provider, StringComparison.OrdinalIgnoreCase));
            if (app != null) return (app.BaseUrl, app.DefaultModel);
            return (provider ?? "").ToLowerInvariant() switch
            {
                "claude" or "anthropic" => ("https://api.anthropic.com", "claude-sonnet-4-5"),
                "gemini" => ("https://generativelanguage.googleapis.com/v1beta", "gemini-2.5-flash"),
                "ollama" => ("http://127.0.0.1:11434/v1", "llama3.2"),
                "freebuff" => ("", "freebuff"),
                _ => ("https://api.openai.com/v1", "gpt-4o-mini")
            };
        }

        public static string Next(string current)
        {
            var installed = AiChatService.DetectInstalledApps();
            if (installed.Count == 0) return current ?? "Claude";
            int idx = installed.FindIndex(a => a.Id.Equals(current, StringComparison.OrdinalIgnoreCase));
            return installed[(idx + 1) % installed.Count].Id;
        }
    }
}
