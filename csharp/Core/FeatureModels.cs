using System;
using System.Collections.Generic;

namespace OpenPixel.Core
{
    public enum NotchInputKind
    {
        None = 0,
        Terminal = 1,
        AiChat = 2
    }

    public sealed class TerminalLine
    {
        public string Text { get; set; } = "";
        public bool IsCommand { get; set; }
        public bool IsError { get; set; }
    }

    public sealed class AiChatMessage
    {
        public string Role { get; set; } = "user"; // "user" or "assistant"
        public string Content { get; set; } = "";
        public long AtMs { get; set; }
    }

    public sealed class GitHubDay
    {
        public DateTime Date { get; set; }
        public int Count { get; set; }
        public int Level { get; set; } // 0..4
    }

    public sealed class GitHubSnapshot
    {
        public bool Loading { get; set; }
        public bool HasData { get; set; }
        public string Username { get; set; } = "";
        public int SelectedYear { get; set; } = DateTime.Today.Year;
        public int Total { get; set; }
        public int Today { get; set; }
        public int CurrentStreak { get; set; }
        public int LongestStreak { get; set; }
        public string Error { get; set; } = "";
        public long FetchedMs { get; set; }
        public List<GitHubDay> Days { get; } = new();
    }

    public sealed class DiscordMemberInfo
    {
        public string Name { get; set; } = "";
        public string AvatarUrl { get; set; } = "";
        public bool Muted { get; set; }
        public bool Deafened { get; set; }
        public bool SelfMute { get; set; }
        public bool SelfDeaf { get; set; }
    }

    public sealed class DiscordSnapshot
    {
        public bool Connecting { get; set; }
        public bool Connected { get; set; }
        public bool Authenticated { get; set; }
        public bool InVoice { get; set; }
        public string ChannelName { get; set; } = "";
        public string GuildName { get; set; } = "";
        public string Error { get; set; } = "";
        public bool SelfMute { get; set; }
        public bool SelfDeaf { get; set; }
        public long UpdatedMs { get; set; }
        public List<DiscordMemberInfo> Members { get; } = new();
    }

    public sealed class InstalledAiApp
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string CliPath { get; set; } = "";
        public string DataDir { get; set; } = "";
        public string DefaultModel { get; set; } = "";
        public string BaseUrl { get; set; } = "";
        public bool IsInteractiveOnlyCli { get; set; } = false;
        public bool HasLocalCli => !string.IsNullOrWhiteSpace(CliPath);
        public bool HasHeadlessCli => HasLocalCli && !IsInteractiveOnlyCli;
    }

    public sealed class AiUsageModelRow
    {
        public string Model { get; set; } = "";
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public double CostUsd { get; set; }
    }

    public sealed class AiUsageSnapshot
    {
        public bool Loading { get; set; }
        public bool Scanned { get; set; }
        public long ScannedAtMs { get; set; }
        public long TodayInput { get; set; }
        public long TodayOutput { get; set; }
        public long WeekInput { get; set; }
        public long WeekOutput { get; set; }
        public double TodayCostUsd { get; set; }
        public double WeekCostUsd { get; set; }
        public string Error { get; set; } = "";
        public string OpenRouterBalance { get; set; } = "";
        public string FreebuffBalance { get; set; } = "";
        public List<string> DetectedTools { get; } = new();
        public List<AiUsageModelRow> Models { get; } = new();
    }

    public sealed class ConversionSnapshot
    {
        public string SourcePath { get; set; } = "";
        public string TargetFormat { get; set; } = "PNG";
        public bool Busy { get; set; }
        public string Status { get; set; } = "";
        public string Error { get; set; } = "";
        public string LastOutputPath { get; set; } = "";
        public int ProgressPercent { get; set; } = -1;
    }

    public static class FeatureCredentialTargets
    {
        public const string DiscordToken = "OpenPixel/Discord/AccessToken";
        public const string DiscordClientSecret = "OpenPixel/Discord/ClientSecret";

        public static string AiApiKey(string provider)
        {
            string p = string.IsNullOrWhiteSpace(provider) ? "OpenAI" : provider.Trim().ToLowerInvariant();
            return "OpenPixel/AI/" + p;
        }
    }
}
