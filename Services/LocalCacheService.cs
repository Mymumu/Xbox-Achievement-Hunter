using System.IO;
using System.Text.Json;
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

public sealed class LocalCacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _appDataDir;
    private readonly object _lock = new();
    private LocalCacheDocument _doc = new();
    private string _currentPath = "";

    public LocalCacheService(string appDataDir)
    {
        _appDataDir = appDataDir;
        Directory.CreateDirectory(appDataDir);
        _currentPath = Path.Combine(_appDataDir, "cache.json");
    }

    public string CurrentCachePath => _currentPath;

    public LocalCacheDocument LoadForAccount(string xuid)
    {
        lock (_lock)
        {
            var safeXuid = string.IsNullOrWhiteSpace(xuid) ? "default" : SanitizeFilePart(xuid);
            _currentPath = Path.Combine(_appDataDir, $"cache_{safeXuid}.json");

            if (File.Exists(_currentPath))
            {
                try
                {
                    var json = File.ReadAllText(_currentPath);
                    var loaded = JsonSerializer.Deserialize<LocalCacheDocument>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.PreviewAchievements = new Dictionary<string, List<CachedAchievement>>(
                            loaded.PreviewAchievements ?? new(), StringComparer.OrdinalIgnoreCase);
                        loaded.ProcessedStoreProductIds = new HashSet<string>(
                            loaded.ProcessedStoreProductIds ?? new(), StringComparer.OrdinalIgnoreCase);
                        _doc = loaded;
                        return _doc;
                    }
                }
                catch
                {
                    // Start fresh if cache file is unreadable
                }
            }

            _doc = new LocalCacheDocument { AccountXuid = xuid };
            return _doc;
        }
    }

    public LocalCacheDocument Snapshot()
    {
        lock (_lock)
        {
            return _doc;
        }
    }

    public void UpdateProfile(UserProfileCache profile)
    {
        lock (_lock)
        {
            _doc.AccountXuid = profile.Xuid;
            _doc.Profile = profile;
            SaveUnlocked();
        }
    }

    /// <summary>
    /// Merges freshly fetched TitleHub records into the local cache while preserving:
    /// 1. Historical 100% completion status (so newly added DLC achievements are caught!)
    /// 2. Previously cached total achievement counts & bilingual achievement lists
    /// 3. User's pinned watchlist flags
    /// </summary>
    public SyncMergeResult MergeTitleHistory(List<TitleHubRecord> freshTitles)
    {
        lock (_lock)
        {
            var existingMap = _doc.Games.ToDictionary(g => g.TitleId, StringComparer.OrdinalIgnoreCase);
            var newlyBroken100 = new List<string>();
            int updatedCount = 0;

            foreach (var fresh in freshTitles)
            {
                if (!existingMap.TryGetValue(fresh.TitleId, out var game))
                {
                    // Also check if an owned unplayed Store record matches this played title by PFN or normalized name
                    game = _doc.Games.FirstOrDefault(g =>
                        (!string.IsNullOrWhiteSpace(fresh.Pfn) && string.Equals(g.Pfn, fresh.Pfn, StringComparison.OrdinalIgnoreCase)) ||
                        (g.TitleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase) &&
                         NormalizeTitleName(g.NameEn) == NormalizeTitleName(fresh.NameEn)));

                    if (game != null)
                    {
                        existingMap.Remove(game.TitleId);
                        game.TitleId = fresh.TitleId;
                        existingMap[fresh.TitleId] = game;
                    }
                    else
                    {
                        game = new CachedGame
                        {
                            TitleId = fresh.TitleId
                        };
                        _doc.Games.Add(game);
                        existingMap[fresh.TitleId] = game;
                    }
                }

                bool changed =
                    game.CurrentAchievements != fresh.CurrentAchievements ||
                    game.CurrentGamerscore != fresh.CurrentGamerscore ||
                    game.TotalGamerscore != fresh.TotalGamerscore ||
                    Math.Abs(game.ProgressPercentage - fresh.ProgressPercentage) > 0.01;

                if (changed) updatedCount++;

                game.Pfn = string.IsNullOrWhiteSpace(fresh.Pfn)
                    ? game.Pfn
                    : fresh.Pfn;
                game.ServiceConfigId = string.IsNullOrWhiteSpace(fresh.ServiceConfigId)
                    ? game.ServiceConfigId
                    : fresh.ServiceConfigId;
                game.NameEn = !string.IsNullOrWhiteSpace(fresh.NameEn) ? fresh.NameEn : game.NameEn;
                game.NameZh = !string.IsNullOrWhiteSpace(fresh.NameZh) ? fresh.NameZh : game.NameZh;
                if (!string.IsNullOrWhiteSpace(fresh.DisplayImage))
                    game.DisplayImage = fresh.DisplayImage;
                if (fresh.Devices.Count > 0)
                    game.Devices = fresh.Devices;
                game.MediaItemType = fresh.MediaItemType;
                game.IsXbox360 = fresh.IsXbox360;
                if (fresh.LastTimePlayedUtc > game.LastTimePlayedUtc)
                    game.LastTimePlayedUtc = fresh.LastTimePlayedUtc;

                game.CurrentAchievements = fresh.CurrentAchievements;
                // Keep hydrated TotalAchievements if TitleHub returns 0 (common on OneCore titles)
                if (fresh.TotalAchievements > 0)
                {
                    game.TotalAchievements = fresh.TotalAchievements;
                }
                else if (game.TotalAchievements > 0 && fresh.TotalGamerscore != game.TotalGamerscore)
                {
                    // Gamerscore total changed (DLC added!), reset cached total until re-hydrated
                    game.TotalAchievements = 0;
                }

                game.CurrentGamerscore = fresh.CurrentGamerscore;
                game.TotalGamerscore = fresh.TotalGamerscore;
                game.ProgressPercentage = fresh.ProgressPercentage;

                // --- Historical 100% Completion & New Achievement / DLC Detection ---
                if (game.IsCompleted100)
                {
                    if (!game.EverCompleted100)
                    {
                        game.EverCompleted100 = true;
                        game.FirstCompleted100Utc = game.LastTimePlayedUtc.Year >= 2005
                            ? game.LastTimePlayedUtc
                            : DateTimeOffset.UtcNow;
                    }
                    game.PeakCompletedGamerscore = Math.Max(game.PeakCompletedGamerscore, game.TotalGamerscore);
                    game.PeakCompletedAchievements = Math.Max(game.PeakCompletedAchievements,
                        Math.Max(game.TotalAchievements, game.CurrentAchievements));
                    game.LostCompletionAlert = false;
                    game.NewGamerscoreAddedSince100 = 0;
                    game.NewAchievementsAddedSince100 = 0;
                }
                else if (game.EverCompleted100 && game.HasAchievements)
                {
                    bool wasAlreadyAlerted = game.LostCompletionAlert;
                    game.LostCompletionAlert = true;
                    game.NewGamerscoreAddedSince100 = Math.Max(0, game.TotalGamerscore - game.PeakCompletedGamerscore);
                    int knownTotalAch = Math.Max(game.TotalAchievements, game.Achievements.Count);
                    game.NewAchievementsAddedSince100 = knownTotalAch > 0
                        ? Math.Max(0, knownTotalAch - game.PeakCompletedAchievements)
                        : 0;
                    if (!wasAlreadyAlerted)
                    {
                        newlyBroken100.Add(!string.IsNullOrWhiteSpace(game.NameZh) ? game.NameZh : game.NameEn);
                    }
                }
            }

            _doc.Games.Sort((a, b) => b.LastTimePlayedUtc.CompareTo(a.LastTimePlayedUtc));
            _doc.LastFullLibrarySyncUtc = DateTimeOffset.UtcNow;
            SaveUnlocked();

            return new SyncMergeResult
            {
                TotalGames = _doc.Games.Count,
                UpdatedGames = updatedCount,
                NewlyLostCompletionTitles = newlyBroken100
            };
        }
    }

    public HashSet<string> GetKnownStoreProductIds()
    {
        lock (_lock)
        {
            var set = new HashSet<string>(_doc.ProcessedStoreProductIds, StringComparer.OrdinalIgnoreCase);
            foreach (var g in _doc.Games)
            {
                if (!string.IsNullOrWhiteSpace(g.StoreProductId))
                    set.Add(g.StoreProductId);
            }
            return set;
        }
    }

    public List<string> GetStoreProductIdsForDlcMigration()
    {
        lock (_lock)
        {
            if (_doc.SchemaVersion >= 2)
                return new List<string>();

            var ids = _doc.Games
                .Where(g => g.IsUnplayedOwned && !string.IsNullOrWhiteSpace(g.StoreProductId))
                .Select(g => g.StoreProductId.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (ids.Count == 0)
            {
                _doc.SchemaVersion = 2;
                SaveUnlocked();
            }
            return ids;
        }
    }

    public int ApplyStoreDlcMigration(Dictionary<string, string> productKindsById)
    {
        lock (_lock)
        {
            foreach (var g in _doc.Games)
            {
                if (!string.IsNullOrWhiteSpace(g.StoreProductId))
                    _doc.ProcessedStoreProductIds.Add(g.StoreProductId.Trim().ToUpperInvariant());
            }

            int removed = _doc.Games.RemoveAll(g =>
                g.IsUnplayedOwned &&
                !string.IsNullOrWhiteSpace(g.StoreProductId) &&
                productKindsById.TryGetValue(g.StoreProductId.Trim().ToUpperInvariant(), out var kind) &&
                !string.Equals(kind, "Game", StringComparison.OrdinalIgnoreCase));

            _doc.SchemaVersion = 2;
            SaveUnlocked();
            return removed;
        }
    }

    public int MergeOwnedStoreGames(
        List<OwnedStoreGameRecord> ownedRecords,
        IEnumerable<string>? processedProductIds = null,
        Dictionary<string, (List<string> Owners, DateTimeOffset Acquired)>? ownershipByProductId = null,
        string? fallbackLegacyOwnerLabel = null)
    {
        lock (_lock)
        {
            bool dirty = false;
            if (processedProductIds != null)
            {
                foreach (var pid in processedProductIds)
                {
                    if (!string.IsNullOrWhiteSpace(pid) && _doc.ProcessedStoreProductIds.Add(pid))
                        dirty = true;
                }
            }

            // Refresh OwnedByAccounts & AcquiredDateUtc on already-cached games without extra catalog fetches!
            if (ownershipByProductId != null && ownershipByProductId.Count > 0)
            {
                foreach (var g in _doc.Games)
                {
                    if (!string.IsNullOrWhiteSpace(g.StoreProductId) &&
                        ownershipByProductId.TryGetValue(g.StoreProductId, out var own))
                    {
                        g.IsOwned = true;
                        g.OwnedByAccounts ??= new List<string>();
                        foreach (var lbl in own.Owners)
                        {
                            if (!string.IsNullOrWhiteSpace(lbl) &&
                                !g.OwnedByAccounts.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                            {
                                g.OwnedByAccounts.Add(lbl);
                                dirty = true;
                            }
                        }
                        if (own.Acquired > g.AcquiredDateUtc)
                        {
                            g.AcquiredDateUtc = own.Acquired;
                            dirty = true;
                        }
                    }
                    else if (g.IsOwned &&
                             !string.IsNullOrWhiteSpace(fallbackLegacyOwnerLabel) &&
                             (g.OwnedByAccounts == null || g.OwnedByAccounts.Count == 0))
                    {
                        // Pre-existing owned games (including bundle children synced before multi-account support) belong to primary Store account
                        g.OwnedByAccounts = new List<string> { fallbackLegacyOwnerLabel };
                        dirty = true;
                    }
                }
            }

            if (ownedRecords == null || ownedRecords.Count == 0)
            {
                if (dirty) SaveUnlocked();
                return 0;
            }
            var byTitleId = new Dictionary<string, CachedGame>(StringComparer.OrdinalIgnoreCase);
            var byPfn = new Dictionary<string, CachedGame>(StringComparer.OrdinalIgnoreCase);
            var byStoreId = new Dictionary<string, CachedGame>(StringComparer.OrdinalIgnoreCase);
            var byName = new Dictionary<string, CachedGame>(StringComparer.OrdinalIgnoreCase);

            foreach (var g in _doc.Games)
            {
                if (!string.IsNullOrWhiteSpace(g.TitleId)) byTitleId[g.TitleId] = g;
                if (!string.IsNullOrWhiteSpace(g.Pfn)) byPfn[g.Pfn] = g;
                if (!string.IsNullOrWhiteSpace(g.StoreProductId)) byStoreId[g.StoreProductId] = g;
                var norm = NormalizeTitleName(g.NameEn);
                if (!string.IsNullOrWhiteSpace(norm)) byName.TryAdd(norm, g);
            }

            int addedUnplayed = 0;
            foreach (var rec in ownedRecords)
            {
                CachedGame? match = null;
                if (!string.IsNullOrWhiteSpace(rec.TitleId)) byTitleId.TryGetValue(rec.TitleId, out match);
                if (match == null && !string.IsNullOrWhiteSpace(rec.Pfn)) byPfn.TryGetValue(rec.Pfn, out match);
                if (match == null && !string.IsNullOrWhiteSpace(rec.StoreProductId)) byStoreId.TryGetValue(rec.StoreProductId, out match);
                if (match == null)
                {
                    var norm = NormalizeTitleName(rec.NameEn);
                    if (!string.IsNullOrWhiteSpace(norm)) byName.TryGetValue(norm, out match);
                }

                if (match != null)
                {
                    match.IsOwned = true;
                    match.IsPlayAnywhere = match.IsPlayAnywhere || rec.IsPlayAnywhere;
                    match.IsGamesWithGold = rec.IsGamesWithGold && !match.IsOwned;
                    if (string.IsNullOrWhiteSpace(match.StoreProductId))
                        match.StoreProductId = rec.StoreProductId;
                    if (string.IsNullOrWhiteSpace(match.Pfn) && !string.IsNullOrWhiteSpace(rec.Pfn))
                        match.Pfn = rec.Pfn;
                    if (rec.AcquiredDateUtc > match.AcquiredDateUtc)
                        match.AcquiredDateUtc = rec.AcquiredDateUtc;
                    if (match.TitleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rec.TitleId))
                        match.TitleId = rec.TitleId;
                    if (string.IsNullOrWhiteSpace(match.DisplayImage) && !string.IsNullOrWhiteSpace(rec.DisplayImage))
                        match.DisplayImage = rec.DisplayImage;
                    if (match.TotalGamerscore == 0 && rec.TotalGamerscore > 0)
                        match.TotalGamerscore = rec.TotalGamerscore;
                    if (match.TotalAchievements == 0 && rec.TotalAchievements > 0)
                        match.TotalAchievements = rec.TotalAchievements;
                    match.OwnedByAccounts ??= new List<string>();
                    foreach (var lbl in rec.OwnedByAccounts)
                    {
                        if (!string.IsNullOrWhiteSpace(lbl) &&
                            !match.OwnedByAccounts.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                        {
                            match.OwnedByAccounts.Add(lbl);
                        }
                    }
                }
                else
                {
                    string effectiveTitleId = !string.IsNullOrWhiteSpace(rec.TitleId)
                        ? rec.TitleId
                        : $"store:{rec.StoreProductId}";

                    var newGame = new CachedGame
                    {
                        TitleId = effectiveTitleId,
                        Pfn = rec.Pfn,
                        StoreProductId = rec.StoreProductId,
                        NameEn = rec.NameEn,
                        NameZh = rec.NameZh,
                        DisplayImage = rec.DisplayImage,
                        Devices = rec.Devices.Count > 0 ? rec.Devices : new List<string> { "XboxOne" },
                        IsOwned = true,
                        IsPlayAnywhere = rec.IsPlayAnywhere,
                        IsGamesWithGold = rec.IsGamesWithGold,
                        AcquiredDateUtc = rec.AcquiredDateUtc,
                        OwnedByAccounts = new List<string>(rec.OwnedByAccounts),
                        TotalGamerscore = rec.TotalGamerscore,
                        TotalAchievements = rec.TotalAchievements
                    };

                    _doc.Games.Add(newGame);
                    byTitleId[newGame.TitleId] = newGame;
                    if (!string.IsNullOrWhiteSpace(newGame.Pfn)) byPfn[newGame.Pfn] = newGame;
                    if (!string.IsNullOrWhiteSpace(newGame.StoreProductId)) byStoreId[newGame.StoreProductId] = newGame;
                    var norm = NormalizeTitleName(newGame.NameEn);
                    if (!string.IsNullOrWhiteSpace(norm)) byName.TryAdd(norm, newGame);
                    addedUnplayed++;
                }
            }

            _doc.Games.Sort((a, b) =>
            {
                int cmp = b.LastTimePlayedUtc.CompareTo(a.LastTimePlayedUtc);
                return cmp != 0 ? cmp : b.AcquiredDateUtc.CompareTo(a.AcquiredDateUtc);
            });
            SaveUnlocked();
            return addedUnplayed;
        }
    }

    private static string NormalizeTitleName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var clean = name.Replace("™", "").Replace("®", "").Replace("©", "").Trim();
        return System.Text.RegularExpressions.Regex.Replace(clean, @"\s+", " ").ToLowerInvariant();
    }

    public void UpdatePlaytimes(Dictionary<string, int> minutesByTitleId)
    {
        if (minutesByTitleId == null || minutesByTitleId.Count == 0) return;
        lock (_lock)
        {
            bool changed = false;
            foreach (var g in _doc.Games)
            {
                if (minutesByTitleId.TryGetValue(g.TitleId, out int mins))
                {
                    if (g.MinutesPlayed != mins)
                    {
                        g.MinutesPlayed = mins;
                        changed = true;
                    }
                }
            }
            if (changed) SaveUnlocked();
        }
    }

    public CachedGame? GetGame(string titleId)
    {
        lock (_lock)
        {
            return _doc.Games.FirstOrDefault(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public List<CachedAchievement>? GetPreviewAchievements(string titleId)
    {
        lock (_lock)
        {
            return _doc.PreviewAchievements.TryGetValue(titleId, out var list) && list.Count > 0 ? list : null;
        }
    }

    public void SavePreviewAchievements(string titleId, List<CachedAchievement> achievements)
    {
        lock (_lock)
        {
            if (_doc.PreviewAchievements.TryGetValue(titleId, out var existing) && existing.Count > 0)
            {
                var oldMap = existing.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
                foreach (var fresh in achievements)
                {
                    if (!fresh.HasOfficialZh &&
                        oldMap.TryGetValue(fresh.Id, out var prev) &&
                        prev.IsMachineTranslatedZh)
                    {
                        fresh.NameZh = prev.NameZh;
                        fresh.DescriptionZh = prev.DescriptionZh;
                        fresh.LockedDescriptionZh = prev.LockedDescriptionZh;
                        fresh.IsMachineTranslatedZh = true;
                    }
                }
            }
            _doc.PreviewAchievements[titleId] = achievements;
            SaveUnlocked();
        }
    }

    public CachedGame? UpdateGameAchievements(string titleId, List<CachedAchievement> achievements)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
            if (game == null) return null;

            // Preserve any previously machine-translated Chinese (from history or preview cache)
            var oldMap = game.Achievements.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            if (_doc.PreviewAchievements.TryGetValue(titleId, out var previewList))
            {
                foreach (var p in previewList)
                {
                    oldMap.TryAdd(p.Id, p);
                }
            }
            foreach (var fresh in achievements)
            {
                if (!fresh.HasOfficialZh &&
                    oldMap.TryGetValue(fresh.Id, out var prev) &&
                    prev.IsMachineTranslatedZh)
                {
                    fresh.NameZh = prev.NameZh;
                    fresh.DescriptionZh = prev.DescriptionZh;
                    fresh.LockedDescriptionZh = prev.LockedDescriptionZh;
                    fresh.IsMachineTranslatedZh = true;
                }
            }

            game.Achievements = achievements;
            game.AchievementsSyncedUtc = DateTimeOffset.UtcNow;

            if (achievements.Count > 0)
            {
                game.TotalAchievements = achievements.Count;
                int unlocked = achievements.Count(a => a.IsUnlocked);
                int curG = achievements.Where(a => a.IsUnlocked).Sum(a => a.Gamerscore);
                int totG = achievements.Sum(a => a.Gamerscore);

                game.CurrentAchievements = unlocked;
                if (totG > 0)
                {
                    game.CurrentGamerscore = curG;
                    game.TotalGamerscore = totG;
                    game.ProgressPercentage = Math.Round((double)curG * 100.0 / totG, 1);
                }
                else
                {
                    game.ProgressPercentage = Math.Round((double)unlocked * 100.0 / achievements.Count, 1);
                }

                game.AchievementsCacheCurrentCount = game.CurrentAchievements;
                game.AchievementsCacheTotalG = game.TotalGamerscore;

                // Re-evaluate 100% completion snapshot with exact numbers
                if (game.IsCompleted100)
                {
                    if (!game.EverCompleted100)
                    {
                        game.EverCompleted100 = true;
                        game.FirstCompleted100Utc = game.LastTimePlayedUtc.Year >= 2005
                            ? game.LastTimePlayedUtc
                            : DateTimeOffset.UtcNow;
                    }
                    game.PeakCompletedGamerscore = Math.Max(game.PeakCompletedGamerscore, game.TotalGamerscore);
                    game.PeakCompletedAchievements = Math.Max(game.PeakCompletedAchievements, game.TotalAchievements);
                    game.LostCompletionAlert = false;
                    game.NewGamerscoreAddedSince100 = 0;
                    game.NewAchievementsAddedSince100 = 0;
                }
                else if (game.EverCompleted100)
                {
                    game.LostCompletionAlert = true;
                    game.NewGamerscoreAddedSince100 = Math.Max(0, game.TotalGamerscore - game.PeakCompletedGamerscore);
                    game.NewAchievementsAddedSince100 = Math.Max(0, game.TotalAchievements - game.PeakCompletedAchievements);
                }
            }

            SaveUnlocked();
            return game;
        }
    }

    public void UpdateStoreProductId(string titleId, string storeProductId, bool isPlayAnywhere)
    {
        if (string.IsNullOrWhiteSpace(titleId) || string.IsNullOrWhiteSpace(storeProductId)) return;
        lock (_lock)
        {
            var g = _doc.Games.FirstOrDefault(x => string.Equals(x.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
            if (g == null) return;
            bool changed = false;
            if (string.IsNullOrWhiteSpace(g.StoreProductId))
            {
                g.StoreProductId = storeProductId.Trim().ToUpperInvariant();
                changed = true;
            }
            if (isPlayAnywhere && !g.IsPlayAnywhere)
            {
                g.IsPlayAnywhere = true;
                changed = true;
            }
            if (changed) SaveUnlocked();
        }
    }

    public CachedGame? ToggleWatchlist(string titleId)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
            if (game == null) return null;
            game.WatchlistPinned = !game.WatchlistPinned;
            SaveUnlocked();
            return game;
        }
    }

    public CachedGame? ToggleIgnored(string titleId)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
            if (game == null) return null;
            game.IsIgnored = !game.IsIgnored;
            SaveUnlocked();
            return game;
        }
    }

    public StatsOverviewDto BuildStatsOverview()
    {
        lock (_lock)
        {
            var activeGames = _doc.Games.Where(g => !g.IsIgnored).ToList();
            var withAch = activeGames.Where(g => g.HasAchievements).ToList();
            var perfect = withAch.Where(g => g.IsCompleted100).ToList();
            var inProgress = withAch.Where(g => g.CurrentAchievements > 0 && !g.IsCompleted100).ToList();
            var started = withAch.Where(g => g.CurrentAchievements > 0).ToList();

            double avgPct = started.Count > 0
                ? Math.Round(started.Average(g => Math.Min(100.0, g.ProgressPercentage)), 1)
                : 0;

            var allUnlocked = new List<(TimelineAchievementDto Dto, DateTimeOffset? LocalTime)>();
            int cachedDetailGames = 0;
            int uncachedPlayedGames = 0;

            foreach (var g in activeGames)
            {
                if (g.Achievements.Count > 0)
                {
                    cachedDetailGames++;
                }
                else if (g.HasAchievements &&
                         g.CurrentAchievements > 0 &&
                         !g.TitleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase))
                {
                    uncachedPlayedGames++;
                }

                foreach (var a in g.Achievements)
                {
                    if (!a.IsUnlocked) continue;
                    DateTimeOffset? localTime = a.TimeUnlockedUtc.HasValue && a.TimeUnlockedUtc.Value.Year >= 2005
                        ? a.TimeUnlockedUtc.Value.ToLocalTime()
                        : null;

                    allUnlocked.Add((new TimelineAchievementDto
                    {
                        TitleId = g.TitleId,
                        GameNameEn = g.NameEn,
                        GameNameZh = g.NameZh,
                        GameCoverImage = g.DisplayImage,
                        Id = a.Id,
                        AchNameEn = a.NameEn,
                        AchNameZh = a.NameZh,
                        AchDescEn = a.DescriptionEn,
                        AchDescZh = a.DescriptionZh,
                        IconUrl = a.IconUrl,
                        Gamerscore = a.Gamerscore,
                        RarityPercentage = a.RarityPercentage,
                        TimeUnlockedUtc = a.TimeUnlockedUtc.HasValue ? a.TimeUnlockedUtc.Value.ToString("O") : ""
                    }, localTime));
                }
            }

            var recentUnlocks = allUnlocked
                .Where(x => !string.IsNullOrEmpty(x.Dto.TimeUnlockedUtc))
                .OrderByDescending(x => x.Dto.TimeUnlockedUtc, StringComparer.Ordinal)
                .Take(60)
                .Select(x => x.Dto)
                .ToList();

            var rarestUnlocks = allUnlocked
                .Where(x => x.Dto.RarityPercentage > 0)
                .OrderBy(x => x.Dto.RarityPercentage)
                .Take(15)
                .Select(x => x.Dto)
                .ToList();

            // Completed (Mythic) games timeline sorted by exact completion time desc
            var completedEntries = new List<(CompletedGameStatDto Dto, DateTimeOffset? LocalCompletedAt, CachedGame Game)>();
            foreach (var g in perfect)
            {
                DateTimeOffset? maxUnlock = null;
                foreach (var a in g.Achievements)
                {
                    if (a.IsUnlocked && a.TimeUnlockedUtc.HasValue && a.TimeUnlockedUtc.Value.Year >= 2005)
                    {
                        if (!maxUnlock.HasValue || a.TimeUnlockedUtc.Value > maxUnlock.Value)
                            maxUnlock = a.TimeUnlockedUtc.Value;
                    }
                }

                bool isExact = maxUnlock.HasValue;
                DateTimeOffset? effectiveUtc = maxUnlock
                    ?? (g.LastTimePlayedUtc.Year >= 2005 ? (DateTimeOffset?)g.LastTimePlayedUtc : null)
                    ?? (g.FirstCompleted100Utc.HasValue && g.FirstCompleted100Utc.Value.Year >= 2005 ? g.FirstCompleted100Utc : null);

                completedEntries.Add((new CompletedGameStatDto
                {
                    TitleId = g.TitleId,
                    NameEn = g.NameEn,
                    NameZh = g.NameZh,
                    DisplayImage = g.DisplayImage,
                    TotalAchievements = g.TotalAchievements > 0 ? g.TotalAchievements : g.CurrentAchievements,
                    TotalGamerscore = g.TotalGamerscore > 0 ? g.TotalGamerscore : g.CurrentGamerscore,
                    MinutesPlayed = g.MinutesPlayed,
                    CompletedAtUtc = effectiveUtc.HasValue ? effectiveUtc.Value.ToString("O") : "",
                    IsExactTimestamp = isExact,
                    IsMythic = true
                }, effectiveUtc?.ToLocalTime(), g));
            }

            var completedTimeline = completedEntries
                .OrderByDescending(x => x.LocalCompletedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(x => x.Dto.TotalGamerscore)
                .Select(x => x.Dto)
                .ToList();

            // All-time Top 15 most played games
            var topPlayedAllTime = activeGames
                .Where(g => (g.MinutesPlayed ?? 0) > 0)
                .OrderByDescending(g => g.MinutesPlayed ?? 0)
                .Take(15)
                .Select(g => new TopPlayedGameDto
                {
                    TitleId = g.TitleId,
                    NameEn = g.NameEn,
                    NameZh = g.NameZh,
                    DisplayImage = g.DisplayImage,
                    MinutesPlayed = g.MinutesPlayed ?? 0,
                    CurrentGamerscore = g.CurrentGamerscore,
                    TotalGamerscore = g.TotalGamerscore,
                    ProgressPercentage = g.ProgressPercentage,
                    IsCompleted100 = g.IsCompleted100
                })
                .ToList();

            // 12-month trend
            var now = DateTimeOffset.Now;
            var monthCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var orderedMonths = new List<string>(12);
            for (int m = 11; m >= 0; m--)
            {
                var key = now.AddMonths(-m).ToString("yyyy-MM");
                orderedMonths.Add(key);
                monthCounts[key] = 0;
            }

            foreach (var x in allUnlocked)
            {
                if (x.LocalTime.HasValue)
                {
                    var key = x.LocalTime.Value.ToString("yyyy-MM");
                    if (monthCounts.ContainsKey(key))
                        monthCounts[key]++;
                }
            }

            var monthly = orderedMonths.Select(k => new MonthlyActivityDto
            {
                MonthKey = k,
                Count = monthCounts[k]
            }).ToList();

            // Build per-year recaps (My Year on Xbox style, without YoY delta)
            var yearsSet = new HashSet<int>();
            int maxValidYear = now.Year + 1;
            foreach (var x in allUnlocked)
            {
                if (x.LocalTime.HasValue && x.LocalTime.Value.Year >= 2005 && x.LocalTime.Value.Year <= maxValidYear)
                    yearsSet.Add(x.LocalTime.Value.Year);
            }
            foreach (var c in completedEntries)
            {
                if (c.LocalCompletedAt.HasValue && c.LocalCompletedAt.Value.Year >= 2005 && c.LocalCompletedAt.Value.Year <= maxValidYear)
                    yearsSet.Add(c.LocalCompletedAt.Value.Year);
            }
            foreach (var g in started)
            {
                if (g.LastTimePlayedUtc.Year >= 2005 && g.LastTimePlayedUtc.Year <= maxValidYear)
                    yearsSet.Add(g.LastTimePlayedUtc.ToLocalTime().Year);
            }

            var gameById = activeGames.ToDictionary(g => g.TitleId, StringComparer.OrdinalIgnoreCase);
            var completedYearByTitleId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in completedEntries)
            {
                if (c.LocalCompletedAt.HasValue)
                    completedYearByTitleId[c.Dto.TitleId] = c.LocalCompletedAt.Value.Year;
            }

            var yearlyRecaps = new List<YearlyRecapDto>();
            foreach (int year in yearsSet.OrderByDescending(y => y))
            {
                var yearUnlocks = allUnlocked
                    .Where(x => x.LocalTime.HasValue && x.LocalTime.Value.Year == year)
                    .ToList();

                var yearMonths = new int[12];
                var unlockDays = new SortedSet<DateOnly>();
                var gsByTitle = new Dictionary<string, (int Gs, int Ach)>(StringComparer.OrdinalIgnoreCase);

                foreach (var u in yearUnlocks)
                {
                    var lt = u.LocalTime!.Value;
                    yearMonths[lt.Month - 1]++;
                    unlockDays.Add(DateOnly.FromDateTime(lt.Date));
                    if (!gsByTitle.TryGetValue(u.Dto.TitleId, out var cur))
                        cur = (0, 0);
                    gsByTitle[u.Dto.TitleId] = (cur.Gs + u.Dto.Gamerscore, cur.Ach + 1);
                }

                // Include uncached played games whose last-played falls in this year so totals aren't undercounted
                int uncachedYearGs = 0;
                int uncachedYearAch = 0;
                foreach (var g in started)
                {
                    if (g.Achievements.Count > 0) continue;
                    int effYear = completedYearByTitleId.TryGetValue(g.TitleId, out var cy)
                        ? cy
                        : (g.LastTimePlayedUtc.Year >= 2005 ? g.LastTimePlayedUtc.ToLocalTime().Year : 0);
                    if (effYear == year)
                    {
                        uncachedYearGs += g.CurrentGamerscore;
                        uncachedYearAch += g.CurrentAchievements;
                        if (!gsByTitle.ContainsKey(g.TitleId))
                            gsByTitle[g.TitleId] = (g.CurrentGamerscore, g.CurrentAchievements);
                    }
                }

                // Longest consecutive unlock streak (days)
                int longestStreak = 0;
                int curStreak = 0;
                DateOnly? prevDay = null;
                foreach (var day in unlockDays)
                {
                    if (prevDay.HasValue && day.DayNumber == prevDay.Value.DayNumber + 1)
                        curStreak++;
                    else
                        curStreak = 1;
                    if (curStreak > longestStreak) longestStreak = curStreak;
                    prevDay = day;
                }

                int busiestMonth = 0;
                int busiestMonthCount = 0;
                for (int i = 0; i < 12; i++)
                {
                    if (yearMonths[i] > busiestMonthCount)
                    {
                        busiestMonthCount = yearMonths[i];
                        busiestMonth = i + 1;
                    }
                }

                var yearRarest = yearUnlocks
                    .Where(u => u.Dto.RarityPercentage > 0)
                    .OrderBy(u => u.Dto.RarityPercentage)
                    .Select(u => u.Dto)
                    .FirstOrDefault()
                    ?? yearUnlocks.OrderBy(u => u.Dto.RarityPercentage).Select(u => u.Dto).FirstOrDefault();

                var yearCompletedGames = completedEntries
                    .Where(c => c.LocalCompletedAt.HasValue && c.LocalCompletedAt.Value.Year == year)
                    .OrderByDescending(c => c.LocalCompletedAt!.Value)
                    .Select(c => c.Dto)
                    .ToList();

                // Active games in this year
                var activeYearTitleIds = new HashSet<string>(gsByTitle.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var c in yearCompletedGames) activeYearTitleIds.Add(c.TitleId);
                foreach (var g in activeGames)
                {
                    if ((g.CurrentAchievements > 0 || (g.MinutesPlayed ?? 0) > 0) &&
                        g.LastTimePlayedUtc.Year >= 2005 &&
                        g.LastTimePlayedUtc.ToLocalTime().Year == year)
                    {
                        activeYearTitleIds.Add(g.TitleId);
                    }
                }

                // Attribute each game's playtime primarily to its completion year or last-played year
                var attributedGames = activeGames
                    .Where(g =>
                    {
                        if ((g.MinutesPlayed ?? 0) <= 0) return false;
                        int attrYear = completedYearByTitleId.TryGetValue(g.TitleId, out var cy)
                            ? cy
                            : (g.LastTimePlayedUtc.Year >= 2005 ? g.LastTimePlayedUtc.ToLocalTime().Year : 0);
                        return attrYear == year;
                    })
                    .ToList();

                long estMins = attributedGames.Sum(g => (long)(g.MinutesPlayed ?? 0));
                var topPlayedYear = attributedGames
                    .OrderByDescending(g => g.MinutesPlayed ?? 0)
                    .Take(5)
                    .Select(g => new TopPlayedGameDto
                    {
                        TitleId = g.TitleId,
                        NameEn = g.NameEn,
                        NameZh = g.NameZh,
                        DisplayImage = g.DisplayImage,
                        MinutesPlayed = g.MinutesPlayed ?? 0,
                        CurrentGamerscore = g.CurrentGamerscore,
                        TotalGamerscore = g.TotalGamerscore,
                        ProgressPercentage = g.ProgressPercentage,
                        IsCompleted100 = g.IsCompleted100
                    })
                    .ToList();

                YearlyTopGameDto? topGsGame = null;
                if (gsByTitle.Count > 0)
                {
                    var best = gsByTitle.OrderByDescending(kv => kv.Value.Gs).ThenByDescending(kv => kv.Value.Ach).First();
                    if (gameById.TryGetValue(best.Key, out var bg))
                    {
                        topGsGame = new YearlyTopGameDto
                        {
                            TitleId = bg.TitleId,
                            NameEn = bg.NameEn,
                            NameZh = bg.NameZh,
                            DisplayImage = bg.DisplayImage,
                            GamerscoreEarnedInYear = best.Value.Gs,
                            AchievementsInYear = best.Value.Ach,
                            IsCompleted100 = bg.IsCompleted100
                        };
                    }
                }

                yearlyRecaps.Add(new YearlyRecapDto
                {
                    Year = year,
                    GamerscoreEarned = yearUnlocks.Sum(u => u.Dto.Gamerscore) + uncachedYearGs,
                    AchievementsUnlocked = yearUnlocks.Count + uncachedYearAch,
                    MythicsCompleted = yearCompletedGames.Count,
                    GamesPlayedCount = activeYearTitleIds.Count,
                    EstimatedMinutesPlayed = estMins,
                    MonthlyCounts = yearMonths.ToList(),
                    BusiestMonth = busiestMonth,
                    BusiestMonthCount = busiestMonthCount,
                    LongestStreakDays = longestStreak,
                    RarestUnlock = yearRarest,
                    TopGamerscoreGame = topGsGame,
                    TopPlayedGames = topPlayedYear,
                    CompletedGames = yearCompletedGames
                });
            }

            // Next official Xbox Mythic milestone tier
            int[] mythicTiers = { 1, 5, 10, 25, 50, 100, 150, 200, 250, 300, 400, 500, 750, 1000, 1500, 2000 };
            int nextMilestone = mythicTiers.FirstOrDefault(t => t > perfect.Count);
            if (nextMilestone == 0) nextMilestone = ((perfect.Count / 500) + 1) * 500;

            return new StatsOverviewDto
            {
                TotalGames = activeGames.Count,
                GamesWithAchievements = withAch.Count,
                PerfectGames = perfect.Count,
                NextMythicMilestone = nextMilestone,
                UncachedPlayedGamesCount = uncachedPlayedGames,
                InProgressGames = inProgress.Count,
                IgnoredGames = _doc.Games.Count(g => g.IsIgnored),
                TotalGamerscore = withAch.Sum(g => g.CurrentGamerscore),
                TotalPossibleGamerscore = withAch.Sum(g => g.TotalGamerscore),
                TotalUnlockedAchievements = withAch.Sum(g => g.CurrentAchievements),
                TotalMinutesPlayed = activeGames.Sum(g => (long)(g.MinutesPlayed ?? 0)),
                AvgCompletionRate = avgPct,
                CachedDetailGamesCount = cachedDetailGames,
                RecentUnlocks = recentUnlocks,
                RarestUnlocks = rarestUnlocks,
                MonthlyActivity = monthly,
                CompletedTimeline = completedTimeline,
                TopPlayedAllTime = topPlayedAllTime,
                YearlyRecaps = yearlyRecaps
            };
        }
    }

    public string ExportLibraryReport(string format)
    {
        lock (_lock)
        {
            var active = _doc.Games
                .Where(g => !g.IsIgnored && g.HasAchievements)
                .OrderByDescending(g => g.IsCompleted100)
                .ThenByDescending(g => g.ProgressPercentage)
                .ThenByDescending(g => g.CurrentGamerscore)
                .ToList();

            var sb = new System.Text.StringBuilder();
            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("TitleId,NameEn,NameZh,UnlockedAch,TotalAch,CurrentG,TotalG,CompletionPct,MinutesPlayed,Perfect100,LastPlayedUtc");
                foreach (var g in active)
                {
                    sb.Append(CsvEscape(g.TitleId)).Append(',')
                      .Append(CsvEscape(g.NameEn)).Append(',')
                      .Append(CsvEscape(g.NameZh)).Append(',')
                      .Append(g.CurrentAchievements).Append(',')
                      .Append(g.TotalAchievements).Append(',')
                      .Append(g.CurrentGamerscore).Append(',')
                      .Append(g.TotalGamerscore).Append(',')
                      .Append(g.ProgressPercentage.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                      .Append(g.MinutesPlayed ?? 0).Append(',')
                      .Append(g.IsCompleted100 ? "true" : "false").Append(',')
                      .Append(g.LastTimePlayedUtc == DateTimeOffset.MinValue ? "" : g.LastTimePlayedUtc.ToString("O"))
                      .AppendLine();
                }
            }
            else
            {
                var profileName = _doc.Profile?.ModernGamertag ?? _doc.Profile?.Gamertag ?? _doc.AccountXuid;
                int perfectCount = active.Count(g => g.IsCompleted100);
                int totalG = active.Sum(g => g.CurrentGamerscore);
                int totalUnlocked = active.Sum(g => g.CurrentAchievements);

                sb.AppendLine($"# Xbox Achievement Hunter Report — {profileName}");
                sb.AppendLine();
                sb.AppendLine($"- **Generated**: {DateTimeOffset.Now:yyyy-MM-dd HH:mm}");
                sb.AppendLine($"- **Perfect Games (100%)**: {perfectCount}");
                sb.AppendLine($"- **Total Gamerscore**: {totalG:N0} G");
                sb.AppendLine($"- **Total Unlocked Achievements**: {totalUnlocked:N0}");
                sb.AppendLine($"- **Tracked Games with Achievements**: {active.Count}");
                sb.AppendLine();
                sb.AppendLine("## ✦ 100% Mythic Games");
                sb.AppendLine();
                sb.AppendLine("| Game | TitleID | Gamerscore | Achievements | Playtime (hrs) |");
                sb.AppendLine("| --- | ---: | ---: | ---: | ---: |");
                foreach (var g in active.Where(g => g.IsCompleted100))
                {
                    string title = !string.IsNullOrWhiteSpace(g.NameZh) && g.NameZh != g.NameEn
                        ? $"{g.NameZh} ({g.NameEn})"
                        : (g.NameEn ?? g.TitleId);
                    string hrs = g.MinutesPlayed.HasValue ? (g.MinutesPlayed.Value / 60.0).ToString("0.1") : "-";
                    string ach = g.TotalAchievements > 0 ? $"{g.CurrentAchievements}/{g.TotalAchievements}" : $"{g.CurrentAchievements}";
                    sb.AppendLine($"| {title.Replace("|", "\\|")} | {g.TitleId} | {g.CurrentGamerscore}/{g.TotalGamerscore} G | {ach} | {hrs} |");
                }
            }

            return sb.ToString();
        }
    }

    private static string CsvEscape(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        if (val.Contains(',') || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
            return "\"" + val.Replace("\"", "\"\"") + "\"";
        return val;
    }

    public CachedGame? MarkAsPreviouslyCompleted(string titleId)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
            if (game == null) return null;
            game.EverCompleted100 = true;
            if (game.PeakCompletedGamerscore == 0)
                game.PeakCompletedGamerscore = game.CurrentGamerscore;
            if (game.PeakCompletedAchievements == 0)
                game.PeakCompletedAchievements = game.CurrentAchievements;
            if (!game.IsCompleted100)
            {
                game.LostCompletionAlert = true;
                game.NewGamerscoreAddedSince100 = Math.Max(0, game.TotalGamerscore - game.PeakCompletedGamerscore);
                if (game.TotalAchievements > 0)
                    game.NewAchievementsAddedSince100 = Math.Max(0, game.TotalAchievements - game.PeakCompletedAchievements);
            }
            SaveUnlocked();
            return game;
        }
    }

    public void SaveCurrent()
    {
        lock (_lock)
        {
            SaveUnlocked();
        }
    }

    public void RenameStoreAccountLabel(string oldLabel, string newLabel)
    {
        if (string.IsNullOrWhiteSpace(oldLabel) || string.IsNullOrWhiteSpace(newLabel)) return;
        lock (_lock)
        {
            bool changed = false;
            foreach (var g in _doc.Games)
            {
                if (g.OwnedByAccounts == null || g.OwnedByAccounts.Count == 0) continue;
                for (int i = 0; i < g.OwnedByAccounts.Count; i++)
                {
                    if (string.Equals(g.OwnedByAccounts[i], oldLabel, StringComparison.OrdinalIgnoreCase))
                    {
                        g.OwnedByAccounts[i] = newLabel;
                        changed = true;
                    }
                }
                if (changed)
                {
                    g.OwnedByAccounts = g.OwnedByAccounts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
            }
            if (changed) SaveUnlocked();
        }
    }

    public int RemoveStoreAccountLabel(string removedLabel, bool removeExclusiveUnplayed)
    {
        if (string.IsNullOrWhiteSpace(removedLabel)) return 0;
        lock (_lock)
        {
            bool changed = false;
            foreach (var g in _doc.Games)
            {
                if (g.OwnedByAccounts == null || g.OwnedByAccounts.Count == 0) continue;
                int c = g.OwnedByAccounts.RemoveAll(l => string.Equals(l, removedLabel, StringComparison.OrdinalIgnoreCase));
                if (c > 0) changed = true;
            }

            int removedGames = 0;
            if (removeExclusiveUnplayed)
            {
                var toRemove = _doc.Games
                    .Where(g => g.IsUnplayedOwned && (g.OwnedByAccounts == null || g.OwnedByAccounts.Count == 0))
                    .ToList();
                foreach (var g in toRemove)
                {
                    if (!string.IsNullOrWhiteSpace(g.StoreProductId))
                        _doc.ProcessedStoreProductIds.Remove(g.StoreProductId);
                }
                removedGames = _doc.Games.RemoveAll(g =>
                    g.IsUnplayedOwned &&
                    (g.OwnedByAccounts == null || g.OwnedByAccounts.Count == 0));
                if (removedGames > 0) changed = true;
            }

            if (changed) SaveUnlocked();
            return removedGames;
        }
    }

    public void ClearCurrentCache()
    {
        lock (_lock)
        {
            _doc = new LocalCacheDocument { AccountXuid = _doc.AccountXuid };
            if (File.Exists(_currentPath))
            {
                File.Delete(_currentPath);
            }
        }
    }

    public List<GameSummaryDto> GetGameSummaries()
    {
        lock (_lock)
        {
            return _doc.Games.Select(ToSummaryDto).ToList();
        }
    }

    public static GameSummaryDto ToSummaryDto(CachedGame g) => new()
    {
        TitleId = g.TitleId,
        Pfn = g.Pfn,
        StoreProductId = g.StoreProductId,
        NameEn = g.NameEn,
        NameZh = g.NameZh,
        DisplayImage = g.DisplayImage,
        Devices = g.Devices,
        IsXbox360 = g.IsXbox360,
        LastTimePlayedUtc = g.LastTimePlayedUtc == DateTimeOffset.MinValue ? "" : g.LastTimePlayedUtc.ToString("O"),
        CurrentAchievements = g.CurrentAchievements,
        TotalAchievements = g.TotalAchievements,
        CurrentGamerscore = g.CurrentGamerscore,
        TotalGamerscore = g.TotalGamerscore,
        ProgressPercentage = g.ProgressPercentage,
        MinutesPlayed = g.MinutesPlayed,
        HasAchievements = g.HasAchievements,
        IsCompleted100 = g.IsCompleted100,
        EverCompleted100 = g.EverCompleted100,
        LostCompletionAlert = g.LostCompletionAlert,
        SuspectedNewDlc = g.SuspectedNewDlc,
        WatchlistPinned = g.WatchlistPinned,
        IsIgnored = g.IsIgnored,
        IsOwned = g.IsOwned,
        IsUnplayedOwned = g.IsUnplayedOwned,
        IsGamesWithGold = g.IsGamesWithGold,
        IsPlayAnywhere = g.IsPlayAnywhere,
        AcquiredDateUtc = g.AcquiredDateUtc == DateTimeOffset.MinValue ? "" : g.AcquiredDateUtc.ToString("O"),
        OwnedByAccounts = g.OwnedByAccounts?.ToList() ?? new List<string>(),
        NewGamerscoreAddedSince100 = g.NewGamerscoreAddedSince100,
        NewAchievementsAddedSince100 = g.NewAchievementsAddedSince100,
        HasCachedDetails = g.Achievements.Count > 0,
        AchievementsSyncedUtc = g.AchievementsSyncedUtc == DateTimeOffset.MinValue ? "" : g.AchievementsSyncedUtc.ToString("O")
    };

    private void SaveUnlocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_doc, JsonOptions);
            var tmp = _currentPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _currentPath, overwrite: true);
        }
        catch
        {
            // Ignore transient IO failures during background saves
        }
    }

    private static string SanitizeFilePart(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(s.Where(c => !invalid.Contains(c)).ToArray());
    }
}

public sealed class SyncMergeResult
{
    public int TotalGames { get; set; }
    public int UpdatedGames { get; set; }
    public List<string> NewlyLostCompletionTitles { get; set; } = new();
}
