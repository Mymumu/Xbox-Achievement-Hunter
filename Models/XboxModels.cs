using System.Text.Json;

namespace XboxAchievementHunter.Models;

public sealed class BridgeRequest
{
    public string? Id { get; set; }
    public string Action { get; set; } = "";
    public JsonElement? Payload { get; set; }
}

public sealed class BridgeResponse
{
    public string Type { get; set; } = "response";
    public string? Id { get; set; }
    public string? Event { get; set; }
    public bool Ok { get; set; }
    public object? Data { get; set; }
    public string? Error { get; set; }
}

public sealed class PersistedSession
{
    public string RefreshToken { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string XAuthToken { get; set; } = "";
    public string Xuid { get; set; } = "";
    public string Gamertag { get; set; } = "";
    public DateTimeOffset XAuthExpiresUtc { get; set; } = DateTimeOffset.MinValue;
    public bool IsManualToken { get; set; }
}

public sealed class UserProfileCache
{
    public string Xuid { get; set; } = "";
    public string Gamertag { get; set; } = "";
    public string ModernGamertag { get; set; } = "";
    public string GamerpicUrl { get; set; } = "";
    public int Gamerscore { get; set; }
    public string AccountTier { get; set; } = "";
    public string CurrentlyPlaying { get; set; } = "";
    public string ActiveDevice { get; set; } = "";
    public DateTimeOffset LastUpdatedUtc { get; set; } = DateTimeOffset.MinValue;
}

public sealed class CachedGame
{
    public string TitleId { get; set; } = "";
    public string Pfn { get; set; } = "";
    public string StoreProductId { get; set; } = "";
    public string ServiceConfigId { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public List<string> Devices { get; set; } = new();
    public string MediaItemType { get; set; } = "";
    public bool IsXbox360 { get; set; }
    public DateTimeOffset LastTimePlayedUtc { get; set; } = DateTimeOffset.MinValue;

    public int CurrentAchievements { get; set; }
    public int TotalAchievements { get; set; }
    public int CurrentGamerscore { get; set; }
    public int TotalGamerscore { get; set; }
    public double ProgressPercentage { get; set; }
    public int? MinutesPlayed { get; set; }

    // Historical completion tracking to catch DLC / newly added achievements!
    public bool EverCompleted100 { get; set; }
    public int PeakCompletedGamerscore { get; set; }
    public int PeakCompletedAchievements { get; set; }
    public DateTimeOffset? FirstCompleted100Utc { get; set; }
    public bool LostCompletionAlert { get; set; }
    public bool WatchlistPinned { get; set; }
    public bool IsIgnored { get; set; }
    public bool IsOwned { get; set; }
    public bool IsGamesWithGold { get; set; }
    public bool IsPlayAnywhere { get; set; }
    public DateTimeOffset AcquiredDateUtc { get; set; } = DateTimeOffset.MinValue;
    public List<string> OwnedByAccounts { get; set; } = new();
    public int NewGamerscoreAddedSince100 { get; set; }
    public int NewAchievementsAddedSince100 { get; set; }

    // Achievement detail cache state
    public DateTimeOffset AchievementsSyncedUtc { get; set; } = DateTimeOffset.MinValue;
    public int AchievementsCacheCurrentCount { get; set; } = -1;
    public int AchievementsCacheTotalG { get; set; } = -1;
    public List<CachedAchievement> Achievements { get; set; } = new();

    public bool HasAchievements => TotalGamerscore > 0 || TotalAchievements > 0 || CurrentAchievements > 0;

    public bool IsUnplayedOwned =>
        IsOwned &&
        LastTimePlayedUtc == DateTimeOffset.MinValue &&
        CurrentAchievements == 0 &&
        CurrentGamerscore == 0 &&
        (MinutesPlayed ?? 0) == 0;

    public bool IsCompleted100 =>
        HasAchievements &&
        (ProgressPercentage >= 100.0 ||
         (TotalGamerscore > 0 && CurrentGamerscore >= TotalGamerscore) ||
         (TotalAchievements > 0 && CurrentAchievements >= TotalAchievements && TotalGamerscore == 0));

    // Heuristic for games completed BEFORE this app was installed:
    // Base games usually have 1000G; if CurrentGamerscore >= 1000 && TotalGamerscore > CurrentGamerscore,
    // there's a strong chance base game was 100%'d and DLC achievements were added later!
    public bool SuspectedNewDlc =>
        !IsCompleted100 &&
        HasAchievements &&
        CurrentGamerscore >= 1000 &&
        TotalGamerscore > CurrentGamerscore &&
        (CurrentGamerscore % 1000 == 0 || ProgressPercentage >= 75.0);

    public bool NeedsAchievementsRefresh =>
        Achievements.Count == 0 ||
        AchievementsCacheCurrentCount != CurrentAchievements ||
        AchievementsCacheTotalG != TotalGamerscore;
}

public sealed class CachedAchievement
{
    public string Id { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string DescriptionEn { get; set; } = "";
    public string LockedDescriptionEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DescriptionZh { get; set; } = "";
    public string LockedDescriptionZh { get; set; } = "";
    public bool HasOfficialZh { get; set; }
    public bool IsMachineTranslatedZh { get; set; }

    public bool IsUnlocked { get; set; }
    public string ProgressState { get; set; } = "NotStarted";
    public DateTimeOffset? TimeUnlockedUtc { get; set; }
    public int Gamerscore { get; set; }
    public bool IsSecret { get; set; }
    public double RarityPercentage { get; set; }
    public string RarityCategory { get; set; } = "";
    public string IconUrl { get; set; } = "";

    // Optional progress bar for incremental achievements (e.g., 42 / 100)
    public string? ProgressCurrent { get; set; }
    public string? ProgressTarget { get; set; }
}

public sealed class LocalCacheDocument
{
    public int SchemaVersion { get; set; } = 2;
    public string AccountXuid { get; set; } = "";
    public UserProfileCache? Profile { get; set; }
    public DateTimeOffset LastFullLibrarySyncUtc { get; set; } = DateTimeOffset.MinValue;
    public List<CachedGame> Games { get; set; } = new();
    public Dictionary<string, List<CachedAchievement>> PreviewAchievements { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ProcessedStoreProductIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class GameSummaryDto
{
    public string TitleId { get; set; } = "";
    public string Pfn { get; set; } = "";
    public string StoreProductId { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public List<string> Devices { get; set; } = new();
    public bool IsXbox360 { get; set; }
    public string LastTimePlayedUtc { get; set; } = "";
    public int CurrentAchievements { get; set; }
    public int TotalAchievements { get; set; }
    public int CurrentGamerscore { get; set; }
    public int TotalGamerscore { get; set; }
    public double ProgressPercentage { get; set; }
    public int? MinutesPlayed { get; set; }
    public bool HasAchievements { get; set; }
    public bool IsCompleted100 { get; set; }
    public bool EverCompleted100 { get; set; }
    public bool LostCompletionAlert { get; set; }
    public bool SuspectedNewDlc { get; set; }
    public bool WatchlistPinned { get; set; }
    public bool IsIgnored { get; set; }
    public bool IsOwned { get; set; }
    public bool IsUnplayedOwned { get; set; }
    public bool IsGamesWithGold { get; set; }
    public bool IsPlayAnywhere { get; set; }
    public string AcquiredDateUtc { get; set; } = "";
    public List<string> OwnedByAccounts { get; set; } = new();
    public int NewGamerscoreAddedSince100 { get; set; }
    public int NewAchievementsAddedSince100 { get; set; }
    public bool HasCachedDetails { get; set; }
    public string AchievementsSyncedUtc { get; set; } = "";
}

public sealed class LocalInstalledGameDto
{
    public string Id { get; set; } = "";
    public string TitleId { get; set; } = "";
    public string TitleIdHex { get; set; } = "";
    public string PackageFullName { get; set; } = "";
    public string PackageFamilyName { get; set; } = "";
    public string LaunchAumid { get; set; } = "";
    public string FallbackExePath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string StoreId { get; set; } = "";
    public string InstallPath { get; set; } = "";
    public string DriveLetter { get; set; } = "";
    public string LocalIconUrl { get; set; } = "";
    public long SizeOnDiskBytes { get; set; }
}

public sealed class TranslatorConfig
{
    public string Provider { get; set; } = "free_auto"; // free_auto | deepl | openai_compat
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";
    public string TargetLang { get; set; } = "zh-CN";
}

public sealed class TranslatorConfigDto
{
    public string Provider { get; set; } = "free_auto";
    public bool HasApiKey { get; set; }
    public string ApiKeyPreview { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";
    public string TargetLang { get; set; } = "zh-CN";
}

public sealed class TimelineAchievementDto
{
    public string TitleId { get; set; } = "";
    public string GameNameEn { get; set; } = "";
    public string GameNameZh { get; set; } = "";
    public string GameCoverImage { get; set; } = "";
    public string Id { get; set; } = "";
    public string AchNameEn { get; set; } = "";
    public string AchNameZh { get; set; } = "";
    public string AchDescEn { get; set; } = "";
    public string AchDescZh { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public int Gamerscore { get; set; }
    public double RarityPercentage { get; set; }
    public string TimeUnlockedUtc { get; set; } = "";
}

public sealed class MonthlyActivityDto
{
    public string MonthKey { get; set; } = "";
    public int Count { get; set; }
}

public sealed class CompletedGameStatDto
{
    public string TitleId { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public int TotalAchievements { get; set; }
    public int TotalGamerscore { get; set; }
    public int? MinutesPlayed { get; set; }
    public string CompletedAtUtc { get; set; } = "";
    public bool IsExactTimestamp { get; set; }
    public bool IsMythic { get; set; } = true;
}

public sealed class TopPlayedGameDto
{
    public string TitleId { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public int MinutesPlayed { get; set; }
    public int CurrentGamerscore { get; set; }
    public int TotalGamerscore { get; set; }
    public double ProgressPercentage { get; set; }
    public bool IsCompleted100 { get; set; }
}

public sealed class YearlyTopGameDto
{
    public string TitleId { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public int GamerscoreEarnedInYear { get; set; }
    public int AchievementsInYear { get; set; }
    public bool IsCompleted100 { get; set; }
}

public sealed class YearlyRecapDto
{
    public int Year { get; set; }
    public int GamerscoreEarned { get; set; }
    public int AchievementsUnlocked { get; set; }
    public int MythicsCompleted { get; set; }
    public int GamesPlayedCount { get; set; }
    public long EstimatedMinutesPlayed { get; set; }
    public List<int> MonthlyCounts { get; set; } = new();
    public int BusiestMonth { get; set; }
    public int BusiestMonthCount { get; set; }
    public int LongestStreakDays { get; set; }
    public TimelineAchievementDto? RarestUnlock { get; set; }
    public YearlyTopGameDto? TopGamerscoreGame { get; set; }
    public List<TopPlayedGameDto> TopPlayedGames { get; set; } = new();
    public List<CompletedGameStatDto> CompletedGames { get; set; } = new();
}

public sealed class StatsOverviewDto
{
    public int TotalGames { get; set; }
    public int GamesWithAchievements { get; set; }
    public int PerfectGames { get; set; }
    public int NextMythicMilestone { get; set; }
    public int UncachedPlayedGamesCount { get; set; }
    public int InProgressGames { get; set; }
    public int IgnoredGames { get; set; }
    public int TotalGamerscore { get; set; }
    public int TotalPossibleGamerscore { get; set; }
    public int TotalUnlockedAchievements { get; set; }
    public long TotalMinutesPlayed { get; set; }
    public double AvgCompletionRate { get; set; }
    public int CachedDetailGamesCount { get; set; }
    public List<TimelineAchievementDto> RecentUnlocks { get; set; } = new();
    public List<TimelineAchievementDto> RarestUnlocks { get; set; } = new();
    public List<MonthlyActivityDto> MonthlyActivity { get; set; } = new();
    public List<CompletedGameStatDto> CompletedTimeline { get; set; } = new();
    public List<TopPlayedGameDto> TopPlayedAllTime { get; set; } = new();
    public List<YearlyRecapDto> YearlyRecaps { get; set; } = new();
}

public sealed class StoreAccountEntry
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Xuid { get; set; } = "";
    public string Gamertag { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset AddedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSyncedUtc { get; set; } = DateTimeOffset.MinValue;
    public int LastOwnedCount { get; set; }
    /// <summary>
    /// When true, this store account is completely skipped during startup auto-sync and Fast Sync
    /// (zero network requests / zero token refreshes for this account). Nullable so all existing
    /// bound Store accounts seamlessly default to true upon upgrade.
    /// </summary>
    public bool? ManualSyncOnly { get; set; }
}

public sealed class StoreAccountDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Xuid { get; set; } = "";
    public string Gamertag { get; set; } = "";
    public bool IsPrimaryAccount { get; set; }
    public string LastSyncedUtc { get; set; } = "";
    public int LastOwnedCount { get; set; }
    public bool ManualSyncOnly { get; set; }
}

public sealed class AppBootstrapDto
{
    public string AppVersion { get; set; } = "1.12.0";
    public string Platform { get; set; } = "windows";
    public bool SupportsLocalGames { get; set; } = true;
    public bool IsLoggedIn { get; set; }
    public bool HasStoreCollectionsAuth { get; set; }
    public bool NeedsStoreAuthForOwned { get; set; }
    public List<StoreAccountDto> StoreAccounts { get; set; } = new();
    public string? AuthError { get; set; }
    public UserProfileCache? Profile { get; set; }
    public string LastSyncUtc { get; set; } = "";
    public string CachePath { get; set; } = "";
    public int OwnedUnplayedCount { get; set; }
    public List<GameSummaryDto> Games { get; set; } = new();
    public List<LocalInstalledGameDto> InstalledGames { get; set; } = new();
}

public sealed class XboxConsoleStorageDto
{
    public string StorageDeviceId { get; set; } = "";
    public string StorageDeviceName { get; set; } = "";
    public bool IsDefault { get; set; }
    public bool IsGen9Compatible { get; set; }
    public long TotalSpaceBytes { get; set; }
    public long FreeSpaceBytes { get; set; }
}

public sealed class XboxConsoleDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ConsoleType { get; set; } = "";
    public string PowerState { get; set; } = "Unknown";
    public bool RemoteManagementEnabled { get; set; }
    public bool ConsoleStreamingEnabled { get; set; }
    public bool IsGameInstalled { get; set; }
    public List<XboxConsoleStorageDto> StorageDevices { get; set; } = new();
}

public sealed class RemoteInstallTargetInfoDto
{
    public string TitleId { get; set; } = "";
    public string StoreProductId { get; set; } = "";
    public string GameName { get; set; } = "";
    public string StoreWebUrl { get; set; } = "";
    public List<XboxConsoleDto> Consoles { get; set; } = new();
    public string? ConsoleListError { get; set; }
}

public sealed class RemoteInstallResultDto
{
    public bool Ok { get; set; }
    public string ConsoleId { get; set; } = "";
    public string ConsoleName { get; set; } = "";
    public string ProductId { get; set; } = "";
    public string OpId { get; set; } = "";
    public string OperationStatus { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public string Message { get; set; } = "";
}
