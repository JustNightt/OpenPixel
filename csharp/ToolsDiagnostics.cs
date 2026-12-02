using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;
using OpenPixel.UI;

namespace OpenPixel
{
    internal static partial class Program
    {
        internal static int RunToolsSelfTests()
        {
            int passed = 0, failed = 0;
            var report = new StringBuilder();
            void Check(string name, bool ok)
            {
                if (ok) ++passed; else ++failed;
                string line = (ok ? "[PASS] " : "[FAIL] ") + name;
                report.AppendLine(line);
                Console.WriteLine(line);
            }

            string temp = Path.Combine(Path.GetTempPath(), "openpixel-tools-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var ps = TerminalService.ExecuteForTest("echo openpixel-tools-ok", "PowerShell", temp).GetAwaiter().GetResult();
                Check("Terminal runs a PowerShell command and captures stdout", ps.stdout.Contains("openpixel-tools-ok", StringComparison.Ordinal));

                var cmd = TerminalService.ExecuteForTest("echo openpixel-cmd-ok", "CMD", temp).GetAwaiter().GetResult();
                Check("Terminal runs a CMD command and captures stdout", cmd.stdout.Contains("openpixel-cmd-ok", StringComparison.Ordinal));

                string html = "<td id=\"day-1\" data-date=\"2026-11-29\" data-level=\"2\" aria-label=\"3 contributions on November 29th.\"></td>" +
                              "<td id=\"day-2\" data-date=\"2026-11-30\" data-level=\"1\"></td>" +
                              "<td id=\"day-3\" data-date=\"2026-12-01\" data-level=\"0\"></td>" +
                              "<tool-tip for=\"day-2\">7 contributions on November 30th.</tool-tip>" +
                              "<tool-tip for=\"day-3\">No contributions on December 1st.</tool-tip>" +
                              "<h2>1,234 contributions in the last year</h2>";
                List<GitHubDay> days = GitHubService.ParseDays(html);
                Check("GitHub parser reads contribution days, levels and tooltip counts",
                    days.Count == 3 && days[0].Level == 2 && days[0].Count == 3 &&
                    days[1].Level == 1 && days[1].Count == 7 && days[2].Level == 0);
                Check("GitHub parser reads the yearly total", GitHubService.ParseTotal(html) == 1234);

                using (JsonDocument doc = JsonDocument.Parse(
                    "{\"message\":{\"model\":\"claude-sonnet-4-5\",\"usage\":{\"input_tokens\":1000,\"output_tokens\":500,\"cache_read_input_tokens\":200}},\"timestamp\":\"2026-12-01T10:00:00Z\"}"))
                {
                    bool parsed = AiUsageService.TryParseClaudeUsage(doc.RootElement, out string model,
                        out long input, out long output, out long cacheCreate, out long cacheRead, out DateTimeOffset ts);
                    Check("AI usage parser reads Claude usage and model",
                        parsed && model == "claude-sonnet-4-5" && input == 1000 && output == 500 && cacheRead == 200);
                }
                Check("AI usage pricing table is populated", AiUsageService.PriceFor("claude-sonnet-4-5").In == 3.0);

                string sourceImage = Path.Combine(temp, "source.png");
                using (var bmp = new Bitmap(64, 48))
                {
                    using (var g = Graphics.FromImage(bmp))
                    using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new Rectangle(0, 0, 64, 48), Color.Teal, Color.Orange, 30f))
                    {
                        g.FillRectangle(brush, 0, 0, 64, 48);
                    }
                    bmp.Save(sourceImage, ImageFormat.Png);
                }

                string jpg = FileConversionService.ConvertImage(sourceImage, "JPG", temp, 85, 32);
                string webp = FileConversionService.ConvertImage(sourceImage, "WEBP", temp, 80, 0);
                bool jpgOk = File.Exists(jpg) && new FileInfo(jpg).Length > 0;
                if (jpgOk)
                {
                    using var check = Image.FromFile(jpg);
                    jpgOk = check.Width == 32 && check.Height == 24;
                }
                Check("File converter writes a resized JPEG", jpgOk);
                byte[] webpBytes = File.Exists(webp) ? File.ReadAllBytes(webp) : Array.Empty<byte>();
                Check("File converter writes a real WebP container",
                    webpBytes.Length > 12 && Encoding.ASCII.GetString(webpBytes, 0, 4) == "RIFF" &&
                    Encoding.ASCII.GetString(webpBytes, 8, 4) == "WEBP");

