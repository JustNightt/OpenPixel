using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using OpenPixel.Core;
using OpenPixel.Rendering;
using OpenPixel.Services;
using SkiaSharp;

namespace OpenPixel.UI
{
    public static partial class IslandTabsRenderer
    {
        // ====================================================================
        // Shared visual helpers for the built-in tool panels. Everything uses
        // the current ThemeSpec (ink, accent, card fill), so the notch keeps
        // its existing look in every theme.
        // ====================================================================
        private static Color FeatureInk(ThemeSpec theme, int alpha)
            => Color.FromArgb(alpha, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B);

        private static Color FeatureSurface(ThemeSpec theme)
            => theme.IsLight ? Color.FromArgb(16, 20, 20, 24) : Color.FromArgb(24, 255, 255, 255);

        private static Color FeatureBorder(ThemeSpec theme)
            => theme.IsLight ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255);

        private static Color OnAccent(Color accent)
            => (accent.R * 0.299f + accent.G * 0.587f + accent.B * 0.114f) > 150f
                ? Color.FromArgb(255, 16, 16, 18)
                : Color.FromArgb(255, 255, 255, 255);

        private static void FeatureCard(LiquidGlassRenderer r, RectangleF rect, ThemeSpec theme, float radius = 14.0f)
        {
            r.FillRoundedRect(rect, radius, FeatureSurface(theme));
            r.DrawRoundedRect(rect, radius, FeatureBorder(theme), 1.0f);
        }

        private static void FeatureButton(
            LiquidGlassRenderer r, GlobalAppState state, string id, string label, RectangleF rect,
            ThemeSpec theme, Action onClick, bool primary = false, bool enabled = true)
        {
            bool hover = enabled && r.IsHovered(rect, state.PointerDipX, state.PointerDipY);
            Color primaryFill = theme.IsLight ? Color.FromArgb(255, 16, 16, 18) : Color.FromArgb(255, 244, 244, 246);
            Color primaryInk = theme.IsLight ? Color.FromArgb(255, 250, 250, 250) : Color.FromArgb(255, 16, 16, 18);
            Color fill = primary ? primaryFill : FeatureInk(theme, theme.IsLight ? 18 : 26);
            if (hover)
                fill = primary
                    ? (theme.IsLight ? Color.FromArgb(255, 38, 38, 42) : Color.FromArgb(255, 255, 255, 255))
                    : FeatureInk(theme, theme.IsLight ? 32 : 42);
            if (!enabled) fill = FeatureInk(theme, theme.IsLight ? 12 : 16);

            float radius = rect.Height * 0.5f;
            r.FillRoundedRect(rect, radius, fill);
            if (!primary) r.DrawRoundedRect(rect, radius, FeatureBorder(theme), 1.0f);
            Color ink = primary ? (enabled ? primaryInk : FeatureInk(theme, 105)) : (enabled ? theme.TextPrimary : FeatureInk(theme, 105));
            r.DrawTextStr(label, rect, 10.4f, true, ink, hAlign: StringAlignment.Center);
            if (enabled) r.AddHitRegion(id, rect, onClick);
        }

        private static void FeatureChip(
            LiquidGlassRenderer r, GlobalAppState state, string id, string label, RectangleF rect,
            ThemeSpec theme, bool active, Action onClick, bool enabled = true)
        {
            bool hover = enabled && r.IsHovered(rect, state.PointerDipX, state.PointerDipY);
            Color fill = active ? theme.Accent : FeatureInk(theme, theme.IsLight ? 16 : 24);
            if (hover && !active) fill = FeatureInk(theme, theme.IsLight ? 28 : 38);
            if (!enabled) fill = FeatureInk(theme, 10);
            float radius = rect.Height * 0.5f;
            r.FillRoundedRect(rect, radius, fill);
            if (!active) r.DrawRoundedRect(rect, radius, FeatureBorder(theme), 1.0f);
            Color ink = active ? OnAccent(theme.Accent) : (enabled ? theme.TextPrimary : FeatureInk(theme, 90));
            r.DrawTextStr(label, rect, 9.7f, true, ink, hAlign: StringAlignment.Center);
            if (enabled) r.AddHitRegion(id, rect, onClick);
        }

        private static void FeatureLabel(LiquidGlassRenderer r, string text, float x, float y, float w, ThemeSpec theme)
        {
            r.DrawTextStr(text.ToUpperInvariant(), new RectangleF(x, y, w, 14.0f), 8.4f, true,
                FeatureInk(theme, 120), mono: true);
        }

        private static void FeatureEmpty(
            LiquidGlassRenderer r, float x, float y, float w, float h, string icon,
            string title, string description, ThemeSpec theme)
        {
            float cx = x + w * 0.5f;
            float cy = y + h * 0.5f - 12.0f;
            r.FillCircle(cx, cy - 8.0f, 22.0f, FeatureInk(theme, theme.IsLight ? 10 : 18));
            r.DrawLucideIcon(icon, cx, cy - 8.0f, 24.0f, FeatureInk(theme, 170), 1.6f);
            r.DrawTextStr(title, new RectangleF(x, cy + 20.0f, w, 20.0f), 11.8f, true, theme.TextPrimary,
                hAlign: StringAlignment.Center);
            r.DrawTextStr(description, new RectangleF(x + 20.0f, cy + 41.0f, w - 40.0f, 42.0f), 9.4f, false,
                theme.TextMuted, hAlign: StringAlignment.Center, vAlign: StringAlignment.Near, noWrap: false);
        }

