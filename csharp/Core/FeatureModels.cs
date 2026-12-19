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

    public sealed class GitHubRepoInfo
    {
        public string FullName { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Language { get; set; } = "";
        public int Stars { get; set; }
        public int Forks { get; set; }
        public int OpenIssues { get; set; }
        public int Watchers { get; set; }
        public bool HasExactWatchers { get; set; }
        public string HtmlUrl { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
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
        public List<GitHubRepoInfo> Repos { get; } = new();
        public bool ReposLoading { get; set; }
        public string ReposError { get; set; } = "";
        public long ReposFetchedMs { get; set; }
        public bool ShowReposView { get; set; }
        public int RepoPage { get; set; }
    }

    public sealed class DiscordMemberInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string AvatarUrl { get; set; } = "";
        public bool Muted { get; set; }
        public bool Deafened { get; set; }
        public bool SelfMute { get; set; }
        public bool SelfDeaf { get; set; }
        public bool Speaking { get; set; }
        public bool LocalMute { get; set; }
        public float LocalVolume { get; set; } = 100.0f;
    }

    public sealed class DiscordVoiceChannelInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string GuildId { get; set; } = "";
        public string GuildName { get; set; } = "";
    }

    public sealed class DiscordSnapshot
    {
        public bool Connecting { get; set; }
        public bool Connected { get; set; }
        public bool Authenticated { get; set; }
        public bool InVoice { get; set; }
        public string ChannelId { get; set; } = "";
        public string ChannelName { get; set; } = "";
        public string GuildId { get; set; } = "";
        public string GuildName { get; set; } = "";
        public string Error { get; set; } = "";
        public bool SelfMute { get; set; }
        public bool SelfDeaf { get; set; }
        public bool PushToTalk { get; set; }
        public bool NoiseSuppression { get; set; } = true;
        public bool ShowChannelSwitcher { get; set; }
        public float OutputVolume { get; set; } = 100.0f;
        public float InputVolume { get; set; } = 100.0f;
        public long CallStartedMs { get; set; }
        public long UpdatedMs { get; set; }
        public List<DiscordMemberInfo> Members { get; } = new();
        public List<DiscordVoiceChannelInfo> VoiceChannels { get; } = new();
    }

    public enum FriendPlatform
    {
        Discord = 0,
        Xbox = 1,
        Steam = 2
    }

    public sealed class OnlineFriendInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public FriendPlatform Platform { get; set; }
        public string Status { get; set; } = "Online"; // "Online", "In-Game", "Away", "In Voice"
        public string Activity { get; set; } = "";
        public bool IsPlaying => !string.IsNullOrWhiteSpace(Activity);
    }

    public sealed class OnlineFriendsSnapshot
    {
        public bool Loading { get; set; }
        public long UpdatedMs { get; set; }
        public string StatusNote { get; set; } = "";
        public bool DiscordReady { get; set; }
        public bool SteamReady { get; set; }
        public bool XboxReady { get; set; }
        // One plain sentence per source, so an empty list always says why.
        public string DiscordNote { get; set; } = "";
        public string SteamNote { get; set; } = "";
        public string XboxNote { get; set; } = "";
        public List<OnlineFriendInfo> Friends { get; } = new();
    }

    public enum EasySnapShortcut
    {
        Shift = 0,
        Ctrl = 1,
        Alt = 2,
        RightClick = 3,
        Always = 4
    }

    public enum EasySnapLayoutPreset
    {
        Columns2 = 0,
        Columns3 = 1,
        PriorityGrid = 2,
        Grid2x2 = 3,
        Rows2 = 4,
        LeftMainRightStack = 5,
        RightMainLeftStack = 6,
        FocusCenter = 7,
        Custom = 8
    }

    public sealed class EasySnapZoneNorm
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float W { get; set; }
        public float H { get; set; }
    }

    public sealed class EasySnapMonitorConfig
    {
        public bool Enabled { get; set; } = true;
        public EasySnapLayoutPreset Layout { get; set; } = EasySnapLayoutPreset.PriorityGrid;
        public int GapPx { get; set; } = 8;
        public List<EasySnapZoneNorm> CustomZones { get; set; } = new();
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
        public long AllTimeInput { get; set; }
        public long AllTimeOutput { get; set; }
        public double TodayCostUsd { get; set; }
        public double WeekCostUsd { get; set; }
        public double AllTimeCostUsd { get; set; }
        public string Error { get; set; } = "";
        public string OpenRouterBalance { get; set; } = "";
        public string FreebuffBalance { get; set; } = "";
        public List<string> DetectedTools { get; } = new();
        public List<AiUsageModelRow> Models { get; } = new();

        // Claude plan limits (ClaudePlanUsageService): percent used of each window.
        public bool PlanHasData { get; set; }
        public bool PlanLoading { get; set; }
        public string PlanError { get; set; } = "";
        public long PlanFetchedMs { get; set; }
        public string PlanName { get; set; } = "";
        public double PlanSessionPct { get; set; }
        public DateTime PlanSessionResetsUtc { get; set; }
        public double PlanWeekPct { get; set; }
        public DateTime PlanWeekResetsUtc { get; set; }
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
        public const string DiscordRefreshToken = "OpenPixel/Discord/RefreshToken";
        public const string DiscordClientSecret = "OpenPixel/Discord/ClientSecret";
        public const string SteamApiKey = "OpenPixel/Friends/SteamApiKey";
        public const string XboxApiKey = "OpenPixel/Friends/XboxApiKey";

        public static string AiApiKey(string provider)
        {
            string p = string.IsNullOrWhiteSpace(provider) ? "OpenAI" : provider.Trim().ToLowerInvariant();
            return "OpenPixel/AI/" + p;
        }
    }
}