                string pdf = Path.Combine(temp, "sample.pdf");
                File.WriteAllBytes(pdf, BuildSamplePdf());
                string pdfPages = FileConversionService.ConvertPdfAsync(null, pdf, "PNG", temp, 90, 0).GetAwaiter().GetResult();
                Check("File converter renders a PDF page to PNG",
                    Directory.Exists(pdfPages) && File.Exists(Path.Combine(pdfPages, "page-01.png")));

                var state = new GlobalAppState();
                ConfigManager.InitializeDefaults(state);
                state.Settings.WallpaperFolder = temp;
                WallpaperService.EnsureFiles(state, force: true);
                Check("Wallpaper manager finds image files in a folder", state.WallpaperFiles.Count >= 2);

                state.Settings.DiscordClientId = "";
                DiscordService.Connect(state);
                Check("Discord refuses to connect without a client ID",
                    state.Discord.Error.Contains("Client ID", StringComparison.OrdinalIgnoreCase));
                Check("Discord RPC handshake, auth and voice refresh work over the local IPC protocol",
                    TestDiscordRpcAsync().GetAwaiter().GetResult());

                Check("AI provider presets resolve an Anthropic endpoint",
                    AiProviderPresets.For("Anthropic").BaseUrl.Contains("anthropic", StringComparison.OrdinalIgnoreCase));
                Check("AI chat builds OpenAI-compatible and Anthropic endpoints",
                    AiChatService.EndpointFor("OpenAI", "https://api.openai.com/v1") == "https://api.openai.com/v1/chat/completions" &&
                    AiChatService.EndpointFor("Anthropic", "https://api.anthropic.com") == "https://api.anthropic.com/v1/messages");
                Check("AI chat parses OpenAI and Anthropic replies",
                    AiChatService.ParseResponseForTest("OpenAI", "{\"choices\":[{\"message\":{\"content\":\"hello\"}}]}") == "hello" &&
                    AiChatService.ParseResponseForTest("Anthropic", "{\"content\":[{\"type\":\"text\",\"text\":\"hello\"}]}") == "hello");
                Check("AI chat sends a real HTTP request and reads the reply",
                    TestAiChatHttpAsync().GetAwaiter().GetResult());
                Check("Free AI mode sends no key and reads plain text",
                    TestFreeAiHttpAsync().GetAwaiter().GetResult());
                Check("Explorer verb is a Shift-only command that opens the converter",
                    ShellIntegration.BuildCommand("C:\\Apps\\OpenPixel.exe").Contains("--convert", StringComparison.Ordinal) &&
                    ShellIntegration.BuildCommand("C:\\Apps\\OpenPixel.exe").Contains("%1", StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                ++failed;
                report.AppendLine("[FAIL] unhandled: " + ex);
                Console.WriteLine("[FAIL] unhandled: " + ex);
            }
            finally
            {
                try { Directory.Delete(temp, recursive: true); } catch { }
            }

            report.AppendLine($"TOOLS_TEST passed={passed} failed={failed}");
            Console.WriteLine($"TOOLS_TEST passed={passed} failed={failed}");
            try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "tools_test_report.txt"), report.ToString()); } catch { }
            try { File.WriteAllText("tools_test_report.txt", report.ToString()); } catch { }
            return failed == 0 ? 0 : 1;
        }

        private static byte[] BuildSamplePdf()
        {
            const string content = "BT /F1 18 Tf 40 100 Td (OpenPixel) Tj ET";
            var objects = new List<string>
            {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
                $"<< /Length {content.Length + 1} >>\nstream\n{content}\nendstream",
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
            };

            using var ms = new MemoryStream();
            void Write(string text)
            {
                byte[] bytes = Encoding.ASCII.GetBytes(text);
                ms.Write(bytes, 0, bytes.Length);
            }
            Write("%PDF-1.4\n");
            var offsets = new List<long>();
            for (int i = 0; i < objects.Count; i++)
            {
                offsets.Add(ms.Position);
                Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
            }
            long xref = ms.Position;
            Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
            foreach (long offset in offsets)
                Write(offset.ToString("D10") + " 00000 n \n");
            Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            return ms.ToArray();
        }

        internal static int RunToolsSnapshots(string dir)
        {
            var state = new GlobalAppState();
            ConfigManager.InitializeDefaults(state);
            var s = state.Settings;
            s.Theme = SurfaceTheme.Black;
            state.SnapThemeBlend(SurfaceTheme.Black);
            s.Edge = EdgePlacement.TopCenter;
            s.Shape = IslandShape.Notch;
            s.ReduceMotion = true;
            s.PillSizePercent = 100.0f;
            s.OpenSizePercent = 100.0f;
            s.CornerRadiusScale = 1.0f;
            s.TextScale = 1.0f;
            s.CardBackground = CardBackgroundMode.Plain;
            s.PanelOrder = new List<PanelId>
            {
                PanelId.Music, PanelId.Web, PanelId.Notifications, PanelId.Chat, PanelId.Shelf,
                PanelId.Clipboard, PanelId.Widgets, PanelId.Controls, PanelId.Launcher, PanelId.PhoneDeck,
                PanelId.Calls, PanelId.Terminal, PanelId.GitHub, PanelId.AiChat, PanelId.AiUsage,
                PanelId.Discord, PanelId.Files, PanelId.Wallpapers
            };
            state.Media.HasSession = false;
            state.IslandOpen = true;
            Directory.CreateDirectory(dir);

            string temp = Path.Combine(Path.GetTempPath(), "openpixel-tools-snap-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            string sample = Path.Combine(temp, "Notch-light.png");
            string sample2 = Path.Combine(temp, "Evening-ridge.png");
            string sample3 = Path.Combine(temp, "Forest-pool.png");
            CreateSampleImage(sample, Color.FromArgb(255, 43, 113, 190), Color.FromArgb(255, 248, 186, 92));
            CreateSampleImage(sample2, Color.FromArgb(255, 32, 32, 44), Color.FromArgb(255, 220, 86, 120));
            CreateSampleImage(sample3, Color.FromArgb(255, 30, 88, 74), Color.FromArgb(255, 170, 226, 156));

            long now = ConfigManager.GetTickMs();
            state.Settings.GitHubUsername = "octocat";
            state.GitHub.Username = "octocat";
            state.GitHub.HasData = true;
            state.GitHub.Total = 1284;
            state.GitHub.Today = 4;
            state.GitHub.CurrentStreak = 12;
            state.GitHub.LongestStreak = 43;
            state.GitHub.FetchedMs = now;
            for (int i = 370; i >= 0; i--)
            {
                DateTime day = DateTime.Today.AddDays(-i);
                int seed = Math.Abs((day.DayOfYear * 31 + day.Year) % 17);
                int level = i == 0 ? 2 : seed < 4 ? 0 : seed < 8 ? 1 : seed < 12 ? 2 : seed < 15 ? 3 : 4;
                state.GitHub.Days.Add(new GitHubDay { Date = day, Level = level, Count = level });
            }

            state.Settings.AiProvider = "OpenAI";
            state.Settings.AiModel = "gpt-4o-mini";
            state.AiChatMessages.Add(new AiChatMessage
            {
                Role = "user",
                Content = "Summarise what changed in the island this week.",
                AtMs = now - 90000
            });
            state.AiChatMessages.Add(new AiChatMessage
            {
                Role = "assistant",
                Content = "The notch now has seven built-in tools: a local terminal, GitHub contributions, AI chat, local AI usage, Discord voice controls, file conversion and a wallpaper manager. Each one uses the same glass card and tab bar.",
                AtMs = now - 80000
            });

            state.AiUsage.Scanned = true;
            state.AiUsage.ScannedAtMs = now;
            state.AiUsage.TodayInput = 48200;
            state.AiUsage.TodayOutput = 9100;
            state.AiUsage.WeekInput = 312400;
            state.AiUsage.WeekOutput = 58400;
            state.AiUsage.TodayCostUsd = 0.28;
            state.AiUsage.WeekCostUsd = 1.84;
            state.AiUsage.Models.Add(new AiUsageModelRow { Model = "claude-sonnet-4-5", InputTokens = 184000, OutputTokens = 34000, CostUsd = 1.06 });
            state.AiUsage.Models.Add(new AiUsageModelRow { Model = "gpt-5-codex", InputTokens = 128000, OutputTokens = 24400, CostUsd = 0.78 });
            state.AiUsage.Models.Add(new AiUsageModelRow { Model = "claude-haiku-3-5", InputTokens = 25000, OutputTokens = 8000, CostUsd = 0.07 });

            state.Settings.DiscordClientId = "123456789012345678";
            state.Discord.Connected = true;
            state.Discord.Authenticated = true;
            state.Discord.InVoice = true;
            state.Discord.ChannelName = "design-sync";
            state.Discord.GuildName = "OpenPixel";
            state.Discord.Members.Add(new DiscordMemberInfo { Name = "Mira Sol" });
            state.Discord.Members.Add(new DiscordMemberInfo { Name = "Sam Lee", Muted = true });
            state.Discord.Members.Add(new DiscordMemberInfo { Name = "Kai", SelfDeaf = true });
            state.Discord.SelfMute = false;

            state.TerminalCwd = temp;
            state.TerminalLines.Add(new TerminalLine { Text = "> git status --short", IsCommand = true });
            state.TerminalLines.Add(new TerminalLine { Text = " M csharp/UI/IslandTabsRenderer.cs" });
            state.TerminalLines.Add(new TerminalLine { Text = " M csharp/Services/TerminalService.cs" });
            state.TerminalLines.Add(new TerminalLine { Text = "?? csharp/UI/IslandTabsRenderer.Features.cs" });
            state.TerminalLines.Add(new TerminalLine { Text = "> dotnet build -c Debug", IsCommand = true });
            state.TerminalLines.Add(new TerminalLine { Text = "Build succeeded. 0 Error(s)" });

            state.Conversion.SourcePath = sample;
            state.Conversion.TargetFormat = "PNG";
            state.Settings.FileConversionOutputFolder = temp;
            state.Settings.WallpaperFolder = temp;
            state.Settings.WallpaperIndex = 1;
            WallpaperService.EnsureFiles(state, force: true);

            PanelId[] panels =
            {
                PanelId.Terminal, PanelId.GitHub, PanelId.AiChat, PanelId.AiUsage,
                PanelId.Discord, PanelId.Files, PanelId.Wallpapers
            };
            int failedShots = 0;
            foreach (PanelId panel in panels)
            {
                state.ActivePanel = panel;
                state.ShownPanel = panel;
                state.PreviousPanel = panel;
                state.PanelSpring.Snap(100.0f);
                state.OpenSpring.Snap(100.0f);
                state.FadeSpring.Snap(100.0f);
                state.NotchSpring.Snap(100.0f);
                state.CardWidthSpring.Snap(DipMetrics.CardW);
                state.CardHeightSpring.Snap(ThemeSpec.GetExpandedHeight(panel));

                using var renderer = new LiquidGlassRenderer();
                if (!renderer.BeginLayeredFrame(520, 440, 1.0f)) { ++failedShots; continue; }
                IslandTabsRenderer.RenderIslandFrame(renderer, state, new Rectangle(1000, 0, 520, 440), 520, 440, 1.0f, () => { }, _ => { });
                renderer.EndLayeredFrame(IntPtr.Zero, new Point(1000, 0), 255);
                string path = Path.Combine(dir, panel.ToString().ToLowerInvariant() + ".png");
                if (!renderer.SaveSurfacePng(path)) ++failedShots;
                Console.WriteLine("TOOLS_SNAPSHOT " + path);
            }

            // Also render the narrowest supported open size to check the 18-tab row.
            state.Settings.OpenSizePercent = 70.0f;
            state.ActivePanel = PanelId.GitHub;
            state.ShownPanel = PanelId.GitHub;
            state.PanelSpring.Snap(100.0f);
            state.OpenSpring.Snap(100.0f);
            state.FadeSpring.Snap(100.0f);
            state.NotchSpring.Snap(100.0f);
            state.CardWidthSpring.Snap(DipMetrics.CardW);
            state.CardHeightSpring.Snap(ThemeSpec.GetExpandedHeight(PanelId.GitHub));
            using (var compactRenderer = new LiquidGlassRenderer())
            {
                if (!compactRenderer.BeginLayeredFrame(520, 440, 1.0f)) ++failedShots;
                else
                {
                    IslandTabsRenderer.RenderIslandFrame(compactRenderer, state, new Rectangle(1000, 0, 520, 440), 520, 440, 1.0f, () => { }, _ => { });
                    compactRenderer.EndLayeredFrame(IntPtr.Zero, new Point(1000, 0), 255);
                    string compactPath = Path.Combine(dir, "compact.png");
                    if (!compactRenderer.SaveSurfacePng(compactPath)) ++failedShots;
                    Console.WriteLine("TOOLS_SNAPSHOT " + compactPath);
                }
            }

            // One light-theme pass: the new cards must keep the notch's own ink.
            s.Theme = SurfaceTheme.PureWhite;
            state.SnapThemeBlend(SurfaceTheme.PureWhite);
            state.Settings.OpenSizePercent = 100.0f;
            state.ActivePanel = PanelId.AiChat;
            state.ShownPanel = PanelId.AiChat;
            state.PanelSpring.Snap(100.0f);
            state.OpenSpring.Snap(100.0f);
            state.FadeSpring.Snap(100.0f);
            state.NotchSpring.Snap(100.0f);
            state.CardWidthSpring.Snap(DipMetrics.CardW);
            state.CardHeightSpring.Snap(ThemeSpec.GetExpandedHeight(PanelId.AiChat));
            using (var lightRenderer = new LiquidGlassRenderer())
            {
                if (!lightRenderer.BeginLayeredFrame(520, 440, 1.0f)) ++failedShots;
                else
                {
                    IslandTabsRenderer.RenderIslandFrame(lightRenderer, state, new Rectangle(1000, 0, 520, 440), 520, 440, 1.0f, () => { }, _ => { });
                    lightRenderer.EndLayeredFrame(IntPtr.Zero, new Point(1000, 0), 255);
                    string lightPath = Path.Combine(dir, "light.png");
                    if (!lightRenderer.SaveSurfacePng(lightPath)) ++failedShots;
                    Console.WriteLine("TOOLS_SNAPSHOT " + lightPath);
                }
            }

            Console.WriteLine($"TOOLS_SNAPSHOTS dir={Path.GetFullPath(dir)} failed={failedShots}");
            return failedShots == 0 ? 0 : 1;
        }

        internal static int RunFreeAiTest(string prompt)
        {
            var history = new List<AiChatMessage>
            {
                new AiChatMessage { Role = "user", Content = string.IsNullOrWhiteSpace(prompt) ? "Reply with exactly: keyless works" : prompt }
            };
            try
            {
                string reply = AiChatService.CompleteAsync("Free", "https://text.pollinations.ai", "openai", "", 256, history)
                    .GetAwaiter().GetResult();
                Console.WriteLine("FREE_AI_OK " + reply.Replace("\n", " ").Trim());
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("FREE_AI_FAIL " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        internal static int RunGitHubLive(string username)
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                Console.WriteLine("GITHUB_LIVE error=missing-username");
                return 1;
            }
            var state = new GlobalAppState();
            ConfigManager.InitializeDefaults(state);
            state.Settings.GitHubUsername = username;
            state.GitHub.Username = username;
            GitHubService.EnsureFresh(state);

            for (int i = 0; i < 150; i++)
            {
                bool done;
                lock (state.SyncRoot)
                    done = state.GitHub.HasData || !string.IsNullOrWhiteSpace(state.GitHub.Error);
                if (done) break;
                Task.Delay(100).Wait();
            }

            lock (state.SyncRoot)
            {
                Console.WriteLine("GITHUB_LIVE user=" + username +
                    " total=" + state.GitHub.Total +
                    " today=" + state.GitHub.Today +
                    " days=" + state.GitHub.Days.Count +
                    " streak=" + state.GitHub.CurrentStreak +
                    " longest=" + state.GitHub.LongestStreak +
                    " error=" + (state.GitHub.Error ?? ""));
                return state.GitHub.HasData && state.GitHub.Days.Count > 0 ? 0 : 1;
            }
        }

        private static async Task<bool> TestAiChatHttpAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<(string Line, string Body)> server = Task.Run(async () =>
            {
                using TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                string line = await reader.ReadLineAsync().ConfigureAwait(false) ?? "";
                int contentLength = 0;
                string header;
                while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync().ConfigureAwait(false)))
                {
                    int colon = header.IndexOf(':');
                    if (colon > 0 && header.Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(header.Substring(colon + 1).Trim(), out contentLength);
                }
                char[] buffer = new char[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    int n = await reader.ReadAsync(buffer, read, contentLength - read).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                string body = new string(buffer, 0, read);
                string json = "{\"choices\":[{\"message\":{\"content\":\"fake reply\"}}]}";
                byte[] payload = Encoding.UTF8.GetBytes(json);
                byte[] head = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + payload.Length +
                    "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                await stream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                return (line, body);
            });

            try
            {
                var history = new List<AiChatMessage>
                {
                    new AiChatMessage { Role = "user", Content = "hello fake ai" }
                };
                string reply = await AiChatService.CompleteAsync("Custom", "http://127.0.0.1:" + port + "/v1",
                    "fake-model", "", 256, history).ConfigureAwait(false);
                var result = await server.ConfigureAwait(false);
                return reply == "fake reply" &&
                       result.Line.Contains("/chat/completions", StringComparison.Ordinal) &&
                       result.Body.Contains("\"model\":\"fake-model\"", StringComparison.Ordinal) &&
                       result.Body.Contains("hello fake ai", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        private static async Task<bool> TestFreeAiHttpAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<(string Headers, string Body)> server = Task.Run(async () =>
            {
                using TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                string line = await reader.ReadLineAsync().ConfigureAwait(false) ?? "";
                var headers = new StringBuilder(line).Append('\n');
                int contentLength = 0;
                string header;
                while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync().ConfigureAwait(false)))
                {
                    headers.AppendLine(header);
                    int colon = header.IndexOf(':');
                    if (colon > 0 && header.Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(header.Substring(colon + 1).Trim(), out contentLength);
                }
                char[] buffer = new char[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    int n = await reader.ReadAsync(buffer, read, contentLength - read).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                string body = new string(buffer, 0, read);
                byte[] payload = Encoding.UTF8.GetBytes("free fake reply");
                byte[] head = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " + payload.Length +
                    "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                await stream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                return (headers.ToString(), body);
            });

            try
            {
                var history = new List<AiChatMessage>
                {
                    new AiChatMessage { Role = "user", Content = "hello free ai" }
                };
                string reply = await AiChatService.CompleteAsync("Free", "http://127.0.0.1:" + port,
                    "openai", "", 256, history).ConfigureAwait(false);
                var result = await server.ConfigureAwait(false);
                return reply == "free fake reply" &&
                       !result.Headers.Contains("Authorization:", StringComparison.OrdinalIgnoreCase) &&
                       result.Body.Contains("\"model\":\"openai\"", StringComparison.Ordinal) &&
                       result.Body.Contains("hello free ai", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        private static async Task<bool> TestDiscordRpcAsync()
        {
            string pipeName = "openpixel-discord-test-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var state = new GlobalAppState();
            ConfigManager.InitializeDefaults(state);
            state.Settings.DiscordClientId = "123456789012345678";
            DiscordService.TokenOverrideForTest = "openpixel-test-token";
            DiscordService.PipeNameOverrideForTest = pipeName;

            try
            {
                DiscordService.Connect(state);
                Task accept = server.WaitForConnectionAsync();
                if (await Task.WhenAny(accept, Task.Delay(5000)).ConfigureAwait(false) != accept)
                    return false;
                await accept.ConfigureAwait(false);
                if (!server.IsConnected) return false;

                var handshake = await ReadPipeFrameAsync(server).ConfigureAwait(false);
                if (handshake.Opcode != 0 || !handshake.Json.Contains("client_id", StringComparison.Ordinal)) return false;
                await WritePipeFrameAsync(server, 1, "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\",\"data\":{\"v\":1}}").ConfigureAwait(false);

                for (int i = 0; i < 4; i++)
                {
                    var request = await ReadPipeFrameAsync(server).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(request.Json);
                    JsonElement root = doc.RootElement;
                    string cmd = root.TryGetProperty("cmd", out JsonElement c) ? c.GetString() ?? "" : "";
                    string nonce = root.TryGetProperty("nonce", out JsonElement n) ? n.GetString() ?? "" : "";
                    string data;
                    switch (cmd)
                    {
                        case "AUTHENTICATE":
                            data = "{\"user\":{\"username\":\"tester\"}}";
                            break;
                        case "GET_GUILDS":
                            data = "[{\"id\":\"1\",\"name\":\"Test Guild\"}]";
                            break;
                        case "GET_VOICE_SETTINGS":
                            data = "{\"mute\":false,\"deaf\":false}";
                            break;
                        case "GET_SELECTED_VOICE_CHANNEL":
                            data = "{\"name\":\"voice-test\",\"guild_id\":\"1\",\"voice_states\":[{\"user\":{\"id\":\"42\",\"username\":\"tester\",\"global_name\":\"Tester\"},\"mute\":false,\"deaf\":false,\"self_mute\":false,\"self_deaf\":false}]}";
                            break;
                        default:
                            data = "null";
                            break;
                    }
                    string reply = "{\"cmd\":\"" + cmd + "\",\"data\":" + data + ",\"nonce\":\"" + nonce + "\"}";
                    await WritePipeFrameAsync(server, 1, reply).ConfigureAwait(false);
                }

                for (int i = 0; i < 50; i++)
                {
                    lock (state.SyncRoot)
                    {
                        if (state.Discord.Connected && state.Discord.Authenticated &&
                            state.Discord.InVoice && state.Discord.ChannelName == "voice-test" &&
                            state.Discord.Members.Count == 1)
                            return true;
                    }
                    await Task.Delay(100).ConfigureAwait(false);
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                DiscordService.Disconnect(state);
                DiscordService.TokenOverrideForTest = null;
                DiscordService.PipeNameOverrideForTest = null;
            }
        }

        private static async Task<(int Opcode, string Json)> ReadPipeFrameAsync(Stream stream)
        {
            byte[] header = new byte[8];
            await stream.ReadExactlyAsync(header).ConfigureAwait(false);
            int opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
            byte[] payload = new byte[length];
            if (length > 0) await stream.ReadExactlyAsync(payload).ConfigureAwait(false);
            return (opcode, Encoding.UTF8.GetString(payload));
        }

        private static async Task WritePipeFrameAsync(Stream stream, int opcode, string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            byte[] header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), opcode);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), payload.Length);
            await stream.WriteAsync(header).ConfigureAwait(false);
            await stream.WriteAsync(payload).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static void CreateSampleImage(string path, Color a, Color b)
        {
            using var bmp = new Bitmap(320, 200);
            using (var g = Graphics.FromImage(bmp))
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, 320, 200), a, b, 35f))
            {
                g.FillRectangle(brush, 0, 0, 320, 200);
                using var sun = new SolidBrush(Color.FromArgb(170, 255, 245, 220));
                g.FillEllipse(sun, 220, 40, 46, 46);
                using var ridge = new SolidBrush(Color.FromArgb(150, 10, 16, 26));
                g.FillPolygon(ridge, new[]
                {
                    new PointF(0, 200), new PointF(0, 142), new PointF(80, 96),
                    new PointF(150, 138), new PointF(230, 88), new PointF(320, 132), new PointF(320, 200)
                });
            }
            bmp.Save(path, ImageFormat.Png);
        }
    }
}