        private static void FeatureInput(
            LiquidGlassRenderer r, GlobalAppState state, ThemeSpec theme, RectangleF rect,
            NotchInputKind kind, string placeholder, string actionLabel,
            Action activate, Action submit, bool busy, bool mono = false)
        {
            bool active = state.InlineInputActive && state.InlineInputKind == kind;
            float buttonW = string.IsNullOrEmpty(actionLabel) ? 0.0f : 54.0f;
            var field = new RectangleF(rect.X, rect.Y, rect.Width - (buttonW > 0.0f ? buttonW + 6.0f : 0.0f), rect.Height);
            float radius = Math.Min(10.0f, field.Height * 0.5f);
            r.FillRoundedRect(field, radius, FeatureInk(theme, theme.IsLight ? 12 : 20));
            r.DrawRoundedRect(field, radius,
                active ? Color.FromArgb(165, theme.Accent.R, theme.Accent.G, theme.Accent.B) : FeatureBorder(theme), 1.0f);

            string rawText = active ? (state.InlineInputText ?? "") : "";
            string text = rawText.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
            var textRect = new RectangleF(field.X + 12.0f, field.Y + 1.0f, Math.Max(16.0f, field.Width - 22.0f), field.Height - 2.0f);

            // Trim leading characters until the tail fits so the end and caret always stay visible
            string visibleText = text;
            if (visibleText.Length > 0)
            {
                int guard = 0;
                while (visibleText.Length > 1 && guard++ < 256 &&
                       r.MeasureTextEndX(visibleText, textRect, 9.6f, false, mono) >= textRect.Right - 3.0f)
                {
                    visibleText = visibleText.Substring(1);
                }
            }

            string display = text.Length == 0 ? placeholder : visibleText;
            Color ink = text.Length == 0 ? FeatureInk(theme, 115) : theme.TextPrimary;
            r.DrawTextStr(display, textRect, 9.6f, false, ink, mono: mono);

            if (active && (ConfigManager.GetTickMs() / 530) % 2 == 0)
            {
                float caretX = text.Length == 0
                    ? textRect.X
                    : r.MeasureTextEndX(visibleText, textRect, 9.6f, false, mono);
                caretX = Math.Clamp(caretX, textRect.X, field.Right - 10.0f);
                r.DrawLine(caretX, field.Y + 8.0f, caretX, field.Bottom - 8.0f,
                    Color.FromArgb(210, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.4f);
            }

            r.AddHitRegion("feature-input-" + (int)kind, field, activate);
            if (buttonW > 0.0f)
            {
                var button = new RectangleF(field.Right + 6.0f, rect.Y, buttonW, rect.Height);
                FeatureButton(r, state, "feature-submit-" + (int)kind, busy ? "…" : actionLabel, button, theme,
                    submit, primary: true, enabled: active && !busy);
            }
        }

        private static string TailText(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            return "…" + text.Substring(text.Length - max + 1);
        }

        private static string ShortenPath(string path, int max)
        {
            if (string.IsNullOrEmpty(path) || path.Length <= max) return path ?? "";
            int tail = Math.Max(8, max - 12);
            return path.Substring(0, 10) + "…" + path.Substring(path.Length - tail);
        }

        private static string Compact(long value)
        {
            if (value >= 1_000_000_000) return (value / 1_000_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "B";
            if (value >= 1_000_000) return (value / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";
            if (value >= 1_000) return (value / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K";
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static string Money(double value)
            => "$" + value.ToString(value >= 10.0 ? "0.00" : "0.000", CultureInfo.InvariantCulture);

        private static string SizeText(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1024L * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            return bytes + " B";
        }

        private static string Initials(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "?";
            string[] parts = name.Trim().Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "?";
            if (parts.Length == 1) return parts[0].Substring(0, Math.Min(2, parts[0].Length)).ToUpperInvariant();
            return (parts[0][0].ToString() + parts[1][0].ToString()).ToUpperInvariant();
        }

        private static readonly Color[] MemberColors =
        {
            Color.FromArgb(255, 88, 101, 242), Color.FromArgb(255, 87, 242, 135),
            Color.FromArgb(255, 254, 231, 92), Color.FromArgb(255, 235, 69, 158),
            Color.FromArgb(255, 232, 95, 60), Color.FromArgb(255, 88, 214, 230)
        };

        private static Color MemberColor(string name)
        {
            int hash = 17;
            foreach (char c in name ?? "") hash = unchecked(hash * 31 + c);
            return MemberColors[Math.Abs(hash) % MemberColors.Length];
        }

        // ====================================================================
        // Terminal
        // ====================================================================
        private static void RenderTerminalPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            TerminalService.EnsureTabs(state);
            string cwd = TerminalService.ResolveCwd(state);
            string shellName = state.Settings.TerminalShell == "CMD" ? "CMD" : "PowerShell";

            // Multi-tab bar + shell switcher (PowerShell / CMD) + Folder + Clear
            float tx = x;
            int tabCount = Math.Max(1, state.TerminalTabs.Count);
            float rightActionsW = 198.0f;
            float maxTabsRight = x + w - rightActionsW;
            for (int ti = 0; ti < tabCount && tx < maxTabsRight - 56.0f; ti++)
            {
                var tab = state.TerminalTabs[ti];
                bool isAct = ti == state.ActiveTerminalTabIndex;
                string tLbl = (tab.Shell == "CMD" ? "CMD" : "PS") + $" {ti + 1}";
                float tw = tabCount > 1 ? 66.0f : 52.0f;
                var tabR = new RectangleF(tx, y + 1.0f, tw, 22.0f);
                r.FillRoundedRect(tabR, 7.0f, isAct
                    ? Color.FromArgb(46, theme.Accent.R, theme.Accent.G, theme.Accent.B)
                    : Color.FromArgb(20, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                r.DrawRoundedRect(tabR, 7.0f, isAct
                    ? Color.FromArgb(135, theme.Accent.R, theme.Accent.G, theme.Accent.B)
                    : Color.FromArgb(30, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B), 1.0f);
                r.DrawTextStr(tLbl, new RectangleF(tabR.X + 6.0f, tabR.Y, tabR.Width - (tabCount > 1 ? 22.0f : 12.0f), tabR.Height),
                    8.8f, isAct, isAct ? theme.TextPrimary : theme.TextMuted, mono: true);
                int capTi = ti;
                if (tabCount > 1)
                {
                    var closeR = new RectangleF(tabR.Right - 17.0f, tabR.Y + 2.0f, 15.0f, 18.0f);
                    r.DrawTextStr("×", closeR, 9.6f, true, theme.TextMuted, hAlign: StringAlignment.Center);
                    r.AddHitRegion($"term-tab-close-{capTi}", closeR, () => TerminalService.CloseTab(state, capTi));
                }
                r.AddHitRegion($"term-tab-{capTi}", new RectangleF(tabR.X, tabR.Y, tabR.Width - (tabCount > 1 ? 18.0f : 0.0f), tabR.Height),
                    () => TerminalService.SwitchTab(state, capTi));
                tx += tw + 5.0f;
            }
            if (tabCount < 5 && tx + 24.0f <= maxTabsRight)
            {
                var addTabR = new RectangleF(tx, y + 1.0f, 24.0f, 22.0f);
                r.FillRoundedRect(addTabR, 7.0f, Color.FromArgb(24, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B));
                r.DrawTextStr("+", addTabR, 11.5f, true, theme.TextPrimary, hAlign: StringAlignment.Center);
                r.AddHitRegion("term-tab-new", addTabR, () => TerminalService.NewTab(state));
            }

            // Right-aligned explicit PowerShell / CMD toggle + Folder + Clear
            var clearChip = new RectangleF(x + w - 48.0f, y + 1.0f, 48.0f, 22.0f);
            var folderChip = new RectangleF(clearChip.X - 54.0f, y + 1.0f, 48.0f, 22.0f);
            var cmdChip = new RectangleF(folderChip.X - 42.0f, y + 1.0f, 36.0f, 22.0f);
            var psChip = new RectangleF(cmdChip.X - 40.0f, y + 1.0f, 34.0f, 22.0f);

            FeatureChip(r, state, "term-ps", "PS", psChip, theme, shellName == "PowerShell", () =>
            {
                state.Settings.TerminalShell = "PowerShell";
                if (state.TerminalTabs.Count > 0) state.TerminalTabs[Math.Clamp(state.ActiveTerminalTabIndex, 0, state.TerminalTabs.Count - 1)].Shell = "PowerShell";
                ConfigManager.SaveAtomic(state);
            });
            FeatureChip(r, state, "term-cmd", "CMD", cmdChip, theme, shellName == "CMD", () =>
            {
                state.Settings.TerminalShell = "CMD";
                if (state.TerminalTabs.Count > 0) state.TerminalTabs[Math.Clamp(state.ActiveTerminalTabIndex, 0, state.TerminalTabs.Count - 1)].Shell = "CMD";
                ConfigManager.SaveAtomic(state);
            });
            FeatureChip(r, state, "term-folder", "Folder", folderChip, theme, false, () => FeatureActions.PickTerminalFolder(state));
            FeatureChip(r, state, "term-clear", "Clear", clearChip, theme, false, () => FeatureActions.ClearTerminal(state));

            // Translucent glass terminal surface filling the full expanded notch height (no black box, no 3 colored dots)
            var output = new RectangleF(x, y + 28.0f, w, 266.0f);
            FeatureCard(r, output, theme, 12.0f);

            var contentArea = new RectangleF(output.X + 12.0f, output.Y + 10.0f, output.Width - 24.0f, output.Height - 18.0f);
            if (state.TerminalLines.Count == 0)
            {
                r.DrawTextStr("❯ Ready. Type any command below and press Enter.",
                    new RectangleF(contentArea.X, contentArea.Y + 6.0f, contentArea.Width, 18.0f),
                    9.6f, true, theme.Accent, mono: true);
                r.DrawTextStr("Supports PowerShell & CMD, cd navigation, and scrollable history.",
                    new RectangleF(contentArea.X, contentArea.Y + 26.0f, contentArea.Width, 18.0f),
                    8.9f, false, theme.TextMuted, mono: true);
            }
            else
            {
                const float lineH = 14.4f;
                int visible = Math.Max(1, (int)(contentArea.Height / lineH));
                int total = state.TerminalLines.Count;
                int start = Math.Max(0, total - visible - state.TerminalScroll);
                int end = Math.Min(total, start + visible);
                float ly = contentArea.Y;
                for (int i = start; i < end; i++)
                {
                    TerminalLine line = state.TerminalLines[i];
                    Color ink = line.IsCommand ? theme.Accent
                        : line.IsError ? Color.FromArgb(255, 255, 110, 102)
                        : theme.TextPrimary;
                    string text = line.IsCommand && !line.Text.StartsWith("❯") ? "❯ " + line.Text : line.Text;
                    r.DrawTextStr(text, new RectangleF(contentArea.X, ly, contentArea.Width, lineH + 1.0f),
                        9.2f, line.IsCommand, ink, mono: true);
                    ly += lineH;
                }
                if (total > visible)
                {
                    r.DrawTextStr($"↑ {state.TerminalScroll}/{Math.Max(0, total - visible)}",
                        new RectangleF(output.Right - 64.0f, output.Y + 5.0f, 54.0f, 14.0f),
                        7.6f, false, FeatureInk(theme, 120), mono: true, hAlign: StringAlignment.Far);
                }
            }

            FeatureInput(r, state, theme, new RectangleF(x, y + 300.0f, w, 34.0f), NotchInputKind.Terminal,
                state.TerminalBusy ? "Running command…" : "❯ Type a command…", "Run",
                () => FeatureActions.BeginInput(state, NotchInputKind.Terminal),
                () => FeatureActions.SubmitInlineInput(state), state.TerminalBusy, mono: true);

            r.DrawTextStr("Enter runs · Esc leaves · Wheel scrolls output", new RectangleF(x, y + 338.0f, w, 14.0f),
                8.0f, false, FeatureInk(theme, 100));
        }

        // ====================================================================
        // GitHub contribution graph (full-year 53-week view + year switcher)
        // ====================================================================
        private static void RenderGitHubPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            GitHubService.EnsureFresh(state);
            string user = state.Settings.GitHubUsername ?? "";
            int curYear = DateTime.Today.Year;
            int selYear = state.GitHub.SelectedYear;
            if (selYear < 2008 || selYear > curYear) selYear = curYear;

            r.DrawTextStr("GitHub", new RectangleF(x, y - 1.0f, 90.0f, 24.0f), 15.0f, true, theme.TextPrimary);
            r.DrawTextStr(user.Length > 0 ? $"@{user} · {(state.GitHub.ShowReposView ? state.GitHub.Repos.Count + " " + Localization.T("repos") : selYear.ToString(CultureInfo.InvariantCulture))}" : "Your GitHub graph & repos",
                new RectangleF(x, y + 21.0f, w - 310.0f, 15.0f), 9.2f, false, theme.TextMuted);

            // Header controls: [Repos/Graph] [< YYYY >] [User] [Sync]
            float rightX = x + w;
            var refresh = new RectangleF(rightX - 44.0f, y + 1.0f, 44.0f, 23.0f);
            FeatureChip(r, state, "gh-refresh", "Sync", refresh, theme, false,
                () => FeatureActions.RefreshGitHub(state), !state.GitHub.Loading);
            var change = new RectangleF(rightX - 96.0f, y + 1.0f, 48.0f, 23.0f);
            FeatureChip(r, state, "gh-user", user.Length > 0 ? "User" : "Set", change, theme, false,
                () => FeatureActions.SetGitHubUsername(state));
            var reposChip = new RectangleF(rightX - 154.0f, y + 1.0f, 54.0f, 23.0f);
            FeatureChip(r, state, "gh-repos-toggle", state.GitHub.ShowReposView ? "Graph" : "Repos", reposChip, theme,
                state.GitHub.ShowReposView, () =>
                {
                    state.GitHub.ShowReposView = !state.GitHub.ShowReposView;
                    state.GitHub.RepoPage = 0;
                    WindowsSystemHooks.RequestUiWake();
                });

            if (!state.GitHub.ShowReposView)
            {
                // Year switcher controls
                var nextYearBtn = new RectangleF(rightX - 182.0f, y + 1.0f, 22.0f, 23.0f);
                FeatureChip(r, state, "gh-yr-next", "›", nextYearBtn, theme, false,
                    () => GitHubService.SetYear(state, selYear + 1), selYear < curYear && !state.GitHub.Loading);
                var yearPill = new RectangleF(rightX - 230.0f, y + 1.0f, 44.0f, 23.0f);
                FeatureChip(r, state, "gh-yr-cur", selYear.ToString(CultureInfo.InvariantCulture), yearPill, theme, true,
                    () => GitHubService.SetYear(state, curYear), !state.GitHub.Loading);
                var prevYearBtn = new RectangleF(rightX - 256.0f, y + 1.0f, 22.0f, 23.0f);
                FeatureChip(r, state, "gh-yr-prev", "‹", prevYearBtn, theme, false,
                    () => GitHubService.SetYear(state, selYear - 1), selYear > 2008 && !state.GitHub.Loading);
            }

            if (string.IsNullOrWhiteSpace(user))
            {
                FeatureEmpty(r, x, y + 40.0f, w, 196.0f, "github", "Show your GitHub year",
                    "Set a username to see your contribution graph and pin your repos.", theme);
                FeatureButton(r, state, "gh-setup", "Set GitHub username",
                    new RectangleF(x + w * 0.5f - 78.0f, y + 202.0f, 156.0f, 30.0f), theme,
                    () => FeatureActions.SetGitHubUsername(state), primary: true);
                return;
            }

            // ================================================================
            // REPOS BROWSER & PINNER VIEW
            // ================================================================
            if (state.GitHub.ShowReposView)
            {
                if (state.GitHub.ReposLoading && state.GitHub.Repos.Count == 0)
                {
                    r.DrawTextStr(Localization.T("Loading repositories for") + " @" + user + "…", new RectangleF(x, y + 96.0f, w, 20.0f),
                        10.2f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                    return;
                }
                if (state.GitHub.Repos.Count == 0)
                {
                    string msg = !string.IsNullOrWhiteSpace(state.GitHub.ReposError)
                        ? state.GitHub.ReposError
                        : Localization.T("No public repositories found for") + " @" + user + ".";
                    FeatureEmpty(r, x, y + 44.0f, w, 156.0f, "github", "No repositories", msg, theme);
                    return;
                }

                // Sort pinned repos first, then by stars descending
                var orderedRepos = state.GitHub.Repos
                    .OrderByDescending(rp => GitHubService.IsRepoPinned(state, rp.FullName))
                    .ThenByDescending(rp => rp.Stars)
                    .ToList();

                const int perPage = 4;
                int totalPages = Math.Max(1, (orderedRepos.Count + perPage - 1) / perPage);
                state.GitHub.RepoPage = Math.Clamp(state.GitHub.RepoPage, 0, totalPages - 1);
                int startIdx = state.GitHub.RepoPage * perPage;
                int count = Math.Min(perPage, orderedRepos.Count - startIdx);

                float rowY = y + 40.0f;
                const float rowH = 38.0f;
                const float rowGap = 5.0f;
                for (int i = 0; i < count; i++)
                {
                    GitHubRepoInfo repo = orderedRepos[startIdx + i];
                    bool isPinned = GitHubService.IsRepoPinned(state, repo.FullName);
                    var rowRect = new RectangleF(x, rowY + i * (rowH + rowGap), w, rowH);
                    float hov = EaseHover(state, $"gh-repo-{i}", r.IsHovered(rowRect, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(rowRect, 10.0f, isPinned
                        ? Color.FromArgb((int)(28 + 14 * hov), theme.Accent.R, theme.Accent.G, theme.Accent.B)
                        : FeatureInk(theme, (int)(16 + 12 * hov)));
                    if (isPinned)
                        r.DrawRoundedRect(rowRect, 10.0f, Color.FromArgb(110, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.0f);

                    string capUrl = repo.HtmlUrl;
                    r.AddHitRegion($"gh-repo-open-{i}", rowRect, () => GitHubService.OpenRepoUrl(capUrl));

                    // Left: Repo Name + Language + Description snippet
                    string titleLine = repo.Name;
                    if (!string.IsNullOrWhiteSpace(repo.Language)) titleLine += $" · {repo.Language}";
                    r.DrawTextStr(EndEllipsis(titleLine, 34), new RectangleF(rowRect.X + 10.0f, rowRect.Y + 4.0f, rowRect.Width - 205.0f, 16.0f),
                        10.4f, true, theme.TextPrimary);

                    string subLine = !string.IsNullOrWhiteSpace(repo.Description)
                        ? EndEllipsis(repo.Description, 48)
                        : $"github.com/{repo.FullName}";
                    r.DrawTextStr(subLine, new RectangleF(rowRect.X + 10.0f, rowRect.Y + 20.0f, rowRect.Width - 205.0f, 14.0f),
                        8.4f, false, theme.TextMuted);

                    // Middle-right: live ★ Stars · ⑂ Forks (plus exact watchers if pinned & fetched)
                    string statsLine = repo.HasExactWatchers
                        ? $"★ {repo.Stars:N0}   ⑂ {repo.Forks:N0}   👁 {repo.Watchers:N0}"
                        : $"★ {repo.Stars:N0}   ⑂ {repo.Forks:N0}";
                    r.DrawTextStr(statsLine, new RectangleF(rowRect.Right - 192.0f, rowRect.Y + 11.0f, 126.0f, 16.0f),
                        8.8f, true, theme.TextPrimary, hAlign: StringAlignment.Far, mono: true);

                    // Far-right: Pin / Pinned button (registered AFTER rowRect so it wins clicks)
                    var pinBtn = new RectangleF(rowRect.Right - 60.0f, rowRect.Y + 8.0f, 52.0f, 22.0f);
                    string capFull = repo.FullName;
                    FeatureChip(r, state, $"gh-repo-pin-{i}", isPinned ? "Pinned" : "Pin", pinBtn, theme, isPinned,
                        () => GitHubService.TogglePinRepo(state, capFull));
                }

                // Footer pagination bar
                float footY = rowY + perPage * (rowH + rowGap) + 2.0f;
                r.DrawTextStr($"Page {state.GitHub.RepoPage + 1} of {totalPages} · Click a repo to open, or Pin to show on Graph",
                    new RectangleF(x, footY + 3.0f, w - 90.0f, 15.0f), 8.2f, false, theme.TextMuted);
                var prevP = new RectangleF(rightX - 78.0f, footY, 36.0f, 20.0f);
                var nextP = new RectangleF(rightX - 38.0f, footY, 38.0f, 20.0f);
                FeatureChip(r, state, "gh-rp-prev", "Prev", prevP, theme, false,
                    () => { if (state.GitHub.RepoPage > 0) state.GitHub.RepoPage--; WindowsSystemHooks.RequestUiWake(); },
                    state.GitHub.RepoPage > 0);
                FeatureChip(r, state, "gh-rp-next", "Next", nextP, theme, false,
                    () => { if (state.GitHub.RepoPage < totalPages - 1) state.GitHub.RepoPage++; WindowsSystemHooks.RequestUiWake(); },
                    state.GitHub.RepoPage < totalPages - 1);
                return;
            }

            if (state.GitHub.Loading && !state.GitHub.HasData)
            {
                r.DrawTextStr($"Loading {selYear} contributions for @{user}…", new RectangleF(x, y + 96.0f, w, 20.0f),
                    10.2f, false, theme.TextMuted, hAlign: StringAlignment.Center);
                return;
            }
            if (!state.GitHub.HasData && state.GitHub.Error.Length > 0)
            {
                FeatureEmpty(r, x, y + 40.0f, w, 160.0f, "github", "Couldn't load GitHub",
                    state.GitHub.Error, theme);
                FeatureButton(r, state, "gh-retry", "Try again",
                    new RectangleF(x + w * 0.5f - 56.0f, y + 202.0f, 112.0f, 30.0f), theme,
                    () => FeatureActions.RefreshGitHub(state), primary: true);
                return;
            }

            // Pinned repo live summary strip (if user has pinned any repo!)
            var pinnedRepos = new List<GitHubRepoInfo>();
            if (state.Settings.PinnedGitHubRepos != null && state.Settings.PinnedGitHubRepos.Count > 0)
            {
                foreach (string pf in state.Settings.PinnedGitHubRepos)
                {
                    var match = state.GitHub.Repos.FirstOrDefault(rp => string.Equals(rp.FullName, pf, StringComparison.OrdinalIgnoreCase));
                    if (match != null) pinnedRepos.Add(match);
                }
            }
            bool hasPinned = pinnedRepos.Count > 0;

            // Stats row (compact if pinned repo strip is shown so everything fits cleanly)
            float statY = y + 38.0f;
            float colW = w / 4.0f;
            string[] numbers = { state.GitHub.Total.ToString("N0", CultureInfo.InvariantCulture), state.GitHub.Today.ToString(), state.GitHub.CurrentStreak.ToString(), state.GitHub.LongestStreak.ToString() };
            string[] labels =
            {
                Localization.T("total in") + " " + selYear.ToString(CultureInfo.InvariantCulture),
                Localization.T("today"),
                Localization.T("day streak"),
                Localization.T("longest")
            };
            for (int i = 0; i < 4; i++)
            {
                var cell = new RectangleF(x + i * colW, statY, colW - 4.0f, 34.0f);
                r.DrawTextStr(numbers[i], new RectangleF(cell.X, cell.Y, cell.Width, 20.0f), hasPinned ? 14.5f : 16.0f, true,
                    i == 0 ? theme.TextPrimary : theme.Accent, mono: true);
                r.DrawTextStr(labels[i], new RectangleF(cell.X, cell.Y + 19.0f, cell.Width, 13.0f), 8.0f, false,
                    theme.TextMuted);
            }

            float extraPinnedOffset = 0.0f;
            if (hasPinned)
            {
                // Show up to 2 pinned repos side-by-side (or 1 full-width) with live ★ Stars, ⑂ Forks, ⊙ Issues, Language
                int showPinCount = Math.Min(2, pinnedRepos.Count);
                float pinY = statY + 36.0f;
                float pinH = 26.0f;
                float pinGap = 6.0f;
                float pinW = (w - (showPinCount - 1) * pinGap) / showPinCount;
                for (int pi = 0; pi < showPinCount; pi++)
                {
                    var pr = pinnedRepos[pi];
                    var pRect = new RectangleF(x + pi * (pinW + pinGap), pinY, pinW, pinH);
                    float pHov = EaseHover(state, $"gh-pin-strip-{pi}", r.IsHovered(pRect, state.PointerDipX, state.PointerDipY));
                    r.FillRoundedRect(pRect, 8.0f, Color.FromArgb((int)(24 + 14 * pHov), theme.Accent.R, theme.Accent.G, theme.Accent.B));
                    r.DrawRoundedRect(pRect, 8.0f, Color.FromArgb(95, theme.Accent.R, theme.Accent.G, theme.Accent.B), 1.0f);
                    string openUrl = pr.HtmlUrl;
                    r.AddHitRegion($"gh-pin-open-{pi}", pRect, () => GitHubService.OpenRepoUrl(openUrl));

                    string langTag = string.IsNullOrWhiteSpace(pr.Language) ? "" : $" · {pr.Language}";
                    r.DrawTextStr(EndEllipsis(pr.Name + langTag, showPinCount == 1 ? 30 : 16),
                        new RectangleF(pRect.X + 8.0f, pRect.Y + 5.0f, pRect.Width * 0.46f, 16.0f), 9.2f, true, theme.TextPrimary);

                    string liveStats = showPinCount == 1
                        ? (pr.HasExactWatchers
                            ? $"★ {pr.Stars:N0}   ⑂ {pr.Forks:N0}   👁 {pr.Watchers:N0}"
                            : $"★ {pr.Stars:N0}   ⑂ {pr.Forks:N0}")
                        : $"★ {pr.Stars:N0}  ⑂ {pr.Forks:N0}";
                    r.DrawTextStr(liveStats,
                        new RectangleF(pRect.X + pRect.Width * 0.44f, pRect.Y + 5.0f, pRect.Width * 0.56f - 8.0f, 16.0f),
                        8.8f, true, theme.Accent, hAlign: StringAlignment.Far, mono: true);
                }
                extraPinnedOffset = 28.0f;
            }

            DateTime today = DateTime.Today;
            DateTime endDate = selYear < curYear ? new DateTime(selYear, 12, 31) : today;
            DateTime startDate = selYear < curYear ? new DateTime(selYear, 1, 1) : today.AddDays(-364);
            DateTime gridStart = startDate.AddDays(-(int)startDate.DayOfWeek);
            int totalDays = (int)(endDate - gridStart).TotalDays + 1;
            int cols = Math.Clamp((totalDays + 6) / 7, 52, 54);
            const int rows = 7;

            var levels = new Dictionary<DateTime, int>();
            foreach (GitHubDay day in state.GitHub.Days) levels[day.Date.Date] = day.Level;

            const float gap = 2.0f;
            float cellSize = Math.Clamp((w - gap * (cols - 1)) / cols, 6.4f, hasPinned ? 9.0f : 10.6f);
            float gridW = cols * cellSize + gap * (cols - 1);
            float gridH = rows * cellSize + gap * (rows - 1);
            float gx = x + (w - gridW) * 0.5f;
            float gy = y + 96.0f + extraPinnedOffset;

            // Month labels above the full-year grid
            int lastMonth = -1;
            for (int col = 0; col < cols; col++)
            {
                DateTime weekDate = gridStart.AddDays(col * 7);
                if (weekDate.Month != lastMonth && weekDate >= startDate.AddDays(-6) && weekDate <= endDate)
                {
                    lastMonth = weekDate.Month;
                    float mx = gx + col * (cellSize + gap);
                    r.DrawTextStr(weekDate.ToString("MMM", CultureInfo.InvariantCulture),
                        new RectangleF(mx, gy - 15.0f, 30.0f, 13.0f), 7.8f, false, FeatureInk(theme, 115));
                }
            }

            for (int col = 0; col < cols; col++)
            {
                for (int row = 0; row < rows; row++)
                {
                    DateTime date = gridStart.AddDays(col * 7 + row);
                    if (date < startDate || date > endDate) continue;
                    int level = levels.TryGetValue(date, out int lv) ? lv : 0;
                    var cell = new RectangleF(gx + col * (cellSize + gap), gy + row * (cellSize + gap), cellSize, cellSize);
                    r.FillRoundedRect(cell, 1.8f, GitHubLevelColor(theme, level));
                }
            }

            float legendY = gy + gridH + 10.0f;
            // English keeps its 34 px label; a longer translated word pushes the swatches
            // and the "More" label to the right, still inside the card.
            float lessW = 34.0f + TranslatedExtra(r, state, "Less", 8.2f, false);
            r.DrawTextStr("Less", new RectangleF(x, legendY, lessW, 12.0f), 8.2f, false, FeatureInk(theme, 110));
            float swatchX = x + lessW + 2.0f;
            for (int i = 0; i < 5; i++)
                r.FillRoundedRect(new RectangleF(swatchX + i * 11.0f, legendY + 2.0f, 8.0f, 8.0f), 1.6f,
                    GitHubLevelColor(theme, i));
            float moreX = swatchX + 55.0f + 5.0f;
            float moreW = 36.0f + TranslatedExtra(r, state, "More", 8.2f, false);
            r.DrawTextStr("More", new RectangleF(moreX, legendY, moreW, 12.0f), 8.2f, false,
                FeatureInk(theme, 110));

            string updated = state.GitHub.FetchedMs > 0
                ? Localization.T("Updated") + " " +
                  Math.Max(0, (ConfigManager.GetTickMs() - state.GitHub.FetchedMs) / 60000) + Localization.T("m ago")
                : "";
            r.DrawTextStr(updated, new RectangleF(x, legendY, w, 12.0f), 7.8f, false, FeatureInk(theme, 85),
                hAlign: StringAlignment.Far);
        }

        private static Color GitHubLevelColor(ThemeSpec theme, int level)
        {
            if (level <= 0) return theme.IsLight ? Color.FromArgb(30, 22, 28, 24) : Color.FromArgb(24, 255, 255, 255);
            if (theme.IsLight)
            {
                return level switch
                {
                    1 => Color.FromArgb(255, 155, 233, 168),
                    2 => Color.FromArgb(255, 64, 196, 99),
                    3 => Color.FromArgb(255, 48, 161, 78),
                    _ => Color.FromArgb(255, 33, 110, 57)
                };
            }
            return level switch
            {
                1 => Color.FromArgb(255, 14, 68, 41),
                2 => Color.FromArgb(255, 0, 109, 50),
                3 => Color.FromArgb(255, 38, 166, 65),
                _ => Color.FromArgb(255, 57, 211, 83)
            };
        }

        // ====================================================================
        // AI chat
        // ====================================================================
        private static void RenderAiChatPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            var installed = AiChatService.DetectInstalledApps();
            var activeApp = AiChatService.EnsureSelectedApp(state);

            r.DrawTextStr("AI Assistant", new RectangleF(x, y - 1.0f, 150.0f, 22.0f), 14.5f, true, theme.TextPrimary);

            // Show chips for locally installed AI apps so the user can pick which one to connect to
            if (installed.Count > 0)
            {
                float chipX = x;
                float chipY = y + 23.0f;
                for (int i = 0; i < installed.Count && chipX < x + w - 58.0f; i++)
                {
                    var app = installed[i];
                    float cw = Math.Clamp(app.Name.Length * 6.5f + 16.0f, 48.0f, 78.0f);
                    bool selected = activeApp != null && activeApp.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase);
                    string capId = app.Id;
                    FeatureChip(r, state, "ai-app-" + capId, app.Name, new RectangleF(chipX, chipY, cw, 20.0f), theme, selected,
                        () => AiChatService.SelectInstalledApp(state, capId));
                    chipX += cw + 5.0f;
                }
            }
            else
            {
                r.DrawTextStr("No local AI apps detected", new RectangleF(x, y + 23.0f, w - 70.0f, 16.0f), 8.8f, false, theme.TextMuted);
            }

            if (activeApp != null)
            {
                // Read-only "See Screen" vision toggle chip (sends a snapshot of your screen with each question)
                var screenChip = new RectangleF(x + w - 150.0f, y + 1.0f, 76.0f, 22.0f);
                FeatureChip(r, state, "ai-vision", state.AiScreenVisionEnabled ? "Screen On" : "See Screen", screenChip, theme,
                    state.AiScreenVisionEnabled,
                    () =>
                    {
                        state.AiScreenVisionEnabled = !state.AiScreenVisionEnabled;
                        WindowsSystemHooks.RequestUiWake();
                    });

                if (activeApp.IsInteractiveOnlyCli && activeApp.HasLocalCli && string.IsNullOrWhiteSpace(AiChatService.CurrentKey(state)))
                {
                    r.DrawTextStr("TUI Ready", new RectangleF(x + w - 70.0f, y + 3.0f, 70.0f, 16.0f), 8.2f, true, Color.FromArgb(255, 48, 209, 88), mono: true, hAlign: StringAlignment.Far);
                }
                else if (activeApp.HasHeadlessCli && string.IsNullOrWhiteSpace(AiChatService.CurrentKey(state)))
                {
                    r.DrawTextStr("CLI Ready", new RectangleF(x + w - 70.0f, y + 3.0f, 70.0f, 16.0f), 8.2f, true, Color.FromArgb(255, 48, 209, 88), mono: true, hAlign: StringAlignment.Far);
                }
                else if (activeApp.Id.Equals("Ollama", StringComparison.OrdinalIgnoreCase) ||
                         activeApp.Id.Equals("LMStudio", StringComparison.OrdinalIgnoreCase))
                {
                    r.DrawTextStr("Free Local", new RectangleF(x + w - 70.0f, y + 3.0f, 70.0f, 16.0f), 8.2f, true, Color.FromArgb(255, 48, 209, 88), mono: true, hAlign: StringAlignment.Far);
                }
                else
                {
                    bool needs = AiChatService.NeedsKey(state);
                    var connChip = new RectangleF(x + w - 68.0f, y + 1.0f, 68.0f, 22.0f);
                    FeatureChip(r, state, "ai-key", needs ? "Connect" : "Connected", connChip, theme, needs,
                        () => FeatureActions.EditAiKey(state));
                }
            }

            var area = new RectangleF(x, y + 48.0f, w, 180.0f);
            if (state.AiChatMessages.Count == 0)
            {
                string subtitle = activeApp == null
                    ? "Install ChatGPT, Claude, Gemini, Freebuff, Ollama, or LM Studio to connect."
                    : activeApp.IsInteractiveOnlyCli && activeApp.HasLocalCli && string.IsNullOrWhiteSpace(AiChatService.CurrentKey(state))
                        ? $"{activeApp.Name} runs free in Terminal (no API key). Send a prompt to copy it & launch {activeApp.Name}."
                        : activeApp.HasHeadlessCli && string.IsNullOrWhiteSpace(AiChatService.CurrentKey(state))
                            ? $"Connected directly to local {activeApp.Name} CLI (no API key) — toggle See Screen for visual questions."
                            : AiChatService.NeedsKey(state)
                                ? $"No local {activeApp.Name} CLI found. Click Connect for an API key, or use Ollama / LM Studio free."
                                : $"Connected to {activeApp.Name} ({state.Settings.AiModel}) — toggle See Screen so AI can see your screen.";
                FeatureEmpty(r, area.X, area.Y, area.Width, area.Height, "chatgpt",
                    activeApp != null ? $"Ask {activeApp.Name}" : "No local AI found", subtitle, theme);
            }
            else
            {
                const float lineH = 12.3f;
                float used = 0.0f;
                var visible = new List<(AiChatMessage Msg, float Height)>();
                int end = Math.Max(0, state.AiChatMessages.Count - 1 - Math.Max(0, state.AiChatScroll));
                for (int i = end; i >= 0; i--)
                {
                    AiChatMessage msg = state.AiChatMessages[i];
                    float h = 16.0f + Math.Clamp((int)Math.Ceiling(Math.Max(1, (msg.Content ?? "").Length) / 48.0), 1, 8) * lineH;
                    if (used + h > area.Height && visible.Count > 0) break;
                    visible.Insert(0, (msg, h));
                    used += h + 6.0f;
                }

                float by = area.Y + Math.Max(0.0f, area.Height - used);
                foreach (var (msg, height) in visible)
                {
                    bool user = msg.Role == "user";
                    float bubbleW = user ? Math.Min(area.Width * 0.94f, 56.0f + (msg.Content ?? "").Length * 6.0f) : area.Width * 0.86f;
                    bubbleW = Math.Max(96.0f, Math.Min(bubbleW, area.Width));
                    float bx = user ? area.Right - bubbleW : area.X;
                    var bubble = new RectangleF(bx, by + 11.0f, bubbleW, height - 6.0f);
                    r.FillRoundedRect(bubble, 10.0f, user
                        ? Color.FromArgb(48, theme.Accent.R, theme.Accent.G, theme.Accent.B)
                        : FeatureSurface(theme));
                    if (!user) r.DrawRoundedRect(bubble, 10.0f, FeatureBorder(theme), 1.0f);
                    r.DrawTextStr(user ? "YOU" : "AI", new RectangleF(bx + 8.0f, by - 1.0f, 40.0f, 11.0f),
                        7.3f, true, user ? theme.Accent : FeatureInk(theme, 130), mono: true);
                    r.DrawTextStr(msg.Content ?? "", new RectangleF(bubble.X + 9.0f, bubble.Y + 4.0f,
                        bubble.Width - 18.0f, bubble.Height - 8.0f), 9.5f, false, theme.TextPrimary,
                        vAlign: StringAlignment.Near, noWrap: false);
                    by += height + 6.0f;
                }
                if (state.AiChatBusy)
                {
                    r.DrawTextStr("Thinking…", new RectangleF(area.X + 10.0f, area.Bottom - 16.0f, 120.0f, 14.0f),
                        8.8f, false, theme.TextMuted, mono: true);
                }
                if (state.AiChatMessages.Count > 1)
                {
                    r.DrawTextStr(state.AiChatScroll > 0 ? "wheel ↑ history" : "wheel ↓ latest",
                        new RectangleF(area.Right - 90.0f, area.Y - 12.0f, 90.0f, 12.0f), 7.3f, false,
                        FeatureInk(theme, 80), hAlign: StringAlignment.Far);
                }
            }

            if (state.AiChatError.Length > 0)
            {
                r.DrawTextStr(state.AiChatError, new RectangleF(x, y + 232.0f, w, 14.0f), 8.2f, false,
                    Color.FromArgb(255, 255, 112, 102));
            }

            FeatureInput(r, state, theme, new RectangleF(x, y + 250.0f, w, 32.0f), NotchInputKind.AiChat,
                state.AiChatBusy ? "Waiting for a reply…" : "Ask your AI…", "Send",
                () => FeatureActions.BeginInput(state, NotchInputKind.AiChat),
                () => FeatureActions.SubmitInlineInput(state), state.AiChatBusy);

            var clear = new RectangleF(x + w - 70.0f, y + 284.0f, 70.0f, 13.0f);
            r.DrawTextStr("Clear chat", clear, 7.4f, false, FeatureInk(theme, 95), hAlign: StringAlignment.Far);
            r.AddHitRegion("ai-clear", clear, () => FeatureActions.ClearAiChat(state));
            r.DrawTextStr("Enter sends · Esc leaves", new RectangleF(x, y + 284.0f, w - 66.0f, 13.0f),
                7.8f, false, FeatureInk(theme, 85));
        }

        // ====================================================================
        // AI usage
        // ====================================================================
        private static void RenderAiUsagePanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            AiUsageService.EnsureFresh(state);
            float ts = Math.Clamp(state.Settings.TextScale * Math.Max(1.0f, r.TextScaleMultiplier), 1.0f, 1.85f);
            float refreshW = Math.Clamp(68.0f * ts, 74.0f, 118.0f);
            r.DrawTextStr("AI usage", new RectangleF(x, y - 1.0f, Math.Max(120.0f, w - refreshW - 10.0f), 24.0f), 15.0f, true, theme.TextPrimary);
            string detectedLabel = state.AiUsage.DetectedTools.Count > 0
                ? "Installed: " + string.Join(" · ", state.AiUsage.DetectedTools)
                : "Scanning installed AI tools…";
            r.DrawTextStr(detectedLabel,
                new RectangleF(x, y + 19.0f, Math.Max(80.0f, w - refreshW - 12.0f), 16.0f), 8.8f, false, theme.TextMuted);
            var refresh = new RectangleF(x + w - refreshW, y + 1.0f, refreshW, 23.0f);
            FeatureChip(r, state, "usage-refresh", state.AiUsage.Loading ? "…" : "Refresh", refresh, theme, false,
                () => AiUsageService.EnsureFresh(state, force: true), !state.AiUsage.Loading);

            float cardGap = 6.0f;
            float cardW = (w - cardGap * 2.0f) / 3.0f;
            RenderUsageCard(r, x, y + 40.0f, cardW, "TODAY", state.AiUsage.TodayInput, state.AiUsage.TodayOutput,
                state.AiUsage.TodayCostUsd, theme);
            RenderUsageCard(r, x + cardW + cardGap, y + 40.0f, cardW, "7 DAYS", state.AiUsage.WeekInput,
                state.AiUsage.WeekOutput, state.AiUsage.WeekCostUsd, theme);
            RenderUsageCard(r, x + (cardW + cardGap) * 2.0f, y + 40.0f, cardW, "ALL-TIME", state.AiUsage.AllTimeInput,
                state.AiUsage.AllTimeOutput, state.AiUsage.AllTimeCostUsd, theme);

            float listY = y + 114.0f;
            FeatureLabel(r, "By model", x, listY, w, theme);
            listY += 18.0f;
            if (state.AiUsage.Models.Count == 0)
            {
                string text = state.AiUsage.Loading && !state.AiUsage.Scanned
                    ? "Scanning local agent logs…"
                    : state.AiUsage.Error.Length > 0
                        ? state.AiUsage.Error
                        : "No Claude Code or Codex usage in the last 7 days.";
                r.DrawTextStr(text, new RectangleF(x, listY + 8.0f, w, 22.0f), 9.4f, false,
                    state.AiUsage.Error.Length > 0 ? Color.FromArgb(255, 255, 112, 102) : theme.TextMuted,
                    hAlign: StringAlignment.Center);
            }
            else
            {
                int totalModels = state.AiUsage.Models.Count;
                int visibleCount = Math.Min(4, totalModels);
                state.AiUsageModelListRect = new RectangleF(x, listY - 4.0f, w, visibleCount * 24.0f + 8.0f);
                int maxScroll = Math.Max(0, totalModels - visibleCount);
                int offset = Math.Clamp(state.AiUsageScroll, 0, maxScroll);
                if (totalModels > visibleCount)
                {
                    r.DrawTextStr($"{offset + 1}-{offset + visibleCount} of {totalModels} · wheel scrolls",
                        new RectangleF(x, listY - 17.0f, w, 14.0f), 7.5f, false, FeatureInk(theme, 110), hAlign: StringAlignment.Far);
                }
                for (int i = 0; i < visibleCount; i++)
                {
                    AiUsageModelRow row = state.AiUsage.Models[offset + i];
                    float ry = listY + i * 24.0f;
                    r.FillRoundedRect(new RectangleF(x, ry, w, 23.0f), 8.0f, FeatureInk(theme, theme.IsLight ? 8 : 12));
                    float costW = row.CostUsd > 0 ? Math.Clamp(54.0f * ts, 52.0f, w * 0.20f) : 22.0f;
                    float tokW = Math.Clamp(76.0f * ts, 74.0f, w * 0.25f);
                    float modelW = Math.Max(90.0f, w - 18.0f - tokW - costW - 10.0f);
                    r.DrawTextStr(ShortModel(row.Model), new RectangleF(x + 9.0f, ry, modelW, 23.0f), 8.8f, false,
                        theme.TextPrimary);
                    r.DrawTextStr(Compact(row.InputTokens + row.OutputTokens) + " tok",
                        new RectangleF(x + w - 9.0f - costW - 6.0f - tokW, ry, tokW, 23.0f), 8.6f, false, theme.TextMuted,
                        mono: true, hAlign: StringAlignment.Far);
                    r.DrawTextStr(row.CostUsd > 0 ? Money(row.CostUsd) : "—",
                        new RectangleF(x + w - 9.0f - costW, ry, costW, 23.0f), 8.6f, true, theme.TextPrimary,
                        mono: true, hAlign: StringAlignment.Far);
                }
            }

            var balances = new List<string>();
            if (!string.IsNullOrWhiteSpace(state.AiUsage.FreebuffBalance))
                balances.Add("Freebuff · " + state.AiUsage.FreebuffBalance);
            if (!string.IsNullOrWhiteSpace(state.AiUsage.OpenRouterBalance))
                balances.Add("OpenRouter · " + state.AiUsage.OpenRouterBalance);
            if (balances.Count > 0)
                r.DrawTextStr(string.Join("  ·  ", balances),
                    new RectangleF(x, y + 208.0f, w, 15.0f), 8.2f, false, theme.Accent);
            string scanned = state.AiUsage.ScannedAtMs > 0
                ? "Scanned " + Math.Max(0, (ConfigManager.GetTickMs() - state.AiUsage.ScannedAtMs) / 60000) + "m ago"
                : "";
            bool hasFreebuff = state.AiUsage.DetectedTools.Exists(t =>
                t.Equals("Freebuff", StringComparison.OrdinalIgnoreCase) || t.Equals("Free Buff", StringComparison.OrdinalIgnoreCase));
            string footerSources = hasFreebuff
                ? " · Local Claude, ChatGPT/Codex, Gemini & Freebuff"
                : " · Local Claude, ChatGPT/Codex & Gemini logs";
            r.DrawTextStr(scanned + footerSources,
                new RectangleF(x, y + 230.0f, w, 14.0f), 7.4f, false, FeatureInk(theme, 90));
        }

        private static void RenderUsageCard(
            LiquidGlassRenderer r, float x, float y, float w, string label,
            long input, long output, double cost, ThemeSpec theme)
        {
            var card = new RectangleF(x, y, w, 66.0f);
            FeatureCard(r, card, theme, 11.0f);
            r.DrawTextStr(label, new RectangleF(x + 10.0f, y + 7.0f, w - 20.0f, 12.0f), 7.4f, true,
                FeatureInk(theme, 115), mono: true);
            r.DrawTextStr(Compact(input + output), new RectangleF(x + 10.0f, y + 21.0f, w - 20.0f, 26.0f),
                18.0f, true, theme.TextPrimary, mono: true);
            r.DrawTextStr("tokens · " + Money(cost), new RectangleF(x + 10.0f, y + 47.0f, w - 20.0f, 14.0f),
                8.4f, false, theme.TextMuted);
        }

        private static string ShortModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return "Unknown";
            string m = model.Replace("claude-", "").Replace("gpt-", "GPT-");
            return m.Length > 46 ? m.Substring(0, 45) + "…" : m;
        }

        // ====================================================================
        // Discord
        // ====================================================================
        private static void RenderDiscordPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            float ts = Math.Clamp(state.Settings.TextScale * Math.Max(1.0f, r.TextScaleMultiplier), 1.0f, 1.85f);
            r.DrawLucideIcon("discord", x + 9.0f, y + 11.0f, 14.2f, Color.FromArgb(255, 88, 101, 242));
            r.DrawTextStr("Discord", new RectangleF(x + 22.0f, y - 1.0f, 150.0f, 24.0f), 15.0f, true, theme.TextPrimary);
            string status = state.Discord.Connected ? (state.Discord.InVoice ? "In a voice channel" : "Connected")
                : state.Discord.Connecting ? "Connecting…" : "Voice, from the notch";
            r.DrawTextStr(status, new RectangleF(x, y + 19.0f, w - 24.0f, 16.0f), 8.8f, false, theme.TextMuted);
            r.FillCircle(x + w - 8.0f, y + 13.0f, 3.4f, state.Discord.Connected
                ? Color.FromArgb(255, 48, 209, 88)
                : state.Discord.Connecting ? Color.FromArgb(255, 255, 159, 10)
                : FeatureInk(theme, 90));

            string clientId = state.Settings.DiscordClientId ?? "";
            if (string.IsNullOrWhiteSpace(clientId))
            {
                r.DrawTextStr("Connect Discord (1-time setup)", new RectangleF(x, y + 40.0f, w, 18.0f), 10.8f, true, theme.TextPrimary);
                r.DrawTextStr(
                    "1. Click Open Discord page. Click New Application and name it OpenPixel.\n" +
                    "2. Click OAuth2, add the address to Redirects, then click Save Changes.\n" +
                    "3. Copy the Client ID and the Secret. Click Setup & Connect.",
                    new RectangleF(x, y + 60.0f, w - 4.0f, 56.0f), 8.8f, false, theme.TextMuted, noWrap: false);
                float setupW = MeasureButtonWidth(r, state, "Setup & Connect", 10.0f, true, 24.0f, 128.0f, w * 0.42f);
                float devW = MeasureButtonWidth(r, state, "Open Portal", 9.6f, true, 22.0f, 98.0f, 120.0f);
                float copyW = Math.Max(78.0f, w - setupW - devW - 14.0f);
                FeatureButton(r, state, "disc-setup", "Setup & Connect",
                    new RectangleF(x, y + 124.0f, setupW, 30.0f), theme,
                    () => FeatureActions.SetupDiscordWizard(state), primary: true);
                FeatureButton(r, state, "disc-dev", "Open Portal",
                    new RectangleF(x + setupW + 7.0f, y + 124.0f, devW, 30.0f), theme,
                    FeatureActions.OpenDiscordDeveloper);
                FeatureChip(r, state, "disc-copy-url", "Copy URL",
                    new RectangleF(x + setupW + devW + 14.0f, y + 127.0f, Math.Min(copyW, 92.0f), 24.0f), theme, false,
                    FeatureActions.CopyDiscordRedirectUrl);
                r.DrawTextStr("Unlocks: mute/deafen, per-member volume, Krisp noise filter, quick-join voice & call timer.",
                    new RectangleF(x, y + 162.0f, w, 28.0f), 8.2f, false, FeatureInk(theme, 125), noWrap: false);
                return;
            }

            if (!state.Discord.Connected)
            {
                string line = state.Discord.Connecting
                    ? (string.IsNullOrWhiteSpace(state.Discord.Error) ? "Waiting for Discord desktop app… Click Authorize in Discord if prompted." : DiscordService.PlainError(state.Discord.Error))
                    : "Make sure Discord desktop is open, then click Connect. Authorize once in Discord and it stays linked.";
                r.DrawTextStr(line, new RectangleF(x, y + 48.0f, w, 46.0f), 9.0f, false,
                    state.Discord.Error.Length > 0 && !state.Discord.Connecting
                        ? Color.FromArgb(255, 255, 112, 102) : theme.TextMuted, noWrap: false);
                if (state.Discord.Connecting)
                {
                    float cancelW = Math.Clamp(86.0f * ts, 88.0f, 140.0f);
                    FeatureButton(r, state, "disc-cancel", "Cancel", new RectangleF(x, y + 102.0f, cancelW, 30.0f),
                        theme, () => FeatureActions.DisconnectDiscord(state));
                }
                else
                {
                    float connW = Math.Clamp(102.0f * ts, 102.0f, 142.0f);
                    float wizW = Math.Clamp(96.0f * ts, 96.0f, 134.0f);
                    FeatureButton(r, state, "disc-connect", "Connect", new RectangleF(x, y + 102.0f, connW, 30.0f),
                        theme, () => FeatureActions.ConnectDiscord(state), primary: true);
                    FeatureChip(r, state, "disc-wizard", "Edit Setup",
                        new RectangleF(x + connW + 8.0f, y + 105.0f, wizW, 24.0f), theme, false,
                        () => FeatureActions.SetupDiscordWizard(state));
                    FeatureChip(r, state, "disc-open-pre", "Open Discord",
                        new RectangleF(x + connW + wizW + 14.0f, y + 105.0f, Math.Max(82.0f, w - connW - wizW - 14.0f), 24.0f), theme, false,
                        FeatureActions.OpenDiscord);
                }
                return;
            }

            if (!state.Discord.InVoice || state.Discord.ShowChannelSwitcher)
            {
                if (state.Discord.InVoice)
                {
                    FeatureChip(r, state, "disc-back-call", "Back to Call",
                        new RectangleF(x + w - 96.0f, y + 2.0f, 80.0f, 22.0f), theme, true,
                        () => { state.Discord.ShowChannelSwitcher = false; WindowsSystemHooks.RequestUiWake(); });
                }

                if (state.Discord.VoiceChannels.Count > 0)
                {
                    FeatureLabel(r, state.Discord.InVoice ? "Switch voice channel" : "Quick-join voice channels", x, y + 36.0f, w, theme);
                    int maxCh = Math.Min(4, state.Discord.VoiceChannels.Count);
                    float rowStep = maxCh >= 4 ? 26.5f : 31.0f;
                    float rowH = maxCh >= 4 ? 24.0f : 28.0f;
                    for (int i = 0; i < maxCh; i++)
                    {
                        var ch = state.Discord.VoiceChannels[i];
                        bool isCurrentCh = state.Discord.InVoice && string.Equals(ch.Id, state.Discord.ChannelId, StringComparison.Ordinal);
                        float cy = y + 52.0f + i * rowStep;
                        var chRect = new RectangleF(x, cy, w, rowH);
                        FeatureCard(r, chRect, theme, 8.5f);
                        r.DrawLucideIcon("volume", chRect.X + 13.0f, chRect.Y + rowH * 0.5f, 11.5f,
                            isCurrentCh ? Color.FromArgb(255, 48, 209, 88) : Color.FromArgb(255, 88, 101, 242), 1.7f);
                        string chLabel = string.IsNullOrWhiteSpace(ch.GuildName) ? ch.Name : $"{ch.Name} · {ch.GuildName}";
                        r.DrawTextStr(EndEllipsis(chLabel, 34), new RectangleF(chRect.X + 25.0f, chRect.Y, chRect.Width - 90.0f, rowH), 9.2f, true, theme.TextPrimary);
                        string capturedChId = ch.Id;
                        string capturedGid = ch.GuildId;
                        FeatureChip(r, state, $"disc-join-{i}", isCurrentCh ? "Here" : "Join",
                            new RectangleF(chRect.Right - 56.0f, chRect.Y + (rowH - 20.0f) * 0.5f, 50.0f, 20.0f), theme, isCurrentCh,
                            () => DiscordService.JoinVoiceChannel(state, capturedChId, capturedGid), !isCurrentCh);
                    }
                }
                else
                {
                    FeatureEmpty(r, x, y + 40.0f, w, 118.0f, "discord", "Connected · Ready",
                        "Join a voice channel in Discord or use audio controls below.", theme);
                }

                float row1Y = y + 162.0f;
                FeatureChip(r, state, "disc-idle-mute", state.Discord.SelfMute ? "Unmute" : "Mute",
                    new RectangleF(x, row1Y, 64.0f, 24.0f), theme, state.Discord.SelfMute, () => DiscordService.ToggleMute(state));
                FeatureChip(r, state, "disc-idle-deaf", state.Discord.SelfDeaf ? "Undeaf" : "Deafen",
                    new RectangleF(x + 68.0f, row1Y, 66.0f, 24.0f), theme, state.Discord.SelfDeaf, () => DiscordService.ToggleDeafen(state));
                FeatureChip(r, state, "disc-idle-ptt", state.Discord.PushToTalk ? "PTT" : "VAD",
                    new RectangleF(x + 138.0f, row1Y, 48.0f, 24.0f), theme, state.Discord.PushToTalk, () => DiscordService.TogglePushToTalk(state));
                FeatureChip(r, state, "disc-idle-krisp", "Krisp",
                    new RectangleF(x + 190.0f, row1Y, 50.0f, 24.0f), theme, state.Discord.NoiseSuppression, () => DiscordService.ToggleNoiseSuppression(state));
                FeatureChip(r, state, "disc-idle-vol-", "-",
                    new RectangleF(x + w - 96.0f, row1Y, 22.0f, 24.0f), theme, false, () => DiscordService.AdjustOutputVolume(state, -10.0f));
                r.DrawTextStr($"{(int)MathF.Round(state.Discord.OutputVolume)}%",
                    new RectangleF(x + w - 72.0f, row1Y, 46.0f, 24.0f), 8.6f, true, theme.TextMuted, mono: true, hAlign: StringAlignment.Center);
                FeatureChip(r, state, "disc-idle-vol+", "+",
                    new RectangleF(x + w - 24.0f, row1Y, 22.0f, 24.0f), theme, false, () => DiscordService.AdjustOutputVolume(state, 10.0f));

                float openW = Math.Clamp(114.0f * ts, 118.0f, 175.0f);
                FeatureButton(r, state, "disc-open", "Open Discord", new RectangleF(x, y + 196.0f, openW, 28.0f),
                    theme, FeatureActions.OpenDiscord);
                FeatureChip(r, state, "disc-disconnect", "Disconnect",
                    new RectangleF(x + w - 84.0f, y + 198.0f, 84.0f, 24.0f), theme, false,
                    () => FeatureActions.DisconnectDiscord(state));
                return;
            }

            // In Voice: header with channel, guild, member count, live call duration, and quick Channels switcher
            if (state.Discord.VoiceChannels.Count > 1)
            {
                FeatureChip(r, state, "disc-switch-ch", "Channels",
                    new RectangleF(x + w - 88.0f, y + 2.0f, 70.0f, 22.0f), theme, false,
                    () => { state.Discord.ShowChannelSwitcher = true; WindowsSystemHooks.RequestUiWake(); });
            }
            string callTimer = state.Discord.CallStartedMs > 0
                ? FormatTimeSec(Math.Max(0.0, (ConfigManager.GetTickMs() - state.Discord.CallStartedMs) / 1000.0))
                : "0:00";
            r.DrawTextStr(state.Discord.ChannelName, new RectangleF(x, y + 40.0f, w - 122.0f, 20.0f), 12.0f, true, theme.TextPrimary);
            r.DrawTextStr($"{state.Discord.Members.Count} in call · {callTimer}",
                new RectangleF(x + w - 122.0f, y + 41.0f, 122.0f, 18.0f), 8.5f, true, Color.FromArgb(255, 48, 209, 88), mono: true, hAlign: StringAlignment.Far);
            if (!string.IsNullOrWhiteSpace(state.Discord.GuildName))
                r.DrawTextStr(state.Discord.GuildName, new RectangleF(x, y + 59.0f, w, 14.0f), 8.2f, false, theme.TextMuted);

            int max = Math.Min(3, state.Discord.Members.Count);
            for (int i = 0; i < max; i++)
            {
                DiscordMemberInfo member = state.Discord.Members[i];
                float my = y + 76.0f + i * 31.0f;
                var mCard = new RectangleF(x, my - 2.0f, w, 27.0f);
                FeatureCard(r, mCard, theme, 8.0f);

                Color colour = MemberColor(member.Name);
                float avCx = x + 15.0f;
                float avCy = my + 11.5f;
                if (member.Speaking)
                    r.FillCircle(avCx, avCy, 11.0f, Color.FromArgb(220, 48, 209, 88));
                r.FillCircle(avCx, avCy, 9.0f, Color.FromArgb(230, colour.R, colour.G, colour.B));
                r.DrawTextStr(Initials(member.Name), new RectangleF(avCx - 9.0f, avCy - 9.0f, 18.0f, 18.0f), 7.6f, true,
                    Color.White, hAlign: StringAlignment.Center);
                r.DrawTextStr(EndEllipsis(member.Name, 16), new RectangleF(x + 30.0f, my + 1.0f, w - 186.0f, 21.0f), 10.0f, member.Speaking,
                    member.Speaking ? Color.FromArgb(255, 134, 255, 168) : theme.TextPrimary);

                // Clean, spacious per-member volume & mute controls (readable % + reliable click hitboxes)
                string capUid = member.Id;
                if (!string.IsNullOrWhiteSpace(capUid))
                {
                    FeatureChip(r, state, $"disc-m-vdn-{i}", "−",
                        new RectangleF(x + w - 150.0f, my + 1.0f, 24.0f, 21.0f), theme, false,
                        () => DiscordService.AdjustMemberVolume(state, capUid, -10.0f));
                    r.DrawTextStr($"{(int)MathF.Round(member.LocalVolume)}%",
                        new RectangleF(x + w - 124.0f, my + 1.0f, 44.0f, 21.0f), 9.4f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Center);
                    FeatureChip(r, state, $"disc-m-vup-{i}", "+",
                        new RectangleF(x + w - 78.0f, my + 1.0f, 24.0f, 21.0f), theme, false,
                        () => DiscordService.AdjustMemberVolume(state, capUid, 10.0f));
                    FeatureChip(r, state, $"disc-m-mute-{i}", member.LocalMute ? "Muted" : "Mute",
                        new RectangleF(x + w - 51.0f, my + 1.0f, 46.0f, 21.0f), theme, member.LocalMute,
                        () => DiscordService.ToggleMemberLocalMute(state, capUid));
                }
            }
            if (state.Discord.Members.Count == 0)
                r.DrawTextStr("You're the only one here.", new RectangleF(x, y + 82.0f, w, 18.0f), 9.2f, false, theme.TextMuted);

            // Audio settings row: PTT/VAD + Krisp + Mic Vol + Out Vol
            float utilY = y + 162.0f;
            FeatureChip(r, state, "disc-ptt", state.Discord.PushToTalk ? "PTT" : "Voice Act",
                new RectangleF(x, utilY, 74.0f, 24.0f), theme, state.Discord.PushToTalk, () => DiscordService.TogglePushToTalk(state));
            FeatureChip(r, state, "disc-krisp", "Krisp",
                new RectangleF(x + 78.0f, utilY, 48.0f, 24.0f), theme, state.Discord.NoiseSuppression, () => DiscordService.ToggleNoiseSuppression(state));
            // Mic input volume
            FeatureChip(r, state, "disc-mic-dn", "Mic-",
                new RectangleF(x + 132.0f, utilY, 38.0f, 24.0f), theme, false, () => DiscordService.AdjustInputVolume(state, -10.0f));
            r.DrawTextStr($"{(int)MathF.Round(state.Discord.InputVolume)}%",
                new RectangleF(x + 171.0f, utilY, 34.0f, 24.0f), 8.0f, true, theme.TextMuted, mono: true, hAlign: StringAlignment.Center);
            FeatureChip(r, state, "disc-mic-up", "Mic+",
                new RectangleF(x + 206.0f, utilY, 38.0f, 24.0f), theme, false, () => DiscordService.AdjustInputVolume(state, 10.0f));
            // Output volume
            FeatureChip(r, state, "disc-vol-down", "Out-",
                new RectangleF(x + w - 114.0f, utilY, 38.0f, 24.0f), theme, false, () => DiscordService.AdjustOutputVolume(state, -10.0f));
            r.DrawTextStr($"{(int)MathF.Round(state.Discord.OutputVolume)}%",
                new RectangleF(x + w - 75.0f, utilY, 36.0f, 24.0f), 8.0f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Center);
            FeatureChip(r, state, "disc-vol-up", "Out+",
                new RectangleF(x + w - 38.0f, utilY, 38.0f, 24.0f), theme, false, () => DiscordService.AdjustOutputVolume(state, 10.0f));

            // Main call actions: Mute, Deafen, Open, Leave Call
            float controlsY = y + 194.0f;
            FeatureButton(r, state, "disc-mute", state.Discord.SelfMute ? "Unmute" : "Mute",
                new RectangleF(x, controlsY, 82.0f, 28.0f), theme, () => DiscordService.ToggleMute(state), primary: state.Discord.SelfMute);
            FeatureButton(r, state, "disc-deafen", state.Discord.SelfDeaf ? "Undeafen" : "Deafen",
                new RectangleF(x + 88.0f, controlsY, 88.0f, 28.0f), theme, () => DiscordService.ToggleDeafen(state), primary: state.Discord.SelfDeaf);
            FeatureChip(r, state, "disc-open-call", "Open",
                new RectangleF(x + 182.0f, controlsY + 2.0f, 54.0f, 24.0f), theme, false, FeatureActions.OpenDiscord);
            var leaveRect = new RectangleF(x + w - 92.0f, controlsY, 92.0f, 28.0f);
            float lHov = EaseHover(state, "disc-leave-call", r.IsHovered(leaveRect, state.PointerDipX, state.PointerDipY));
            r.FillRoundedRect(leaveRect, 14.0f, Color.FromArgb((int)(210 + 40 * lHov), 255, 69, 58));
            r.DrawTextStr("Leave Call", leaveRect, 9.8f, true, Color.White, hAlign: StringAlignment.Center);
            r.AddHitRegion("disc-leave-call", leaveRect, () => DiscordService.LeaveVoiceChannel(state));
        }

        // ====================================================================
        // File conversion
        // ====================================================================
        private static void RenderFilesPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            r.DrawTextStr("Convert", new RectangleF(x, y - 1.0f, 150.0f, 24.0f), 15.0f, true, theme.TextPrimary);
            r.DrawTextStr("Images and PDF, locally", new RectangleF(x, y + 21.0f, w - 140.0f, 15.0f), 9.0f, false, theme.TextMuted);
            var folderChip = new RectangleF(x + w - 104.0f, y + 1.0f, 104.0f, 23.0f);
            FeatureChip(r, state, "files-folder", "Output folder", folderChip, theme, false,
                () => FeatureActions.PickConversionOutput(state));

            string source = state.Conversion.SourcePath;
            bool hasSource = !string.IsNullOrWhiteSpace(source) && File.Exists(source);
            var sourceCard = new RectangleF(x, y + 40.0f, w, 58.0f);
            FeatureCard(r, sourceCard, theme, 11.0f);
            if (!hasSource)
            {
                r.DrawLucideIcon("upload", x + 26.0f, y + 69.0f, 20.0f, FeatureInk(theme, 140));
                r.DrawTextStr("Choose a file to convert", new RectangleF(x + 44.0f, y + 48.0f, w - 150.0f, 20.0f),
                    10.0f, true, theme.TextPrimary);
                // Two lines instead of one cut-off line: the formats and the drop hint
                // did not fit the card in any language.
                r.DrawTextStr("PNG, JPG, WebP, BMP, GIF or PDF · drop it anywhere on the island",
                    new RectangleF(x + 44.0f, y + 64.0f, w - 150.0f, 28.0f), 8.2f, false, theme.TextMuted,
                    noWrap: false, vAlign: StringAlignment.Near);
                FeatureChip(r, state, "files-choose", "Choose", new RectangleF(x + w - 78.0f, y + 55.0f, 68.0f, 26.0f),
                    theme, false, () => FeatureActions.ChooseConversionFile(state));
                r.AddHitRegion("files-drop", sourceCard, () => FeatureActions.ChooseConversionFile(state));
            }
            else
            {
                r.FillRoundedRect(new RectangleF(x + 8.0f, y + 49.0f, 40.0f, 40.0f), 8.0f,
                    Color.FromArgb(34, theme.Accent.R, theme.Accent.G, theme.Accent.B));
                r.DrawLucideIcon("file-text", x + 28.0f, y + 69.0f, 19.0f, theme.Accent);
                string name = Path.GetFileName(source);
                r.DrawTextStr(name, new RectangleF(x + 56.0f, y + 48.0f, w - 160.0f, 18.0f), 9.8f, true, theme.TextPrimary);
                long bytes = 0;
                try { bytes = new FileInfo(source).Length; } catch { }
                r.DrawTextStr(Path.GetExtension(source).TrimStart('.').ToUpperInvariant() + " · " + SizeText(bytes),
                    new RectangleF(x + 56.0f, y + 65.0f, w - 160.0f, 15.0f), 8.2f, false, theme.TextMuted);
                FeatureChip(r, state, "files-change", "Change", new RectangleF(x + w - 70.0f, y + 55.0f, 60.0f, 24.0f),
                    theme, false, () => FeatureActions.ChooseConversionFile(state));
            }

            string[] formats = FileConversionService.FormatsFor(source);
            FeatureLabel(r, "Convert to", x, y + 106.0f, w, theme);
            float chipX = x;
            for (int i = 0; i < formats.Length; i++)
            {
                float chipW = 46.0f;
                bool active = string.Equals(formats[i], state.Conversion.TargetFormat, StringComparison.OrdinalIgnoreCase);
                FeatureChip(r, state, "files-fmt-" + formats[i], formats[i],
                    new RectangleF(chipX, y + 122.0f, chipW, 24.0f), theme, active,
                    () => FeatureActions.SetConversionFormat(state, formats[i]));
                chipX += chipW + 6.0f;
            }

            float optY = y + 154.0f;
            bool qualityRelevant = state.Conversion.TargetFormat == "JPG" || state.Conversion.TargetFormat == "WEBP";
            if (qualityRelevant)
            {
                r.DrawTextStr("Quality", new RectangleF(x, optY, 48.0f, 24.0f), 8.6f, false, theme.TextMuted);
                FeatureChip(r, state, "files-q-minus", "−", new RectangleF(x + 48.0f, optY, 24.0f, 24.0f),
                    theme, false, () => FeatureActions.StepQuality(state, -5));
                r.DrawTextStr(state.Settings.FileConversionQuality + "%", new RectangleF(x + 76.0f, optY, 42.0f, 24.0f),
                    9.0f, true, theme.TextPrimary, mono: true, hAlign: StringAlignment.Center);
                FeatureChip(r, state, "files-q-plus", "+", new RectangleF(x + 120.0f, optY, 24.0f, 24.0f),
                    theme, false, () => FeatureActions.StepQuality(state, 5));
            }
            else
            {
                r.DrawTextStr("Lossless output", new RectangleF(x, optY, 100.0f, 24.0f), 8.6f, false, theme.TextMuted);
            }
            string maxLabel = state.Settings.FileConversionMaxDimension <= 0
                ? "Original size" : "Max " + state.Settings.FileConversionMaxDimension + "px";
            FeatureChip(r, state, "files-max", maxLabel, new RectangleF(x + w - 96.0f, optY, 96.0f, 24.0f),
                theme, false, () => FeatureActions.StepMaxDimension(state));

            float actionY = y + 188.0f;
            FeatureButton(r, state, "files-convert", state.Conversion.Busy
                    ? (state.Conversion.ProgressPercent >= 0 ? state.Conversion.ProgressPercent + "%" : "Converting…")
                    : "Convert",
                new RectangleF(x, actionY, 104.0f, 32.0f), theme,
                () => FeatureActions.ConvertFile(state), primary: true, enabled: hasSource && !state.Conversion.Busy);
            FeatureButton(r, state, "files-open", "Open folder",
                new RectangleF(x + 112.0f, actionY, 100.0f, 32.0f), theme,
                () => FeatureActions.OpenConversionOutput(state), enabled: hasSource || state.Conversion.LastOutputPath.Length > 0);

            string status = state.Conversion.Error.Length > 0 ? state.Conversion.Error
                : state.Conversion.LastOutputPath.Length > 0 ? "Saved to " + ShortenPath(state.Conversion.LastOutputPath, 48)
                : state.Conversion.Status;
            if (status.Length > 0)
            {
                r.DrawTextStr(status, new RectangleF(x, y + 228.0f, w, 30.0f), 8.4f, false,
                    state.Conversion.Error.Length > 0 ? Color.FromArgb(255, 255, 112, 102) : theme.TextMuted,
                    noWrap: false);
            }
            if (!state.Conversion.Busy)
            {
                r.DrawTextStr("Shift + right-click any file in Explorer → Convert with OpenPixel",
                    new RectangleF(x, y + 257.0f, w, 14.0f), 8.0f, false, FeatureInk(theme, 82));
            }
            if (state.Conversion.Busy && state.Conversion.ProgressPercent >= 0)
            {
                var track = new RectangleF(x, y + 260.0f, w, 3.0f);
                r.FillRoundedRect(track, 1.5f, FeatureInk(theme, 20));
                r.FillRoundedRect(new RectangleF(x, y + 260.0f, w * state.Conversion.ProgressPercent / 100.0f, 3.0f),
                    1.5f, theme.Accent);
            }
        }

        // ====================================================================
        // Wallpaper manager
        // ====================================================================
        private static readonly Dictionary<string, (long Ticks, Bitmap Image)> WallpaperThumbs = new(StringComparer.OrdinalIgnoreCase);

        private static void RenderWallpapersPanel(
            LiquidGlassRenderer r, GlobalAppState state,
            float x, float y, float w, ThemeSpec theme, float timeSec)
        {
            WallpaperService.EnsureFiles(state);
            string folder = WallpaperService.CurrentFolder(state);
            r.DrawTextStr("Wallpapers", new RectangleF(x, y - 1.0f, 180.0f, 24.0f), 15.0f, true, theme.TextPrimary);
            r.DrawTextStr(ShortenPath(folder, 54), new RectangleF(x, y + 21.0f, w - 160.0f, 15.0f), 8.9f, false, theme.TextMuted);
            // Right-anchored chips: a longer translated word grows leftwards, so the
            // card edge and the English layout stay where they are.
            float pickW = 112.0f + TranslatedExtra(r, state, "Desktop Picker", 9.7f, true);
            float foldW = 50.0f + TranslatedExtra(r, state, "Folder", 9.7f, true);
            float nextW = 42.0f + TranslatedExtra(r, state, "Next", 9.7f, true);
            var nextChip = new RectangleF(x + w - nextW, y + 1.0f, nextW, 23.0f);
            var foldChip = new RectangleF(nextChip.X - 6.0f - foldW, y + 1.0f, foldW, 23.0f);
            var pickChip = new RectangleF(foldChip.X - 6.0f - pickW, y + 1.0f, pickW, 23.0f);
            FeatureChip(r, state, "wp-picker", "Desktop Picker", pickChip,
                theme, true, IslandMainForm.ToggleWallpaperPicker);
            FeatureChip(r, state, "wp-folder", "Folder", foldChip,
                theme, false, () => FeatureActions.PickWallpaperFolder(state));
            FeatureChip(r, state, "wp-next", "Next", nextChip,
                theme, false, () => FeatureActions.NextWallpaper(state), state.WallpaperFiles.Count > 0);

            int count = state.WallpaperFiles.Count;
            state.WallpaperPage = Math.Clamp(state.WallpaperPage, 0, Math.Max(0, (count - 1) / 6));
            if (count == 0)
            {
                FeatureEmpty(r, x, y + 36.0f, w, 180.0f, "image", "No wallpapers yet",
                    "Choose a folder of JPG, PNG, WebP, BMP or GIF images. Click a thumbnail to set it.", theme);
                FeatureButton(r, state, "wp-empty-folder", "Choose a folder",
                    new RectangleF(x + w * 0.5f - 70.0f, y + 196.0f, 140.0f, 30.0f), theme,
                    () => FeatureActions.PickWallpaperFolder(state), primary: true);
                return;
            }

            const int cols = 3;
            float gap = 7.0f;
            float cellW = (w - gap * (cols - 1)) / cols;
            float cellH = 60.0f;
            int pageStart = state.WallpaperPage * 6;
            int shown = Math.Min(6, count - pageStart);
            for (int i = 0; i < shown; i++)
            {
                int absolute = pageStart + i;
                int col = i % cols, row = i / cols;
                var cell = new RectangleF(x + col * (cellW + gap), y + 40.0f + row * (cellH + gap), cellW, cellH);
                Bitmap thumb = LoadWallpaperThumb(state.WallpaperFiles[absolute], (int)Math.Max(80, cellW), (int)cellH);
                if (thumb != null)
                {
                    DrawImageCover(r, thumb, cell, 8.0f);
                }
                else
                {
                    r.FillRoundedRect(cell, 8.0f, FeatureInk(theme, 16));
                    r.DrawLucideIcon("image", cell.X + cell.Width * 0.5f, cell.Y + cell.Height * 0.5f, 20.0f,
                        FeatureInk(theme, 110));
                }
                bool current = absolute == state.Settings.WallpaperIndex;
                if (current)
                {
                    r.DrawRoundedRect(new RectangleF(cell.X - 1.0f, cell.Y - 1.0f, cell.Width + 2.0f, cell.Height + 2.0f),
                        9.0f, theme.Accent, 2.0f);
                    r.FillCircle(cell.Right - 10.0f, cell.Y + 10.0f, 6.0f, theme.Accent);
                    r.DrawLucideIcon("check", cell.Right - 10.0f, cell.Y + 10.0f, 8.0f, OnAccent(theme.Accent), 2.0f);
                }
                int index = absolute;
                r.AddHitRegion("wp-set-" + i, cell, () => FeatureActions.ApplyWallpaper(state, index));
            }
            if (count > 6)
            {
                int pages = (count + 5) / 6;
                r.DrawTextStr((state.WallpaperPage + 1) + " / " + pages,
                    new RectangleF(x, y + 182.0f, w - 90.0f, 13.0f), 7.6f, false, FeatureInk(theme, 95));
                FeatureChip(r, state, "wp-page-prev", "‹", new RectangleF(x + w - 82.0f, y + 179.0f, 20.0f, 18.0f),
                    theme, false, () => FeatureActions.PageWallpapers(state, -1), state.WallpaperPage > 0);
                FeatureChip(r, state, "wp-page-next", "›", new RectangleF(x + w - 56.0f, y + 179.0f, 20.0f, 18.0f),
                    theme, false, () => FeatureActions.PageWallpapers(state, 1), state.WallpaperPage < pages - 1);
            }

            // The caption keeps its English width and grows for a longer translated word,
            // so the chips after it start where the caption really ends.
            float fitLabelW = 40.0f + TranslatedExtra(r, state, "FIT", 8.4f, true);
            FeatureLabel(r, "Fit", x, y + 194.0f, fitLabelW, theme);
            float fitX = x + fitLabelW - 2.0f;
            foreach (string fit in WallpaperService.Fits)
            {
                // English sets the smallest comfortable width. A translated fit name grows its
                // own chip inside the free space of this row instead of being cut off.
                float chipW = (fit == "Center" ? 54.0f : 44.0f) + TranslatedExtra(r, state, fit, 9.7f, true);
                FeatureChip(r, state, "wp-fit-" + fit, fit,
                    new RectangleF(fitX, y + 190.0f, chipW, 22.0f), theme,
                    string.Equals(fit, state.Settings.WallpaperFit, StringComparison.OrdinalIgnoreCase),
                    () => FeatureActions.SetWallpaperFit(state, fit));
                fitX += chipW + 5.0f;
            }

            FeatureLabel(r, "Rotate", x, y + 226.0f, 62.0f, theme);
            float rotX = x + 58.0f;
            (string Label, int Minutes)[] rotations = { ("Off", 0), ("15m", 15), ("1h", 60), ("1d", 1440) };
            foreach (var rotation in rotations)
            {
                FeatureChip(r, state, "wp-rot-" + rotation.Minutes, rotation.Label,
                    new RectangleF(rotX, y + 222.0f, 42.0f, 22.0f), theme,
                    state.Settings.WallpaperRotationMinutes == rotation.Minutes,
                    () => FeatureActions.SetWallpaperRotation(state, rotation.Minutes));
                rotX += 47.0f;
            }

            if (state.WallpaperError.Length > 0)
            {
                r.DrawTextStr(state.WallpaperError, new RectangleF(x, y + 250.0f, w, 16.0f), 8.2f, false,
                    Color.FromArgb(255, 255, 112, 102));
            }
            else
            {
                r.DrawTextStr("Click a thumbnail to set it. Stills replace live video.",
                    new RectangleF(x, y + 250.0f, w, 14.0f), 7.5f, false, FeatureInk(theme, 90));
            }
        }

        private static Bitmap LoadWallpaperThumb(string path, int width, int height)
        {
            try
            {
                string key = path ?? "";
                long ticks = File.GetLastWriteTimeUtc(path).Ticks;
                lock (WallpaperThumbs)
                {
                    if (WallpaperThumbs.TryGetValue(key, out var cached) && cached.Ticks == ticks)
                        return cached.Image;
                }

                Bitmap source = null;
                if (Path.GetExtension(path).Equals(".webp", StringComparison.OrdinalIgnoreCase))
                {
                    using var input = File.OpenRead(path);
                    using var bitmap = SKBitmap.Decode(input);
                    if (bitmap == null) return null;
                    using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 90);
                    using var ms = new MemoryStream();
                    data.SaveTo(ms);
                    ms.Position = 0;
                    source = new Bitmap(ms);
                }
                else
                {
                    using var file = Image.FromFile(path);
                    source = new Bitmap(file);
                }

                var thumb = new Bitmap(Math.Max(2, width), Math.Max(2, height));
                using (var g = Graphics.FromImage(thumb))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float scale = Math.Max(thumb.Width / (float)Math.Max(1, source.Width), thumb.Height / (float)Math.Max(1, source.Height));
                    float dw = source.Width * scale, dh = source.Height * scale;
                    g.DrawImage(source, (thumb.Width - dw) * 0.5f, (thumb.Height - dh) * 0.5f, dw, dh);
                }
                source.Dispose();

                lock (WallpaperThumbs)
                {
                    if (WallpaperThumbs.Count > 60) WallpaperThumbs.Clear();
                    WallpaperThumbs[key] = (ticks, thumb);
                }
                return thumb;
            }
            catch
            {
                return null;
            }
        }

        private static void DrawImageCover(LiquidGlassRenderer r, Bitmap image, RectangleF rect, float radius)
        {
            if (image == null) return;
            try
            {
                using GraphicsPath path = RoundedRectPath(rect, radius);
                Region previous = r.G.Clip;
                r.G.SetClip(path, CombineMode.Intersect);
                r.G.InterpolationMode = InterpolationMode.HighQualityBicubic;
                r.G.PixelOffsetMode = PixelOffsetMode.HighQuality;
                r.G.DrawImage(image, rect);
                r.G.Clip = previous;
            }
            catch { }
        }
    }
}
