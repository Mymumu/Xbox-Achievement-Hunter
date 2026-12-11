using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

public sealed class AppController
{
    private readonly XboxAuthService _auth;
    private readonly XboxApiService _api;
    private readonly LocalCacheService _cache;
    private readonly LocalXboxGamesService _localGames;
    private readonly TranslatorConfigService _translatorConfig;
    private readonly Func<string, Task<(bool Success, string? Code, string? Error)>> _showLoginDialog;
    private readonly Func<string, string, string?, Action, Action> _openStoreAuthWindow;
    private readonly Action<string, object?> _emitEvent;
    private readonly string _appDataDir;

    private CancellationTokenSource? _hydrationCts;
    private CancellationTokenSource? _storeAuthCts;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private bool _needsStoreAuthForOwned;

    private static string CurrentAppVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.11.2";
        }
    }

    public AppController(
        string appDataDir,
        string uiAssetsDir,
        Func<string, Task<(bool Success, string? Code, string? Error)>> showLoginDialog,
        Func<string, string, string?, Action, Action> openStoreAuthWindow,
        Action<string, object?> emitEvent)
    {
        _appDataDir = appDataDir;
        _auth = new XboxAuthService(appDataDir);
        _api = new XboxApiService();
        _cache = new LocalCacheService(appDataDir);
        _localGames = new LocalXboxGamesService(uiAssetsDir);
        _translatorConfig = new TranslatorConfigService(appDataDir);
        _showLoginDialog = showLoginDialog;
        _openStoreAuthWindow = openStoreAuthWindow;
        _emitEvent = emitEvent;
    }

    public async Task<object?> HandleRequestAsync(string action, JsonElement? payload)
    {
        return action switch
        {
            "bootstrap" => await BootstrapAsync(),
            "login" => await InteractiveLoginAsync(forceSelectAccount: GetBoolArg(payload, "forceSelectAccount", false)),
            "loginManualToken" => await ManualTokenLoginAsync(GetStringArg(payload, "token")),
            "authorizeStoreCollections" => await AuthorizeStoreCollectionsAsync(GetStringArg(payload, "label")),
            "renameStoreAccount" => RenameStoreAccount(GetStringArg(payload, "id"), GetStringArg(payload, "label")),
            "setStoreAccountSyncMode" => SetStoreAccountSyncMode(GetStringArg(payload, "id"), GetBoolArg(payload, "manualSyncOnly", true)),
            "syncSingleStoreAccount" => await SyncSingleStoreAccountAsync(GetStringArg(payload, "id")),
            "removeStoreAccount" => RemoveStoreAccount(GetStringArg(payload, "id"), GetBoolArg(payload, "removeExclusiveUnplayed", true)),
            "cancelStoreAuth" => CancelStoreAuth(),
            "logout" => Logout(),
            "syncLibrary" => await SyncLibraryAsync(hydrateRecent: GetBoolArg(payload, "hydrateRecent", true)),
            "getGameAchievements" => await GetGameAchievementsAsync(
                GetStringArg(payload, "titleId"),
                forceRefresh: GetBoolArg(payload, "forceRefresh", false)),
            "translateGameAchievements" => await TranslateGameAchievementsAsync(GetStringArg(payload, "titleId")),
            "toggleWatchlist" => ToggleWatchlist(GetStringArg(payload, "titleId")),
            "toggleIgnore" => ToggleIgnore(GetStringArg(payload, "titleId")),
            "markPreviouslyCompleted" => MarkPreviouslyCompleted(GetStringArg(payload, "titleId")),
            "getStatsOverview" => _cache.BuildStatsOverview(),
            "hydrateMissingStatsGames" => await HydrateMissingStatsGamesAsync(),
            "saveRecapImage" => SaveRecapImage(GetStringArg(payload, "fileName"), GetStringArg(payload, "dataUrl")),
            "exportReport" => ExportReport(GetStringArg(payload, "format")),
            "getTranslatorConfig" => _translatorConfig.GetPublicDto(),
            "saveTranslatorConfig" => _translatorConfig.SaveConfig(
                GetStringArg(payload, "provider"),
                GetStringArg(payload, "apiKey"),
                GetBoolArg(payload, "clearApiKey", false),
                GetStringArg(payload, "baseUrl"),
                GetStringArg(payload, "model"),
                GetStringArg(payload, "targetLang")),
            "hydrateRecentGames" => await HydrateRecentGamesAsync(GetIntArg(payload, "count", 10)),
            "scanLocalGames" => await Task.Run(() => _localGames.ScanInstalledGames()),
            "launchLocalGame" => LaunchLocalGame(GetStringArg(payload, "aumid"), GetStringArg(payload, "fallbackExe")),
            "uninstallLocalGame" => await UninstallLocalGameAsync(GetStringArg(payload, "packageFullName")),
            "openInstallFolder" => OpenInstallFolder(GetStringArg(payload, "installPath")),
            "getInstallTargets" => await GetInstallTargetsAsync(
                GetStringArg(payload, "titleId"),
                GetStringArg(payload, "storeProductId"),
                GetStringArg(payload, "pfn")),
            "remoteInstallToConsole" => await RemoteInstallToConsoleAsync(
                GetStringArg(payload, "deviceId"),
                GetStringArg(payload, "storeProductId"),
                GetStringArg(payload, "storageDeviceId")),
            "openPcStoreInstall" => OpenPcStoreInstall(
                GetStringArg(payload, "storeProductId"),
                GetStringArg(payload, "mode")),
            "openUrl" => OpenExternalUrl(GetStringArg(payload, "url")),
            "openCacheFolder" => OpenCacheFolder(),
            "clearCache" => ClearCache(),
            _ => throw new InvalidOperationException($"未知操作: {action}")
        };
    }

    private async Task<AppBootstrapDto> BootstrapAsync()
    {
        var installedTask = Task.Run(() => _localGames.ScanInstalledGames());
        var session = _auth.CurrentSession;
        if (session == null)
        {
            return new AppBootstrapDto
            {
                AppVersion = CurrentAppVersion,
                IsLoggedIn = false,
                CachePath = _appDataDir,
                InstalledGames = await installedTask
            };
        }

        // Load local cache IMMEDIATELY so UI paints instantaneously (<100ms!)
        var doc = _cache.LoadForAccount(session.Xuid);
        string? authError = null;
        bool loggedIn = _auth.HasSession;

        // If token is expiring or missing XAuth, refresh silently now
        if (!loggedIn || (!session.IsManualToken && session.XAuthExpiresUtc <= DateTimeOffset.UtcNow.AddMinutes(10)))
        {
            try
            {
                var refreshed = await _auth.TrySilentRefreshAsync(forceRefresh: true);
                loggedIn = refreshed != null;
                if (refreshed != null && refreshed.Xuid != doc.AccountXuid)
                {
                    doc = _cache.LoadForAccount(refreshed.Xuid);
                }
            }
            catch (Exception ex)
            {
                authError = ex.Message;
                // Keep showing cached data even if offline!
            }
        }

        // One-time cache migration (v1 -> v2): remove non-game DLC/Consumable/App items from cached owned unplayed list
        var dlcMigrationIds = _cache.GetStoreProductIdsForDlcMigration();
        if (dlcMigrationIds.Count > 0)
        {
            try
            {
                var kinds = await _api.FetchStoreProductKindsAsync(dlcMigrationIds);
                if (kinds.Count > 0)
                {
                    _cache.ApplyStoreDlcMigration(kinds);
                }
            }
            catch { }
        }

        var profile = doc.Profile ?? new UserProfileCache
        {
            Xuid = session.Xuid,
            Gamertag = session.Gamertag,
            ModernGamertag = session.Gamertag
        };

        var summaries = _cache.GetGameSummaries();
        return new AppBootstrapDto
        {
            AppVersion = CurrentAppVersion,
            IsLoggedIn = loggedIn,
            HasStoreCollectionsAuth = _auth.HasStoreCollectionsAuth,
            NeedsStoreAuthForOwned = _needsStoreAuthForOwned || (!_auth.HasStoreCollectionsAuth && !summaries.Any(g => g.IsOwned)),
            StoreAccounts = _auth.GetStoreAccountDtos(),
            AuthError = authError,
            Profile = profile,
            LastSyncUtc = doc.LastFullLibrarySyncUtc == DateTimeOffset.MinValue ? "" : doc.LastFullLibrarySyncUtc.ToString("O"),
            CachePath = _cache.CurrentCachePath,
            OwnedUnplayedCount = summaries.Count(g => !g.IsIgnored && g.IsUnplayedOwned),
            Games = summaries,
            InstalledGames = await installedTask
        };
    }

    private async Task<AppBootstrapDto> InteractiveLoginAsync(bool forceSelectAccount = false)
    {
        var authorizeUrl = _auth.BuildAuthorizeUrl(forceSelectAccount);
        var (success, code, error) = await _showLoginDialog(authorizeUrl);
        if (!success || string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "已取消登录。" : error);
        }

        var session = await _auth.CompleteOAuthCodeLoginAsync(code);
        var doc = _cache.LoadForAccount(session.Xuid);

        // Immediately sync profile + game library after fresh login!
        return await SyncLibraryAsync(hydrateRecent: true);
    }

    private async Task<AppBootstrapDto> ManualTokenLoginAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("请粘贴 XBL3.0 Token。");

        var session = await _auth.SetManualXAuthTokenAsync(token, _api);
        _cache.LoadForAccount(session.Xuid);
        return await SyncLibraryAsync(hydrateRecent: true);
    }

    private async Task<AppBootstrapDto> AuthorizeStoreCollectionsAsync(string? customLabel = null)
    {
        await EnsureValidSessionAsync();
        _storeAuthCts?.Cancel();
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        _storeAuthCts = cts;
        var ct = cts.Token;

        var code = await _auth.StartStoreDeviceCodeAsync(ct);
        _emitEvent("storeAuthCode", new
        {
            userCode = code.UserCode,
            linkWithCode = code.LinkWithCode,
            label = customLabel ?? ""
        });

        Action? closeWindow = null;
        StoreAccountDto addedAccount;
        try
        {
            // Open isolated InPrivate WebView2 window inside the app (never touches OS primary SSO or default browser!)
            closeWindow = _openStoreAuthWindow(
                code.LinkWithCode,
                code.UserCode,
                customLabel,
                () => { try { cts.Cancel(); } catch { } });

            addedAccount = await _auth.CompleteStoreDeviceCodeAsync(code, customLabel, ct);
            closeWindow?.Invoke();
            closeWindow = null;
            _needsStoreAuthForOwned = false;
        }
        catch (OperationCanceledException)
        {
            closeWindow?.Invoke();
            throw new InvalidOperationException("已取消微软商店账号授权。");
        }
        catch
        {
            closeWindow?.Invoke();
            throw;
        }

        // Sync ONLY the newly authorized account right now (respecting ManualSyncOnly on any other alt accounts!)
        await SyncSingleStoreAccountAsync(addedAccount.Id);
        return await BootstrapAsync();
    }

    private object CancelStoreAuth()
    {
        try { _storeAuthCts?.Cancel(); } catch { }
        return new { ok = true };
    }

    private object RenameStoreAccount(string id, string label)
    {
        var (ok, oldLabel, newLabel) = _auth.RenameStoreAccount(id, label);
        if (!ok) throw new InvalidOperationException("找不到该微软商店账号记录。");
        if (!string.Equals(oldLabel, newLabel, StringComparison.OrdinalIgnoreCase))
        {
            _cache.RenameStoreAccountLabel(oldLabel, newLabel);
        }
        return new
        {
            storeAccounts = _auth.GetStoreAccountDtos(),
            games = _cache.GetGameSummaries()
        };
    }

    private object SetStoreAccountSyncMode(string id, bool manualSyncOnly)
    {
        if (!_auth.SetStoreAccountManualSyncOnly(id, manualSyncOnly))
            throw new InvalidOperationException("找不到该微软商店账号记录。");

        return new
        {
            storeAccounts = _auth.GetStoreAccountDtos()
        };
    }

    private async Task<object> SyncSingleStoreAccountAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("缺少商店账号 ID。");

        await _syncGate.WaitAsync();
        try
        {
            var session = await EnsureValidSessionAsync();
            _cache.LoadForAccount(session.Xuid);

            _emitEvent("syncProgress", new { stage = "owned", message = "正在单独同步指定微软商店账号库存..." });
            var storeTokens = await _auth.GetAllStoreMarketplaceTokensAsync(
                forceRefresh: true,
                includeManualOnly: true,
                onlyAccountId: id);

            if (storeTokens.Count == 0)
                throw new InvalidOperationException("无法获取该商店账号的授权令牌，请尝试重新添加授权。");

            var knownIds = _cache.GetKnownStoreProductIds();
            var batch = await _api.GetOwnedStoreGamesMultiAccountAsync(
                storeTokens,
                session.XAuthToken,
                session.Xuid,
                knownIds,
                msg => _emitEvent("syncProgress", new { stage = "owned", message = msg }));

            if (batch.AccountOwnedCounts.Count > 0)
            {
                _auth.UpdateStoreAccountSyncStats(batch.AccountOwnedCounts);
            }

            if (batch.TotalCollectionGameItems > 0)
            {
                var fallbackLabel = storeTokens.FirstOrDefault()?.Label;
                _cache.MergeOwnedStoreGames(batch.Records, batch.ProcessedProductIds, batch.OwnershipByProductId, fallbackLabel);
                _needsStoreAuthForOwned = false;
            }

            var summaries = _cache.GetGameSummaries();
            return new
            {
                syncedItems = batch.TotalCollectionGameItems,
                newGamesAdded = batch.Records.Count,
                storeAccounts = _auth.GetStoreAccountDtos(),
                games = summaries
            };
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private object RemoveStoreAccount(string id, bool removeExclusiveUnplayed)
    {
        var (ok, removedLabel) = _auth.RemoveStoreAccount(id);
        if (!ok) throw new InvalidOperationException("找不到该微软商店账号记录。");
        int removedGames = _cache.RemoveStoreAccountLabel(removedLabel, removeExclusiveUnplayed);
        return new
        {
            removedLabel,
            removedGames,
            hasStoreCollectionsAuth = _auth.HasStoreCollectionsAuth,
            storeAccounts = _auth.GetStoreAccountDtos(),
            games = _cache.GetGameSummaries()
        };
    }

    private object Logout()
    {
        _hydrationCts?.Cancel();
        _storeAuthCts?.Cancel();
        _needsStoreAuthForOwned = false;
        _auth.Logout();
        return new { ok = true };
    }

    private async Task<AppBootstrapDto> SyncLibraryAsync(bool hydrateRecent)
    {
        await _syncGate.WaitAsync();
        try
        {
            return await SyncLibraryCoreAsync(hydrateRecent);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<AppBootstrapDto> SyncLibraryCoreAsync(bool hydrateRecent)
    {
        var session = await EnsureValidSessionAsync();
        _cache.LoadForAccount(session.Xuid);

        _emitEvent("syncProgress", new { stage = "profile", message = "正在读取 Xbox 账号档案与全部游戏进度..." });

        // Fetch profile and bilingual title history in parallel!
        var profileTask = ExecuteWithAuthRetryAsync(s => _api.GetUserProfileAsync(s.XAuthToken, s.Xuid));
        var titlesTask = ExecuteWithAuthRetryAsync(s => _api.GetTitleHistoryBilingualAsync(s.XAuthToken, s.Xuid));

        await Task.WhenAll(profileTask, titlesTask);

        var profile = profileTask.Result;
        var titles = titlesTask.Result;

        _cache.UpdateProfile(profile);
        var merge = _cache.MergeTitleHistory(titles);

        // Sync owned Microsoft Store games across auto-sync Store accounts (skips ManualSyncOnly alt accounts!)
        try
        {
            _emitEvent("syncProgress", new { stage = "owned", message = "正在读取微软商店已拥有库存..." });
            var storeTokens = await _auth.GetAllStoreMarketplaceTokensAsync(forceRefresh: false, includeManualOnly: false);
            if (storeTokens.Count > 0)
            {
                var knownIds = _cache.GetKnownStoreProductIds();
                var batch = await _api.GetOwnedStoreGamesMultiAccountAsync(
                    storeTokens,
                    session.XAuthToken,
                    session.Xuid,
                    knownIds,
                    msg => _emitEvent("syncProgress", new { stage = "owned", message = msg }));

                if (batch.AccountOwnedCounts.Count > 0)
                {
                    _auth.UpdateStoreAccountSyncStats(batch.AccountOwnedCounts);
                }

                if (batch.TotalCollectionGameItems > 0)
                {
                    var primaryStoreLabel = storeTokens.FirstOrDefault(t => t.IsPrimaryAccount)?.Label
                        ?? storeTokens.FirstOrDefault()?.Label;
                    _cache.MergeOwnedStoreGames(batch.Records, batch.ProcessedProductIds, batch.OwnershipByProductId, primaryStoreLabel);
                    _needsStoreAuthForOwned = false;
                }
                else if (!storeTokens.Any(t => t.UsedStoreClient))
                {
                    _needsStoreAuthForOwned = true;
                }
            }
            else
            {
                _needsStoreAuthForOwned = true;
            }
        }
        catch
        {
            if (!_auth.HasStoreCollectionsAuth)
                _needsStoreAuthForOwned = true;
        }

        // Batch-fetch MinutesPlayed for all games with achievements (or recently played)
        try
        {
            _emitEvent("syncProgress", new { stage = "playtime", message = "正在读取全部游戏游玩时长..." });
            var playtimeIds = titles
                .Where(t => t.TotalGamerscore > 0 || t.TotalAchievements > 0 || t.CurrentAchievements > 0)
                .Select(t => t.TitleId)
                .ToList();
            if (playtimeIds.Count > 0)
            {
                var playtimes = await ExecuteWithAuthRetryAsync(s =>
                    _api.GetMinutesPlayedBatchAsync(s.XAuthToken, s.Xuid, playtimeIds));
                _cache.UpdatePlaytimes(playtimes);
            }
        }
        catch
        {
            // Non-fatal: playtime stats are optional enhancement
        }

        var doc = _cache.Snapshot();

        if (merge.NewlyLostCompletionTitles.Count > 0)
        {
            _emitEvent("lostCompletionAlert", new
            {
                titles = merge.NewlyLostCompletionTitles
            });
        }

        if (hydrateRecent)
        {
            StartBackgroundRecentHydration(8);
        }

        var installedGames = await Task.Run(() => _localGames.ScanInstalledGames());
        var summaries = _cache.GetGameSummaries();
        return new AppBootstrapDto
        {
            AppVersion = CurrentAppVersion,
            IsLoggedIn = true,
            HasStoreCollectionsAuth = _auth.HasStoreCollectionsAuth,
            NeedsStoreAuthForOwned = _needsStoreAuthForOwned && !summaries.Any(g => g.IsOwned),
            StoreAccounts = _auth.GetStoreAccountDtos(),
            Profile = profile,
            LastSyncUtc = doc.LastFullLibrarySyncUtc == DateTimeOffset.MinValue ? "" : doc.LastFullLibrarySyncUtc.ToString("O"),
            CachePath = _cache.CurrentCachePath,
            OwnedUnplayedCount = summaries.Count(g => !g.IsIgnored && g.IsUnplayedOwned),
            Games = summaries,
            InstalledGames = installedGames
        };
    }

    private async Task<object> GetGameAchievementsAsync(string titleId, bool forceRefresh)
    {
        if (string.IsNullOrWhiteSpace(titleId))
            throw new InvalidOperationException("缺少游戏 TitleId。");

        var game = _cache.GetGame(titleId);
        if (game != null && game.TitleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase))
        {
            // Store-only owned game without a mapped Xbox Live TitleId yet
            return new
            {
                fromCache = true,
                game = LocalCacheService.ToSummaryDto(game),
                achievements = new List<CachedAchievement>()
            };
        }

        if (game == null)
        {
            // Installed game not yet in Xbox play history: use/fill preview cache without polluting play history stats!
            var cachedPreview = !forceRefresh ? _cache.GetPreviewAchievements(titleId) : null;
            bool previewFromCache = cachedPreview != null;
            var previewList = cachedPreview ?? await ExecuteWithAuthRetryAsync(s =>
                _api.GetTitleAchievementsBilingualAsync(s.XAuthToken, s.Xuid, titleId, isXbox360: false));

            if (!previewFromCache)
            {
                _cache.SavePreviewAchievements(titleId, previewList);
            }

            return new
            {
                fromCache = previewFromCache,
                game = BuildPreviewSummary(titleId, previewList),
                achievements = previewList
            };
        }

        bool fromCache = true;
        bool needPlaytime = forceRefresh || game.MinutesPlayed == null || game.NeedsAchievementsRefresh;

        Task<Dictionary<string, int>>? playtimeTask = needPlaytime
            ? TryFetchSinglePlaytimeAsync(game.TitleId)
            : null;

        if (forceRefresh || game.NeedsAchievementsRefresh)
        {
            var fresh = await ExecuteWithAuthRetryAsync(s =>
                _api.GetTitleAchievementsBilingualAsync(s.XAuthToken, s.Xuid, game.TitleId, game.IsXbox360));
            game = _cache.UpdateGameAchievements(titleId, fresh) ?? game;
            fromCache = false;
        }

        if (playtimeTask != null)
        {
            var pt = await playtimeTask;
            if (pt.Count > 0)
            {
                _cache.UpdatePlaytimes(pt);
                game = _cache.GetGame(titleId) ?? game;
            }
        }

        return new
        {
            fromCache,
            game = LocalCacheService.ToSummaryDto(game),
            achievements = game.Achievements
        };
    }

    private async Task<Dictionary<string, int>> TryFetchSinglePlaytimeAsync(string titleId)
    {
        try
        {
            return await ExecuteWithAuthRetryAsync(s =>
                _api.GetMinutesPlayedBatchAsync(s.XAuthToken, s.Xuid, new[] { titleId }));
        }
        catch
        {
            return new Dictionary<string, int>();
        }
    }

    private async Task<object> TranslateGameAchievementsAsync(string titleId)
    {
        if (string.IsNullOrWhiteSpace(titleId))
            throw new InvalidOperationException("缺少游戏 TitleId。");

        var game = _cache.GetGame(titleId);
        if (game != null && game.TitleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase))
        {
            // Store-only owned game without a mapped Xbox Live TitleId yet
            return new
            {
                fromCache = true,
                game = LocalCacheService.ToSummaryDto(game),
                achievements = new List<CachedAchievement>()
            };
        }

        if (game == null)
        {
            // Support translating unplayed local Xbox games seamlessly too!
            var previewList = _cache.GetPreviewAchievements(titleId)
                ?? await ExecuteWithAuthRetryAsync(s =>
                    _api.GetTitleAchievementsBilingualAsync(s.XAuthToken, s.Xuid, titleId, isXbox360: false));

            int translatedPreview = await _api.MachineTranslateMissingChineseAsync(previewList, _translatorConfig.GetConfig());
            _cache.SavePreviewAchievements(titleId, previewList);

            return new
            {
                translatedCount = translatedPreview,
                game = BuildPreviewSummary(titleId, previewList),
                achievements = previewList
            };
        }

        if (game.Achievements.Count == 0)
        {
            var fresh = await ExecuteWithAuthRetryAsync(s =>
                _api.GetTitleAchievementsBilingualAsync(s.XAuthToken, s.Xuid, game.TitleId, game.IsXbox360));
            game = _cache.UpdateGameAchievements(titleId, fresh) ?? game;
        }

        int translated = await _api.MachineTranslateMissingChineseAsync(game.Achievements, _translatorConfig.GetConfig());
        _cache.SaveCurrent();

        return new
        {
            translatedCount = translated,
            game = LocalCacheService.ToSummaryDto(game),
            achievements = game.Achievements
        };
    }

    private static GameSummaryDto BuildPreviewSummary(string titleId, List<CachedAchievement> list)
    {
        int totG = list.Sum(a => a.Gamerscore);
        int curG = list.Where(a => a.IsUnlocked).Sum(a => a.Gamerscore);
        int unlocked = list.Count(a => a.IsUnlocked);
        return new GameSummaryDto
        {
            TitleId = titleId,
            CurrentAchievements = unlocked,
            TotalAchievements = list.Count,
            CurrentGamerscore = curG,
            TotalGamerscore = totG,
            ProgressPercentage = totG > 0 ? Math.Round((double)curG * 100.0 / totG, 1) : 0,
            HasAchievements = list.Count > 0 || totG > 0,
            IsCompleted100 = totG > 0 && curG >= totG,
            HasCachedDetails = true
        };
    }

    private object ToggleWatchlist(string titleId)
    {
        var updated = _cache.ToggleWatchlist(titleId)
            ?? throw new InvalidOperationException("找不到该游戏。");
        return LocalCacheService.ToSummaryDto(updated);
    }

    private object ToggleIgnore(string titleId)
    {
        var updated = _cache.ToggleIgnored(titleId)
            ?? throw new InvalidOperationException("找不到该游戏。");
        return LocalCacheService.ToSummaryDto(updated);
    }

    private object ExportReport(string format)
    {
        bool isCsv = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
        var content = _cache.ExportLibraryReport(isCsv ? "csv" : "md");
        var exportsDir = Path.Combine(_appDataDir, "exports");
        Directory.CreateDirectory(exportsDir);
        var fileName = $"xbox_achievements_{DateTime.Now:yyyyMMdd_HHmmss}.{(isCsv ? "csv" : "md")}";
        var fullPath = Path.Combine(exportsDir, fileName);
        File.WriteAllText(fullPath, content, System.Text.Encoding.UTF8);

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = true
            });
        }
        catch { }

        return new { filePath = fullPath, fileName, content };
    }

    private object SaveRecapImage(string fileName, string dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl))
            throw new InvalidOperationException("图片数据为空。");

        int comma = dataUrl.IndexOf(',');
        string base64 = comma >= 0 ? dataUrl[(comma + 1)..] : dataUrl;
        byte[] bytes = Convert.FromBase64String(base64);

        var exportsDir = Path.Combine(_appDataDir, "exports");
        Directory.CreateDirectory(exportsDir);
        string safeName = string.IsNullOrWhiteSpace(fileName)
            ? $"xbox_year_recap_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            : Path.GetFileName(fileName);
        if (!safeName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            safeName += ".png";

        var fullPath = Path.Combine(exportsDir, safeName);
        File.WriteAllBytes(fullPath, bytes);

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = true
            });
        }
        catch { }

        return new { filePath = fullPath, fileName = safeName };
    }

    private async Task<object> HydrateMissingStatsGamesAsync()
    {
        var doc = _cache.Snapshot();
        var targets = doc.Games
            .Where(g => !g.IsIgnored &&
                        g.HasAchievements &&
                        g.CurrentAchievements > 0 &&
                        g.Achievements.Count == 0 &&
                        !g.TitleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => g.IsCompleted100)
            .ThenByDescending(g => g.LastTimePlayedUtc)
            .Take(40)
            .ToList();

        int hydrated = 0;
        if (targets.Count > 0)
        {
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = targets.Select(async game =>
            {
                await gate.WaitAsync();
                try
                {
                    var fresh = await ExecuteWithAuthRetryAsync(
                        s => _api.GetTitleAchievementsBilingualAsync(s.XAuthToken, s.Xuid, game.TitleId, game.IsXbox360));
                    _cache.UpdateGameAchievements(game.TitleId, fresh);
                    Interlocked.Increment(ref hydrated);
                }
                catch { }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        return new
        {
            hydratedCount = hydrated,
            stats = _cache.BuildStatsOverview(),
            games = _cache.GetGameSummaries()
        };
    }

    private async Task<object> UninstallLocalGameAsync(string packageFullName)
    {
        await LocalXboxGamesService.UninstallGameAsync(packageFullName);
        var remaining = await Task.Run(() => _localGames.ScanInstalledGames());
        return new { ok = true, installedGames = remaining };
    }

    private object MarkPreviouslyCompleted(string titleId)
    {
        var updated = _cache.MarkAsPreviouslyCompleted(titleId)
            ?? throw new InvalidOperationException("找不到该游戏。");
        return LocalCacheService.ToSummaryDto(updated);
    }

    private async Task<object> HydrateRecentGamesAsync(int count)
    {
        var hydrated = await RunHydrationAsync(Math.Clamp(count, 1, 30), CancellationToken.None);
        return new
        {
            hydratedCount = hydrated,
            games = _cache.GetGameSummaries()
        };
    }

    private void StartBackgroundRecentHydration(int count)
    {
        _hydrationCts?.Cancel();
        var cts = new CancellationTokenSource();
        _hydrationCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunHydrationAsync(count, cts.Token);
            }
            catch
            {
                // Best-effort background hydration
            }
        });
    }

    private async Task<int> RunHydrationAsync(int count, CancellationToken ct)
    {
        var doc = _cache.Snapshot();
        var targets = doc.Games
            .Where(g => !g.IsIgnored && g.HasAchievements && (g.NeedsAchievementsRefresh || g.TotalAchievements == 0))
            .Take(count)
            .ToList();

        if (targets.Count == 0) return 0;

        int done = 0;
        using var gate = new SemaphoreSlim(3, 3);
        var tasks = targets.Select(async game =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var fresh = await ExecuteWithAuthRetryAsync(
                    s => _api.GetTitleAchievementsBilingualAsync(s.XAuthToken, s.Xuid, game.TitleId, game.IsXbox360, ct),
                    ct);
                var updated = _cache.UpdateGameAchievements(game.TitleId, fresh);
                if (updated != null)
                {
                    Interlocked.Increment(ref done);
                    _emitEvent("gameUpdated", LocalCacheService.ToSummaryDto(updated));
                }
            }
            catch
            {
                // Skip individual title errors quietly during background hydration
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return done;
    }

    private async Task<PersistedSession> EnsureValidSessionAsync(CancellationToken ct = default)
    {
        var session = await _auth.TrySilentRefreshAsync(forceRefresh: false, ct);
        if (session == null || string.IsNullOrWhiteSpace(session.XAuthToken))
            throw new XboxUnauthorizedException("尚未登录 Xbox 账号，请点击登录。");
        return session;
    }

    private async Task<T> ExecuteWithAuthRetryAsync<T>(Func<PersistedSession, Task<T>> action, CancellationToken ct = default)
    {
        var session = await EnsureValidSessionAsync(ct);
        try
        {
            return await action(session);
        }
        catch (XboxUnauthorizedException)
        {
            var refreshed = await _auth.TrySilentRefreshAsync(forceRefresh: true, ct);
            if (refreshed == null || string.IsNullOrWhiteSpace(refreshed.XAuthToken))
                throw new XboxUnauthorizedException("登录凭证已失效，请重新登录 Xbox 账号。");
            return await action(refreshed);
        }
    }

    private object LaunchLocalGame(string aumid, string fallbackExe)
    {
        LocalXboxGamesService.LaunchGame(aumid, fallbackExe);
        return new { ok = true };
    }

    private object OpenInstallFolder(string installPath)
    {
        LocalXboxGamesService.OpenInstallFolder(installPath);
        return new { ok = true };
    }

    private object OpenExternalUrl(string url)
    {
        MainWindow.OpenExternalUrl(url);
        return new { ok = true };
    }

    private async Task<GameInstallTargetsDto> GetInstallTargetsAsync(string titleId, string? storeProductId, string? pfn)
    {
        var cached = !string.IsNullOrWhiteSpace(titleId) ? _cache.GetGame(titleId) : null;
        string effStoreId = !string.IsNullOrWhiteSpace(storeProductId) ? storeProductId : (cached?.StoreProductId ?? "");
        string effPfn = !string.IsNullOrWhiteSpace(pfn) ? pfn : (cached?.Pfn ?? "");

        var resolvedTask = _api.ResolveStoreProductInfoAsync(titleId, effPfn, effStoreId);
        var localScanTask = Task.Run(() => _localGames.ScanInstalledGames());
        await Task.WhenAll(resolvedTask, localScanTask);

        var (resolvedStoreId, supportsPc, supportsConsole, isPlayAnywhere, resolvedTitle) = resolvedTask.Result;
        var localList = localScanTask.Result;

        if (!string.IsNullOrWhiteSpace(resolvedStoreId) && !string.IsNullOrWhiteSpace(titleId))
        {
            _cache.UpdateStoreProductId(titleId, resolvedStoreId, isPlayAnywhere);
        }

        // Infer platform support from cached devices if DisplayCatalog didn't find details
        if (!supportsPc && !supportsConsole && cached != null)
        {
            supportsPc = cached.IsPlayAnywhere || cached.Devices.Any(d =>
                d.Equals("PC", StringComparison.OrdinalIgnoreCase) || d.Contains("Win", StringComparison.OrdinalIgnoreCase));
            supportsConsole = cached.IsPlayAnywhere || cached.Devices.Any(d =>
                d.Contains("Xbox", StringComparison.OrdinalIgnoreCase));
        }

        // Check if installed locally on this PC
        var localMatch = localList.FirstOrDefault(l =>
            (!string.IsNullOrWhiteSpace(titleId) && string.Equals(l.TitleId, titleId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(effPfn) && string.Equals(l.PackageFamilyName, effPfn, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(resolvedStoreId) && string.Equals(l.StoreId, resolvedStoreId, StringComparison.OrdinalIgnoreCase)));

        var dto = new GameInstallTargetsDto
        {
            TitleId = titleId,
            StoreProductId = resolvedStoreId,
            ResolvedTitle = !string.IsNullOrWhiteSpace(resolvedTitle) ? resolvedTitle : (cached?.NameEn ?? ""),
            SupportsPc = supportsPc || localMatch != null,
            SupportsConsole = supportsConsole || string.IsNullOrWhiteSpace(resolvedStoreId) == false,
            IsPlayAnywhere = isPlayAnywhere || (cached?.IsPlayAnywhere ?? false),
            IsInstalledLocallyOnPc = localMatch != null,
            LocalGameId = localMatch?.Id ?? ""
        };

        try
        {
            dto.Consoles = await ExecuteWithAuthRetryAsync(s =>
                _api.GetLinkedXboxConsolesAsync(s.XAuthToken, resolvedStoreId));
        }
        catch (Exception ex)
        {
            dto.ConsolesError = ex.Message;
        }

        return dto;
    }

    private async Task<RemoteInstallResultDto> RemoteInstallToConsoleAsync(
        string deviceId, string storeProductId, string? storageDeviceId)
    {
        return await ExecuteWithAuthRetryAsync(s =>
            _api.RemoteInstallToConsoleAsync(s.XAuthToken, deviceId, storeProductId, storageDeviceId));
    }

    private object OpenPcStoreInstall(string storeProductId, string mode)
    {
        if (string.IsNullOrWhiteSpace(storeProductId))
            throw new InvalidOperationException("未找到该游戏的微软商店 ID。");

        string pid = Uri.EscapeDataString(storeProductId.Trim().ToUpperInvariant());
        if (string.Equals(mode, "xboxapp", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = $"msxbox://game/?productId={pid}",
                    UseShellExecute = true
                });
                return new { ok = true, target = "xboxapp" };
            }
            catch
            {
                // Fallback to Microsoft Store if Xbox PC App protocol isn't installed
            }
        }

        MainWindow.OpenExternalUrl($"ms-windows-store://pdp/?ProductId={pid}");
        return new { ok = true, target = "store" };
    }

    private object OpenCacheFolder()
    {
        Directory.CreateDirectory(_appDataDir);
        Process.Start(new ProcessStartInfo
        {
            FileName = _appDataDir,
            UseShellExecute = true
        });
        return new { ok = true };
    }

    private object ClearCache()
    {
        _cache.ClearCurrentCache();
        return new { ok = true };
    }

    private static string GetStringArg(JsonElement? payload, string name)
    {
        if (payload == null || payload.Value.ValueKind != JsonValueKind.Object) return "";
        return payload.Value.TryGetProperty(name, out var el) ? el.GetString() ?? "" : "";
    }

    private static bool GetBoolArg(JsonElement? payload, string name, bool fallback)
    {
        if (payload == null || payload.Value.ValueKind != JsonValueKind.Object) return fallback;
        if (!payload.Value.TryGetProperty(name, out var el)) return fallback;
        return el.ValueKind == JsonValueKind.True || (el.ValueKind != JsonValueKind.False && fallback);
    }

    private static int GetIntArg(JsonElement? payload, string name, int fallback)
    {
        if (payload == null || payload.Value.ValueKind != JsonValueKind.Object) return fallback;
        if (!payload.Value.TryGetProperty(name, out var el)) return fallback;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : fallback;
    }
}
