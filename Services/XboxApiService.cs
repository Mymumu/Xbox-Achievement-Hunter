using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

public sealed class XboxApiService
{
    private readonly HttpClient _http;
    private readonly HttpClient _translateHttp;

    private static readonly SemaphoreSlim _edgeTokenLock = new(1, 1);
    private static string? _edgeTranslateToken;
    private static DateTimeOffset _edgeTokenExpiresUtc = DateTimeOffset.MinValue;
    private static long _edgeBlockedUntilTicks;
    private static long _googleBlockedUntilTicks;
    private static int _googleConsecutiveFailures;

    public XboxApiService()
    {
        _http = new HttpClient(new ResilientHttpHandler())
        {
            Timeout = TimeSpan.FromSeconds(35)
        };
        _translateHttp = new HttpClient(new ResilientHttpHandler())
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<(string Xuid, string Gamertag)> VerifyBasicProfileAsync(string xauth, CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync(
            "https://profile.xboxlive.com/users/me/profile/settings?settings=Gamertag",
            xauth,
            contractVersion: "2",
            acceptLanguage: "en-US",
            ct);

        var users = doc.RootElement.GetProperty("profileUsers");
        if (users.GetArrayLength() == 0)
            throw new InvalidOperationException("未找到 Xbox 账号信息。");

        var user = users[0];
        var xuid = user.GetProperty("id").GetString() ?? "";
        var gamertag = "";
        if (user.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in settings.EnumerateArray())
            {
                if (s.TryGetProperty("id", out var idEl) && idEl.GetString() == "Gamertag")
                {
                    gamertag = s.TryGetProperty("value", out var vEl) ? vEl.GetString() ?? "" : "";
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(xuid))
            throw new InvalidOperationException("Xbox 账号 XUID 为空。");
        return (xuid, gamertag);
    }

    public async Task<UserProfileCache> GetUserProfileAsync(string xauth, string xuid, CancellationToken ct = default)
    {
        try
        {
            var url = $"https://peoplehub.xboxlive.com/users/me/people/xuids({xuid})/decoration/detail,preferredColor,presenceDetail";
            using var doc = await GetJsonAsync(url, xauth, contractVersion: "5", acceptLanguage: "en-US", ct);

            if (doc.RootElement.TryGetProperty("people", out var people) &&
                people.ValueKind == JsonValueKind.Array &&
                people.GetArrayLength() > 0)
            {
                var p = people[0];
                var profile = new UserProfileCache
                {
                    Xuid = GetString(p, "xuid", xuid),
                    Gamertag = GetString(p, "gamertag", ""),
                    ModernGamertag = GetString(p, "uniqueModernGamertag", GetString(p, "modernGamertag", "")),
                    GamerpicUrl = GetString(p, "displayPicRaw", "").Replace("&mode=Padding", ""),
                    Gamerscore = ParseInt(GetString(p, "gamerScore", "0")),
                    LastUpdatedUtc = DateTimeOffset.UtcNow
                };

                if (p.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
                {
                    profile.AccountTier = GetString(detail, "accountTier", "");
                }
                if (p.TryGetProperty("presenceDetails", out var presArr) &&
                    presArr.ValueKind == JsonValueKind.Array &&
                    presArr.GetArrayLength() > 0)
                {
                    var pres = presArr[0];
                    profile.ActiveDevice = GetString(pres, "device", "");
                    profile.CurrentlyPlaying = GetString(pres, "presenceText", "");
                }

                return profile;
            }
        }
        catch
        {
            // Fallback to basic profile endpoint below
        }

        var (basicXuid, basicTag) = await VerifyBasicProfileAsync(xauth, ct);
        return new UserProfileCache
        {
            Xuid = basicXuid,
            Gamertag = basicTag,
            ModernGamertag = basicTag,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };
    }

    /// <summary>
    /// Fetches the complete title history in both English and Simplified Chinese in parallel
    /// so users can search and view titles in either language without extra latency.
    /// </summary>
    public async Task<List<TitleHubRecord>> GetTitleHistoryBilingualAsync(string xauth, string xuid, CancellationToken ct = default)
    {
        var url = $"https://titlehub.xboxlive.com/users/xuid({xuid})/titles/titleHistory/decoration/Achievement,detail,scid?maxItems=10000";

        var enTask = GetJsonAsync(url, xauth, contractVersion: "2", acceptLanguage: "en-US", ct);
        var zhTask = TryGetJsonAsync(url, xauth, contractVersion: "2", acceptLanguage: "zh-CN", ct);

        await Task.WhenAll((Task)enTask, zhTask);

        using var enDoc = enTask.Result;
        using var zhDoc = zhTask.Result;

        var zhNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (zhDoc != null && zhDoc.RootElement.TryGetProperty("titles", out var zhTitles) && zhTitles.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in zhTitles.EnumerateArray())
            {
                var tid = GetString(item, "titleId", "");
                var name = GetString(item, "name", "");
                if (!string.IsNullOrWhiteSpace(tid) && !string.IsNullOrWhiteSpace(name))
                    zhNames[tid] = name;
            }
        }

        var list = new List<TitleHubRecord>();
        if (!enDoc.RootElement.TryGetProperty("titles", out var titlesEl) || titlesEl.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in titlesEl.EnumerateArray())
        {
            var titleId = GetString(item, "titleId", "");
            if (string.IsNullOrWhiteSpace(titleId)) continue;

            var nameEn = GetString(item, "name", "Unknown Title");
            var nameZh = zhNames.TryGetValue(titleId, out var zn) ? zn : nameEn;

            var devices = new List<string>();
            if (item.TryGetProperty("devices", out var devEl) && devEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in devEl.EnumerateArray())
                {
                    var ds = d.GetString();
                    if (!string.IsNullOrWhiteSpace(ds)) devices.Add(ds);
                }
            }

            var displayImage = GetString(item, "displayImage", "");
            if (displayImage.Contains("store-images.s-microsoft.com", StringComparison.OrdinalIgnoreCase) &&
                !displayImage.Contains('?'))
            {
                displayImage += "?w=320&h=320&format=jpg";
            }

            DateTimeOffset lastPlayed = DateTimeOffset.MinValue;
            if (item.TryGetProperty("titleHistory", out var th) && th.ValueKind == JsonValueKind.Object)
            {
                var ltpStr = GetString(th, "lastTimePlayed", "");
                if (DateTimeOffset.TryParse(ltpStr, out var parsed))
                    lastPlayed = parsed;
            }

            int curAch = 0, totAch = 0, curG = 0, totG = 0, sourceVer = 2;
            double progress = 0;
            if (item.TryGetProperty("achievement", out var ach) && ach.ValueKind == JsonValueKind.Object)
            {
                curAch = GetInt(ach, "currentAchievements");
                totAch = GetInt(ach, "totalAchievements");
                curG = GetInt(ach, "currentGamerscore");
                totG = GetInt(ach, "totalGamerscore");
                progress = GetDouble(ach, "progressPercentage");
                sourceVer = GetInt(ach, "sourceVersion", 2);
            }

            bool is360 = sourceVer == 1 ||
                         devices.Contains("Xbox360", StringComparer.OrdinalIgnoreCase) ||
                         devices.Contains("Mobile", StringComparer.OrdinalIgnoreCase);

            list.Add(new TitleHubRecord
            {
                TitleId = titleId,
                Pfn = GetString(item, "pfn", ""),
                ServiceConfigId = GetString(item, "serviceConfigId", ""),
                NameEn = nameEn,
                NameZh = nameZh,
                DisplayImage = displayImage,
                Devices = devices,
                MediaItemType = GetString(item, "mediaItemType", ""),
                IsXbox360 = is360,
                LastTimePlayedUtc = lastPlayed,
                CurrentAchievements = curAch,
                TotalAchievements = totAch,
                CurrentGamerscore = curG,
                TotalGamerscore = totG,
                ProgressPercentage = progress
            });
        }

        return list;
    }

    /// <summary>
    /// Batch-fetches MinutesPlayed stats from Xbox Live UserStats API (up to 80 titles per request).
    /// </summary>
    public async Task<Dictionary<string, int>> GetMinutesPlayedBatchAsync(
        string xauth, string xuid, IEnumerable<string> titleIds, CancellationToken ct = default)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var uniqueIds = titleIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (uniqueIds.Count == 0) return result;

        const int chunkSize = 80;
        var chunks = new List<List<string>>();
        for (int i = 0; i < uniqueIds.Count; i += chunkSize)
        {
            chunks.Add(uniqueIds.GetRange(i, Math.Min(chunkSize, uniqueIds.Count - i)));
        }

        using var gate = new SemaphoreSlim(3, 3);
        var tasks = chunks.Select(async chunk =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var payload = new
                {
                    arrangebyfield = "xuid",
                    xuids = new[] { xuid },
                    stats = chunk.Select(tid => new { name = "MinutesPlayed", titleid = tid }).ToList()
                };

                var jsonBody = JsonSerializer.Serialize(payload);
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://userstats.xboxlive.com/batch")
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };
                req.Headers.TryAddWithoutValidation("Authorization", xauth);
                req.Headers.Add("x-xbl-contract-version", "2");
                req.Headers.Add("Accept", "application/json");
                req.Headers.Add("Accept-Language", "en-US");

                using var resp = await _http.SendAsync(req, ct);
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                    throw new XboxUnauthorizedException("Xbox Live 登录已过期 (HTTP 401)。");
                if (!resp.IsSuccessStatusCode)
                    return;

                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);

                JsonElement collections;
                if (!doc.RootElement.TryGetProperty("statlistscollection", out collections) &&
                    !doc.RootElement.TryGetProperty("statListsCollection", out collections))
                {
                    return;
                }

                if (collections.ValueKind != JsonValueKind.Array) return;

                foreach (var col in collections.EnumerateArray())
                {
                    if (!col.TryGetProperty("stats", out var statsArr) || statsArr.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var st in statsArr.EnumerateArray())
                    {
                        var tid = GetString(st, "titleid", GetString(st, "titleId", ""));
                        if (string.IsNullOrWhiteSpace(tid)) continue;

                        if (st.TryGetProperty("value", out var valEl))
                        {
                            string rawVal = valEl.ValueKind == JsonValueKind.String
                                ? valEl.GetString() ?? ""
                                : valEl.GetRawText();

                            if (double.TryParse(rawVal, NumberStyles.Any, CultureInfo.InvariantCulture, out double mins) && mins >= 0)
                            {
                                lock (result)
                                {
                                    result[tid] = (int)Math.Round(mins);
                                }
                            }
                        }
                    }
                }
            }
            catch (XboxUnauthorizedException)
            {
                throw;
            }
            catch
            {
                // Best-effort per chunk
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    private static readonly Regex ExtraStoreTitleRegex = new(
        @"\b(add-?on|upgrade|soundtrack|artbook|season pass|expansion pass|friend'?s pass|dlc|demo|beta|test server)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Fetches all owned digital Xbox/PC base games from one or more Microsoft Store accounts
    /// (e.g. primary account + shared/regional alt accounts) + DisplayCatalog in EN/ZH,
    /// skipping already-cached ProductIds for fast incremental syncs while keeping ownership labels up to date.
    /// </summary>
    public async Task<OwnedStoreSyncBatch> GetOwnedStoreGamesMultiAccountAsync(
        List<StoreMarketplaceToken> storeAccounts,
        string xboxLiveXauth,
        string primaryXuid,
        HashSet<string>? alreadyKnownProductIds = null,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        const string collectionsUrl = "https://collections.mp.microsoft.com/v7.0/collections/query";
        var ownedByProductId = new Dictionary<string, (bool IsGold, DateTimeOffset Acquired, List<string> Owners)>(StringComparer.OrdinalIgnoreCase);
        var accountCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int accIdx = 0; accIdx < storeAccounts.Count; accIdx++)
        {
            var acc = storeAccounts[accIdx];
            if (string.IsNullOrWhiteSpace(acc.MarketplaceXAuth)) continue;

            string effectiveXuid = !string.IsNullOrWhiteSpace(acc.Xuid) ? acc.Xuid : primaryXuid;
            string accLabel = !string.IsNullOrWhiteSpace(acc.Label) ? acc.Label : (acc.IsPrimaryAccount ? "主号" : "副号");
            onProgress?.Invoke(storeAccounts.Count > 1
                ? $"正在读取商店库存 ({accIdx + 1}/{storeAccounts.Count})：{accLabel}..."
                : $"正在读取微软商店已拥有库存：{accLabel}...");

            var accProductIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? continuationToken = null;
            try
            {
                for (int page = 1; page <= 50; page++)
                {
                    var body = new Dictionary<string, object>
                    {
                        ["maxPageSize"] = 1000,
                        ["excludeDuplicates"] = true,
                        ["market"] = "US",
                        ["validityType"] = "All",
                        ["beneficiaries"] = new[]
                        {
                            new Dictionary<string, string>
                            {
                                ["identityType"] = "xuid",
                                ["identityValue"] = effectiveXuid,
                                ["localTicketReference"] = "xah"
                            }
                        }
                    };
                    if (!string.IsNullOrWhiteSpace(continuationToken))
                        body["continuationToken"] = continuationToken;

                    using var req = new HttpRequestMessage(HttpMethod.Post, collectionsUrl)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                    };
                    req.Headers.TryAddWithoutValidation("Authorization", acc.MarketplaceXAuth);
                    req.Headers.Add("MS-CV", Guid.NewGuid().ToString("N").ToUpperInvariant() + ".0");
                    req.Headers.Add("Accept", "application/json");

                    using var resp = await _http.SendAsync(req, ct);
                    if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                        break;

                    var text = await resp.Content.ReadAsStringAsync(ct);
                    if (!resp.IsSuccessStatusCode)
                        break;

                    using var doc = JsonDocument.Parse(text);
                    if (!doc.RootElement.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                        break;

                    int pageCount = 0;
                    foreach (var item in itemsEl.EnumerateArray())
                    {
                        pageCount++;
                        var productId = GetString(item, "productId", "").ToUpperInvariant();
                        if (string.IsNullOrWhiteSpace(productId)) continue;
                        if (productId.StartsWith("CFQ7TTC0", StringComparison.OrdinalIgnoreCase)) continue; // subscriptions

                        var kind = GetString(item, "productKind", "");
                        var status = GetString(item, "status", "");
                        var skuType = GetString(item, "skuType", "");
                        bool isTrial = GetBool(item, "isTrial");

                        if (!string.Equals(kind, "Game", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(status, "Active", StringComparison.OrdinalIgnoreCase) ||
                            isTrial ||
                            string.Equals(skuType, "Trial", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        accProductIds.Add(productId);
                        bool isGold = GetBool(item, "licensingRequired");
                        DateTimeOffset acquired = DateTimeOffset.MinValue;
                        if (DateTimeOffset.TryParse(GetString(item, "acquiredDate", ""), out var acq) && acq.Year > 1990)
                            acquired = acq;

                        if (!ownedByProductId.TryGetValue(productId, out var prev))
                        {
                            ownedByProductId[productId] = (isGold, acquired, new List<string> { accLabel });
                        }
                        else
                        {
                            if (!prev.Owners.Contains(accLabel, StringComparer.OrdinalIgnoreCase))
                                prev.Owners.Add(accLabel);
                            ownedByProductId[productId] = (
                                prev.IsGold && isGold,
                                acquired > prev.Acquired ? acquired : prev.Acquired,
                                prev.Owners);
                        }
                    }

                    continuationToken = GetString(doc.RootElement, "continuationToken", "");
                    if (string.IsNullOrWhiteSpace(continuationToken) || pageCount == 0)
                        break;
                }
            }
            catch
            {
                // Isolate single Store account failure so other accounts still complete
            }

            accountCounts[acc.AccountId] = accProductIds.Count;
        }

        if (ownedByProductId.Count == 0)
        {
            return new OwnedStoreSyncBatch
            {
                TotalCollectionGameItems = 0,
                AccountOwnedCounts = accountCounts
            };
        }

        // Map ownership labels for ALL products (including already-cached ones so labels stay fresh with 0 extra catalog calls!)
        var ownershipMap = new Dictionary<string, (List<string> Owners, DateTimeOffset Acquired)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ownedByProductId)
        {
            ownershipMap[kv.Key] = (new List<string>(kv.Value.Owners), kv.Value.Acquired);
        }

        // Incremental skip: only fetch catalog details for ProductIds we haven't already resolved & cached!
        var idsToFetch = alreadyKnownProductIds == null || alreadyKnownProductIds.Count == 0
            ? ownedByProductId.Keys.ToList()
            : ownedByProductId.Keys.Where(id => !alreadyKnownProductIds.Contains(id)).ToList();

        if (idsToFetch.Count == 0)
        {
            onProgress?.Invoke($"商店已购库存无新增（共 {ownedByProductId.Count} 项已缓存）");
            return new OwnedStoreSyncBatch
            {
                TotalCollectionGameItems = ownedByProductId.Count,
                AccountOwnedCounts = accountCounts,
                OwnershipByProductId = ownershipMap
            };
        }

        onProgress?.Invoke($"发现 {ownedByProductId.Count} 项已购商品（需新解析 {idsToFetch.Count} 项）...");

        var catalog = await FetchDisplayCatalogBilingualAsync(
            idsToFetch,
            (done, total) => onProgress?.Invoke($"正在解析微软商店目录：{done} / {total}..."),
            ct);

        // Expand bundles (1 pass) for newly fetched products
        var bundleChildIds = new Dictionary<string, (bool IsGold, DateTimeOffset Acquired, List<string> Owners)>(StringComparer.OrdinalIgnoreCase);
        foreach (var pid in idsToFetch)
        {
            if (catalog.TryGetValue(pid, out var prod) && prod.BundledIds.Count > 0)
            {
                var meta = ownedByProductId[pid];
                foreach (var childId in prod.BundledIds)
                {
                    // Always propagate parent bundle's owner labels into ownershipMap even if childId was already cached!
                    if (!ownershipMap.TryGetValue(childId, out var existingOwn))
                    {
                        ownershipMap[childId] = (new List<string>(meta.Owners), meta.Acquired);
                    }
                    else
                    {
                        foreach (var lbl in meta.Owners)
                        {
                            if (!existingOwn.Owners.Contains(lbl, StringComparer.OrdinalIgnoreCase))
                                existingOwn.Owners.Add(lbl);
                        }
                        if (meta.Acquired > existingOwn.Acquired)
                            ownershipMap[childId] = (existingOwn.Owners, meta.Acquired);
                    }

                    bool alreadyHave = ownedByProductId.ContainsKey(childId) ||
                                       catalog.ContainsKey(childId) ||
                                       (alreadyKnownProductIds?.Contains(childId) == true);
                    if (!alreadyHave)
                    {
                        bundleChildIds.TryAdd(childId, (meta.IsGold, meta.Acquired, new List<string>(meta.Owners)));
                    }
                }
            }
        }

        if (bundleChildIds.Count > 0)
        {
            var childCatalog = await FetchDisplayCatalogBilingualAsync(
                bundleChildIds.Keys,
                (done, total) => onProgress?.Invoke($"正在拆解合集捆绑包：{done} / {total}..."),
                ct);
            foreach (var kv in childCatalog) catalog[kv.Key] = kv.Value;
            foreach (var kv in bundleChildIds) ownedByProductId.TryAdd(kv.Key, kv.Value);
        }

        var processedIds = new List<string>(idsToFetch.Count + bundleChildIds.Count);
        processedIds.AddRange(idsToFetch);
        processedIds.AddRange(bundleChildIds.Keys);

        var records = new List<OwnedStoreGameRecord>();
        foreach (var pid in processedIds)
        {
            if (!catalog.TryGetValue(pid, out var prod)) continue;
            if (!ownedByProductId.TryGetValue(pid, out var meta)) continue;
            // Only keep genuine base games; skip DLCs (Durable), Consumables, Passes, Apps, etc.
            if (!string.Equals(prod.ProductKind, "Game", StringComparison.OrdinalIgnoreCase)) continue;
            if (prod.IsDemo) continue;
            if (string.IsNullOrWhiteSpace(prod.NameEn) && string.IsNullOrWhiteSpace(prod.NameZh)) continue;
            if (prod.BundledIds.Count > 0 && !prod.HasPackages) continue;
            if (!prod.HasPackages && ExtraStoreTitleRegex.IsMatch(prod.NameEn)) continue;

            records.Add(new OwnedStoreGameRecord
            {
                StoreProductId = pid,
                TitleId = prod.XboxTitleId,
                Pfn = prod.Pfn,
                NameEn = string.IsNullOrWhiteSpace(prod.NameEn) ? prod.NameZh : prod.NameEn,
                NameZh = string.IsNullOrWhiteSpace(prod.NameZh) ? prod.NameEn : prod.NameZh,
                DisplayImage = prod.DisplayImage,
                Devices = prod.Devices,
                IsPlayAnywhere = prod.IsPlayAnywhere,
                IsGamesWithGold = meta.IsGold,
                AcquiredDateUtc = meta.Acquired,
                OwnedByAccounts = new List<string>(meta.Owners)
            });
        }

        // Batch-resolve missing Xbox TitleIds & TotalGamerscore via TitleHub in parallel!
        var pfnsToResolve = records
            .Where(r => !string.IsNullOrWhiteSpace(r.Pfn) && (string.IsNullOrWhiteSpace(r.TitleId) || r.TotalGamerscore == 0))
            .Select(r => r.Pfn)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pfnsToResolve.Count > 0 && !string.IsNullOrWhiteSpace(xboxLiveXauth))
        {
            var resolvedByPfn = await ResolveTitlesByPfnBatchAsync(
                xboxLiveXauth,
                primaryXuid,
                pfnsToResolve,
                (done, total) => onProgress?.Invoke($"正在匹配游戏成就信息：{done} / {total}..."),
                ct);
            foreach (var rec in records)
            {
                if (!string.IsNullOrWhiteSpace(rec.Pfn) && resolvedByPfn.TryGetValue(rec.Pfn, out var info))
                {
                    if (string.IsNullOrWhiteSpace(rec.TitleId) && !string.IsNullOrWhiteSpace(info.TitleId))
                        rec.TitleId = info.TitleId;
                    if (info.TotalGamerscore > 0)
                        rec.TotalGamerscore = info.TotalGamerscore;
                    if (info.TotalAchievements > 0)
                        rec.TotalAchievements = info.TotalAchievements;
                }
            }
        }

        return new OwnedStoreSyncBatch
        {
            TotalCollectionGameItems = ownedByProductId.Count,
            AccountOwnedCounts = accountCounts,
            OwnershipByProductId = ownershipMap,
            Records = records,
            ProcessedProductIds = processedIds
        };
    }

    private async Task<Dictionary<string, CatalogParsedProduct>> FetchDisplayCatalogBilingualAsync(
        IEnumerable<string> productIds, Action<int, int>? onProgress, CancellationToken ct)
    {
        var ids = productIds.Select(p => p.Trim().ToUpperInvariant()).Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();
        var map = new Dictionary<string, CatalogParsedProduct>(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return map;

        const int batchSize = 20;
        var batches = new List<List<string>>();
        for (int i = 0; i < ids.Count; i += batchSize)
            batches.Add(ids.GetRange(i, Math.Min(batchSize, ids.Count - i)));

        int completedItems = 0;
        using var gate = new SemaphoreSlim(12, 12);
        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var joined = string.Join(",", batch);
                // Details template has TitleId/PFN/Bundles/Images; lightweight Browse template (3.5x smaller) gives Chinese titles!
                var enUrl = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={joined}&market=US&languages=en-US,neutral&fieldsTemplate=Details";
                var zhUrl = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={joined}&market=HK&languages=zh-CN,zh-Hans,en-US,neutral&fieldsTemplate=Browse";

                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                batchCts.CancelAfter(TimeSpan.FromSeconds(15));

                var enTask = TryGetPublicJsonAsync(enUrl, batchCts.Token);
                var zhTask = TryGetPublicJsonAsync(zhUrl, batchCts.Token);
                await Task.WhenAll(enTask, zhTask);

                using var enDoc = enTask.Result;
                using var zhDoc = zhTask.Result;

                var zhTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (zhDoc != null && zhDoc.RootElement.TryGetProperty("Products", out var zhProds) && zhProds.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in zhProds.EnumerateArray())
                    {
                        var pid = GetString(p, "ProductId", "").ToUpperInvariant();
                        if (string.IsNullOrEmpty(pid)) continue;
                        if (p.TryGetProperty("LocalizedProperties", out var lps) && lps.ValueKind == JsonValueKind.Array && lps.GetArrayLength() > 0)
                        {
                            var title = GetString(lps[0], "ProductTitle", "");
                            if (!string.IsNullOrWhiteSpace(title)) zhTitles[pid] = title;
                        }
                    }
                }

                var primaryDoc = enDoc ?? zhDoc;
                if (primaryDoc == null || !primaryDoc.RootElement.TryGetProperty("Products", out var prods) || prods.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var p in prods.EnumerateArray())
                {
                    var pid = GetString(p, "ProductId", "").ToUpperInvariant();
                    if (string.IsNullOrEmpty(pid)) continue;

                    var parsed = ParseCatalogProduct(p, pid, zhTitles.TryGetValue(pid, out var zt) ? zt : "");
                    lock (map)
                    {
                        map[pid] = parsed;
                    }
                }
            }
            catch { }
            finally
            {
                int doneNow = Interlocked.Add(ref completedItems, batch.Count);
                onProgress?.Invoke(Math.Min(doneNow, ids.Count), ids.Count);
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return map;
    }

    public async Task<(string StoreProductId, bool SupportsPc, bool SupportsConsole, bool IsPlayAnywhere, string ProductTitle)> ResolveStoreProductInfoAsync(
        string? titleId, string? pfn, string? existingStoreProductId, CancellationToken ct = default)
    {
        JsonDocument? doc = null;

        // 1. If we already have a StoreProductId, fetch Details directly to know supported platforms accurately
        if (!string.IsNullOrWhiteSpace(existingStoreProductId))
        {
            var url = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={Uri.EscapeDataString(existingStoreProductId.Trim())}&market=US&languages=en-US,neutral&fieldsTemplate=Details";
            doc = await TryGetPublicJsonAsync(url, ct);
        }

        // 2. Otherwise resolve via DisplayCatalog alternateId lookup (XboxTitleId decimal -> hex -> PackageFamilyName)
        if (doc == null && !string.IsNullOrWhiteSpace(titleId) && !titleId.StartsWith("store:", StringComparison.OrdinalIgnoreCase))
        {
            var url = $"https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=XboxTitleId&value={Uri.EscapeDataString(titleId.Trim())}&market=US&languages=en-US,neutral&fieldsTemplate=Details";
            doc = await TryGetPublicJsonAsync(url, ct);
            if (!HasAnyProducts(doc) && ulong.TryParse(titleId.Trim(), out ulong decTid))
            {
                doc?.Dispose();
                doc = null;
                var hex = decTid.ToString("X", CultureInfo.InvariantCulture);
                var hexUrl = $"https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=XboxTitleId&value={hex}&market=US&languages=en-US,neutral&fieldsTemplate=Details";
                doc = await TryGetPublicJsonAsync(hexUrl, ct);
            }
        }

        if (!HasAnyProducts(doc) && !string.IsNullOrWhiteSpace(pfn))
        {
            doc?.Dispose();
            doc = null;
            var pfnUrl = $"https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&value={Uri.EscapeDataString(pfn.Trim())}&market=US&languages=en-US,neutral&fieldsTemplate=Details";
            doc = await TryGetPublicJsonAsync(pfnUrl, ct);
        }

        using (doc)
        {
            if (doc != null && doc.RootElement.TryGetProperty("Products", out var prods) && prods.ValueKind == JsonValueKind.Array && prods.GetArrayLength() > 0)
            {
                var p = prods[0];
                var pid = GetString(p, "ProductId", existingStoreProductId ?? "").ToUpperInvariant();
                var parsed = ParseCatalogProduct(p, pid, "");
                bool pc = parsed.IsPlayAnywhere || parsed.Devices.Any(d => d.Equals("PC", StringComparison.OrdinalIgnoreCase));
                bool console = parsed.IsPlayAnywhere || parsed.Devices.Any(d => d.Contains("Xbox", StringComparison.OrdinalIgnoreCase));
                if (!pc && !console) console = true;
                return (pid, pc, console, parsed.IsPlayAnywhere, parsed.NameEn);
            }
        }

        return ((existingStoreProductId ?? "").Trim().ToUpperInvariant(), false, false, false, "");
    }

    private static bool HasAnyProducts(JsonDocument? doc) =>
        doc != null &&
        doc.RootElement.TryGetProperty("Products", out var prods) &&
        prods.ValueKind == JsonValueKind.Array &&
        prods.GetArrayLength() > 0;

    /// <summary>
    /// Queries official Xbox Console Command Service (xccs.xboxlive.com) for linked Xbox consoles
    /// and optionally checks whether a specific Microsoft Store product is already installed on each console.
    /// </summary>
    public async Task<List<XboxConsoleDeviceDto>> GetLinkedXboxConsolesAsync(
        string xauth, string? checkStoreProductId = null, CancellationToken ct = default)
    {
        const string devicesUrl = "https://xccs.xboxlive.com/lists/devices?queryCurrentDevice=false&includeStorageDevices=true";
        using var req = new HttpRequestMessage(HttpMethod.Get, devicesUrl);
        req.Headers.TryAddWithoutValidation("Authorization", xauth);
        req.Headers.Add("x-xbl-contract-version", "4");
        req.Headers.Add("skillplatform", "RemoteManagement");
        req.Headers.Add("Accept", "application/json");

        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            throw new XboxUnauthorizedException($"Xbox 主机管理服务鉴权失败 ({(int)resp.StatusCode})。");

        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"无法获取绑定的 Xbox 主机列表 (HTTP {(int)resp.StatusCode})", null, resp.StatusCode);

        var consoles = new List<XboxConsoleDeviceDto>();
        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.TryGetProperty("result", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resArr.EnumerateArray())
                {
                    var id = GetString(item, "id", "");
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var rawType = GetString(item, "consoleType", "");
                    var dto = new XboxConsoleDeviceDto
                    {
                        Id = id,
                        Name = GetString(item, "name", "Xbox Console"),
                        ConsoleType = rawType,
                        ConsoleTypeDisplay = FormatConsoleTypeDisplay(rawType),
                        PowerState = GetString(item, "powerState", "Unknown"),
                        RemoteManagementEnabled = GetBool(item, "remoteManagementEnabled")
                    };

                    if (item.TryGetProperty("storageDevices", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in sArr.EnumerateArray())
                        {
                            var sid = GetString(s, "storageDeviceId", "");
                            if (string.IsNullOrWhiteSpace(sid)) continue;
                            dto.StorageDevices.Add(new XboxStorageDeviceDto
                            {
                                StorageDeviceId = sid,
                                Name = GetString(s, "storageDeviceName", "Internal Storage"),
                                IsDefault = GetBool(s, "isDefault"),
                                FreeSpaceBytes = GetLong(s, "freeSpaceBytes"),
                                TotalSpaceBytes = GetLong(s, "totalSpaceBytes"),
                                IsGen9Compatible = GetBool(s, "isGen9Compatible")
                            });
                        }
                    }

                    consoles.Add(dto);
                }
            }
        }

        // Best-effort check: is this game already installed on any of these consoles?
        if (consoles.Count > 0 && !string.IsNullOrWhiteSpace(checkStoreProductId))
        {
            try
            {
                var checkUrl = $"https://xccs.xboxlive.com/lists/devices?queryCurrentDevice=false&includeStorageDevices=false&oneStoreProductIds={Uri.EscapeDataString(checkStoreProductId.Trim())}";
                using var creq = new HttpRequestMessage(HttpMethod.Get, checkUrl);
                creq.Headers.TryAddWithoutValidation("Authorization", xauth);
                creq.Headers.Add("x-xbl-contract-version", "4");
                creq.Headers.Add("skillplatform", "RemoteManagement");
                creq.Headers.Add("Accept", "application/json");
                using var cresp = await _http.SendAsync(creq, ct);
                if (cresp.IsSuccessStatusCode)
                {
                    var cjson = await cresp.Content.ReadAsStringAsync(ct);
                    using var cdoc = JsonDocument.Parse(cjson);
                    if (cdoc.RootElement.TryGetProperty("result", out var carr) && carr.ValueKind == JsonValueKind.Array)
                    {
                        var installedOnIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var entry in carr.EnumerateArray())
                        {
                            string devId = "";
                            if (entry.TryGetProperty("device", out var devEl) && devEl.ValueKind == JsonValueKind.Object)
                                devId = GetString(devEl, "id", "");
                            else
                                devId = GetString(entry, "id", "");

                            bool hasPkgs = !entry.TryGetProperty("packages", out var pkgsEl) ||
                                           (pkgsEl.ValueKind == JsonValueKind.Array && pkgsEl.GetArrayLength() > 0);
                            if (!string.IsNullOrWhiteSpace(devId) && hasPkgs)
                                installedOnIds.Add(devId);
                        }
                        foreach (var c in consoles)
                        {
                            if (installedOnIds.Contains(c.Id))
                                c.IsGameInstalled = true;
                        }
                    }
                }
            }
            catch { }
        }

        return consoles;
    }

    /// <summary>
    /// Pushes a remote game install command to a linked Xbox console via official XCCS Shell/InstallPackages,
    /// mirroring the Xbox iOS/Android app "Download to console" button.
    /// </summary>
    public async Task<RemoteInstallResultDto> RemoteInstallToConsoleAsync(
        string xauth, string deviceId, string storeProductId, string? storageDeviceId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new InvalidOperationException("缺少目标 Xbox 主机 ID。");
        if (string.IsNullOrWhiteSpace(storeProductId))
            throw new InvalidOperationException("该游戏暂无对应的微软商店 ProductId，无法推送下载。");

        var firstParam = new Dictionary<string, string>
        {
            ["bigCatIdList"] = storeProductId.Trim().ToUpperInvariant()
        };
        if (!string.IsNullOrWhiteSpace(storageDeviceId))
        {
            firstParam["storageDeviceId"] = storageDeviceId.Trim();
        }

        var payload = new
        {
            destination = "Xbox",
            type = "Shell",
            command = "InstallPackages",
            sessionId = Guid.NewGuid().ToString(),
            sourceId = "com.microsoft.xboxone.smartglass",
            parameters = new object[]
            {
                firstParam,
                new Dictionary<string, string> { ["installEvents"] = "true" }
            },
            linkedXboxId = deviceId.Trim()
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://xccs.xboxlive.com/commands")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Authorization", xauth);
        req.Headers.Add("x-xbl-contract-version", "4");
        req.Headers.Add("skillplatform", "RemoteManagement");
        req.Headers.Add("Accept", "application/json");

        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            throw new XboxUnauthorizedException($"Xbox 主机远程指令鉴权失败 ({(int)resp.StatusCode})。");

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("无法连接到目标主机（404）。请确认主机已开启「远程功能」且电源模式设为「睡眠（待机）」而非完全关机。");
            throw new InvalidOperationException($"推送下载指令失败 (HTTP {(int)resp.StatusCode})：{body}");
        }

        string opId = "";
        string errCode = "";
        string errMsg = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            opId = GetString(doc.RootElement, "opId", "");
            if (doc.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object)
            {
                errCode = GetString(st, "errorCode", "");
                errMsg = GetString(st, "errorMessage", "");
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(errCode) &&
            !string.Equals(errCode, "OK", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"主机返回错误 ({errCode})：{(string.IsNullOrWhiteSpace(errMsg) ? "请确认主机已开启远程功能并处于开机或睡眠状态。" : errMsg)}");
        }

        // Brief poll on /opStatus to confirm whether the console accepted the download queue immediately
        if (!string.IsNullOrWhiteSpace(opId))
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(1000, ct);
                try
                {
                    using var opReq = new HttpRequestMessage(HttpMethod.Get, "https://xccs.xboxlive.com/opStatus");
                    opReq.Headers.TryAddWithoutValidation("Authorization", xauth);
                    opReq.Headers.Add("x-xbl-contract-version", "2");
                    opReq.Headers.Add("skillplatform", "RemoteManagement");
                    opReq.Headers.Add("x-xbl-opid", opId);
                    opReq.Headers.Add("x-xbl-deviceid", deviceId.Trim());
                    opReq.Headers.Add("Accept", "application/json");
                    using var opResp = await _http.SendAsync(opReq, ct);
                    if (!opResp.IsSuccessStatusCode) continue;
                    var opText = await opResp.Content.ReadAsStringAsync(ct);
                    using var opDoc = JsonDocument.Parse(opText);
                    var opStatus = GetString(opDoc.RootElement, "operationStatus", "");
                    bool succeeded = GetBool(opDoc.RootElement, "succeeded");
                    if (succeeded)
                    {
                        return new RemoteInstallResultDto
                        {
                            Ok = true,
                            OperationId = opId,
                            Status = "Succeeded",
                            Message = "主机已确认接收下载任务，正在后台队列下载中！"
                        };
                    }
                    if (string.Equals(opStatus, "Error", StringComparison.OrdinalIgnoreCase))
                    {
                        string opErr = opDoc.RootElement.TryGetProperty("status", out var ost) ? GetString(ost, "errorMessage", "") : "";
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(opErr)
                            ? "主机拒绝了远程下载指令，请检查主机剩余存储空间或远程功能权限。"
                            : $"主机执行失败：{opErr}");
                    }
                }
                catch (InvalidOperationException) { throw; }
                catch { }
            }
        }

        return new RemoteInstallResultDto
        {
            Ok = true,
            OperationId = opId,
            Status = "Queued",
            Message = "远程下载指令已发送至主机！若主机处于睡眠模式，将在数秒内自动唤醒并开始下载。"
        };
    }

    private static string FormatConsoleTypeDisplay(string raw) => raw switch
    {
        "XboxSeriesX" => "Xbox Series X",
        "XboxSeriesS" => "Xbox Series S",
        "XboxOneX" => "Xbox One X",
        "XboxOneS" => "Xbox One S",
        "XboxOneSDigital" => "Xbox One S Digital",
        "XboxOne" => "Xbox One",
        _ => string.IsNullOrWhiteSpace(raw) ? "Xbox Console" : raw
    };

    private static long GetLong(JsonElement obj, string prop)
    {
        if (obj.TryGetProperty(prop, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
            if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out long sv)) return sv;
        }
        return 0;
    }

    public async Task<Dictionary<string, string>> FetchStoreProductKindsAsync(
        IEnumerable<string> productIds, CancellationToken ct = default)
    {
        var ids = productIds
            .Select(p => p.Trim().ToUpperInvariant())
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct()
            .ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return map;

        const int batchSize = 20;
        var batches = new List<List<string>>();
        for (int i = 0; i < ids.Count; i += batchSize)
            batches.Add(ids.GetRange(i, Math.Min(batchSize, ids.Count - i)));

        using var gate = new SemaphoreSlim(12, 12);
        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var joined = string.Join(",", batch);
                var url = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={joined}&market=US&languages=en-US&fieldsTemplate=Browse";
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                batchCts.CancelAfter(TimeSpan.FromSeconds(15));
                using var doc = await TryGetPublicJsonAsync(url, batchCts.Token);
                if (doc == null || !doc.RootElement.TryGetProperty("Products", out var prods) || prods.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var p in prods.EnumerateArray())
                {
                    var pid = GetString(p, "ProductId", "").ToUpperInvariant();
                    var kind = GetString(p, "ProductKind", "");
                    if (!string.IsNullOrEmpty(pid) && !string.IsNullOrEmpty(kind))
                    {
                        lock (map)
                        {
                            map[pid] = kind;
                        }
                    }
                }
            }
            catch { }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return map;
    }

    private static CatalogParsedProduct ParseCatalogProduct(JsonElement p, string pid, string zhTitleOverride)
    {
        var parsed = new CatalogParsedProduct
        {
            ProductId = pid,
            ProductKind = GetString(p, "ProductKind", "")
        };

        if (p.TryGetProperty("LocalizedProperties", out var lps) && lps.ValueKind == JsonValueKind.Array && lps.GetArrayLength() > 0)
        {
            var lp = lps[0];
            parsed.NameEn = GetString(lp, "ProductTitle", "");
            parsed.NameZh = !string.IsNullOrWhiteSpace(zhTitleOverride) ? zhTitleOverride : parsed.NameEn;

            if (lp.TryGetProperty("Images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
            {
                var preferredPurposes = new[] { "BoxArt", "Tile", "Poster", "BrandedKeyArt", "Logo" };
                foreach (var purpose in preferredPurposes)
                {
                    string bestUrl = "";
                    int bestW = -1;
                    foreach (var img in imgs.EnumerateArray())
                    {
                        if (!string.Equals(GetString(img, "ImagePurpose", ""), purpose, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var u = GetString(img, "Uri", "");
                        int w = GetInt(img, "Width");
                        if (!string.IsNullOrWhiteSpace(u) && w >= bestW)
                        {
                            bestW = w;
                            bestUrl = u;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(bestUrl))
                    {
                        if (bestUrl.StartsWith("//")) bestUrl = "https:" + bestUrl;
                        if (bestUrl.Contains("store-images.s-microsoft.com", StringComparison.OrdinalIgnoreCase) && !bestUrl.Contains('?'))
                            bestUrl += "?w=320&h=320&format=jpg";
                        parsed.DisplayImage = bestUrl;
                        break;
                    }
                }
            }
        }

        // Extract XboxTitleId from AlternateIds if available
        if (p.TryGetProperty("AlternateIds", out var altIds) && altIds.ValueKind == JsonValueKind.Array)
        {
            foreach (var aid in altIds.EnumerateArray())
            {
                var idType = GetString(aid, "IdType", "");
                if (string.Equals(idType, "XboxTitleId", StringComparison.OrdinalIgnoreCase))
                {
                    var val = GetString(aid, "Value", "").Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        // Handle decimal or hex TitleId cleanly
                        if (ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong decVal))
                            parsed.XboxTitleId = decVal.ToString(CultureInfo.InvariantCulture);
                        else if (uint.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hexVal))
                            parsed.XboxTitleId = hexVal.ToString(CultureInfo.InvariantCulture);
                        break;
                    }
                }
            }
        }

        string propPfn = "";
        if (p.TryGetProperty("Properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            parsed.IsDemo = GetBool(props, "IsDemo");
            propPfn = GetString(props, "PackageFamilyName", "");
        }

        bool hasPc = false;
        bool hasXbox = false;
        string pcPfn = "";

        if (p.TryGetProperty("DisplaySkuAvailabilities", out var skus) && skus.ValueKind == JsonValueKind.Array)
        {
            foreach (var sa in skus.EnumerateArray())
            {
                if (!sa.TryGetProperty("Sku", out var sku) || !sku.TryGetProperty("Properties", out var sp))
                    continue;

                if (GetBool(sp, "XboxXPA")) parsed.IsPlayAnywhere = true;

                if (sp.TryGetProperty("BundledSkus", out var bskus) && bskus.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bs in bskus.EnumerateArray())
                    {
                        var bid = GetString(bs, "BigId", "").ToUpperInvariant();
                        if (!string.IsNullOrWhiteSpace(bid) && !parsed.BundledIds.Contains(bid))
                            parsed.BundledIds.Add(bid);
                    }
                }

                if (sp.TryGetProperty("Packages", out var pkgs) && pkgs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pkg in pkgs.EnumerateArray())
                    {
                        parsed.HasPackages = true;
                        var pkgPfn = GetString(pkg, "PackageFamilyName", "");
                        bool pkgIsPc = false;
                        if (pkg.TryGetProperty("PlatformDependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var dep in deps.EnumerateArray())
                            {
                                var pn = GetString(dep, "PlatformName", "");
                                if (pn.Equals("Windows.Desktop", StringComparison.OrdinalIgnoreCase) ||
                                    pn.Equals("Windows.Universal", StringComparison.OrdinalIgnoreCase))
                                {
                                    hasPc = true;
                                    pkgIsPc = true;
                                }
                                else if (pn.Equals("Windows.Xbox", StringComparison.OrdinalIgnoreCase))
                                {
                                    hasXbox = true;
                                }
                            }
                        }
                        if (pkgIsPc && !string.IsNullOrWhiteSpace(pkgPfn) && string.IsNullOrWhiteSpace(pcPfn))
                            pcPfn = pkgPfn;
                    }
                }
            }
        }

        parsed.Pfn = !string.IsNullOrWhiteSpace(pcPfn) ? pcPfn : propPfn;
        if (parsed.IsPlayAnywhere)
        {
            hasPc = true;
            hasXbox = true;
        }
        if (hasPc) parsed.Devices.Add("PC");
        if (hasXbox) parsed.Devices.Add("XboxSeries");
        if (parsed.Devices.Count == 0) parsed.Devices.Add("XboxOne");

        return parsed;
    }

    private async Task<Dictionary<string, (string TitleId, int TotalGamerscore, int TotalAchievements)>> ResolveTitlesByPfnBatchAsync(
        string xauth, string xuid, List<string> pfns, Action<int, int>? onProgress, CancellationToken ct)
    {
        var map = new Dictionary<string, (string, int, int)>(StringComparer.OrdinalIgnoreCase);
        const int batchSize = 50;
        var url = $"https://titlehub.xboxlive.com/users/xuid({xuid})/titles/batch/decoration/Achievement,detail";

        var chunks = new List<List<string>>();
        for (int i = 0; i < pfns.Count; i += batchSize)
            chunks.Add(pfns.GetRange(i, Math.Min(batchSize, pfns.Count - i)));

        int doneCount = 0;
        using var gate = new SemaphoreSlim(6, 6);
        var tasks = chunks.Select(async chunk =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(15));

                var body = JsonSerializer.Serialize(new { pfns = chunk });
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                req.Headers.TryAddWithoutValidation("Authorization", xauth);
                req.Headers.Add("x-xbl-contract-version", "2");
                req.Headers.Add("Accept", "application/json");
                req.Headers.Add("Accept-Language", "en-US");

                using var resp = await _http.SendAsync(req, reqCts.Token);
                if (!resp.IsSuccessStatusCode) return;
                var json = await resp.Content.ReadAsStringAsync(reqCts.Token);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("titles", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var item in arr.EnumerateArray())
                {
                    var pfn = GetString(item, "pfn", "");
                    var tid = GetString(item, "titleId", "");
                    if (string.IsNullOrWhiteSpace(pfn) || string.IsNullOrWhiteSpace(tid)) continue;

                    int totG = 0, totAch = 0;
                    if (item.TryGetProperty("achievement", out var ach) && ach.ValueKind == JsonValueKind.Object)
                    {
                        totG = GetInt(ach, "totalGamerscore");
                        totAch = GetInt(ach, "totalAchievements");
                    }
                    lock (map)
                    {
                        map[pfn] = (tid, totG, totAch);
                    }
                }
            }
            catch { }
            finally
            {
                int now = Interlocked.Add(ref doneCount, chunk.Count);
                onProgress?.Invoke(Math.Min(now, pfns.Count), pfns.Count);
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return map;
    }

    private async Task<JsonDocument?> TryGetPublicJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var content = await resp.Content.ReadAsStringAsync(ct);
            return JsonDocument.Parse(content);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Fetches achievements for a title in both en-US and zh-CN in parallel, merging them into
    /// bilingual CachedAchievement entries. Automatically supports both OneCore (Xbox One/Series/PC)
    /// and legacy Xbox 360 titles, plus pagination.
    /// </summary>
    public async Task<List<CachedAchievement>> GetTitleAchievementsBilingualAsync(
        string xauth, string xuid, string titleId, bool isXbox360, CancellationToken ct = default)
    {
        var enTask = FetchSingleLanguageAchievementsAsync(xauth, xuid, titleId, isXbox360, "en-US", ct);
        var zhTask = TryFetchSingleLanguageAchievementsAsync(xauth, xuid, titleId, isXbox360, "zh-CN", ct);

        await Task.WhenAll((Task)enTask, zhTask);

        var enList = enTask.Result;
        var zhList = zhTask.Result;

        var zhMap = zhList?.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase)
                    ?? new Dictionary<string, RawAchievement>();

        var merged = new List<CachedAchievement>(enList.Count);
        foreach (var en in enList)
        {
            zhMap.TryGetValue(en.Id, out var zh);

            string nameZh = !string.IsNullOrWhiteSpace(zh?.Name) ? zh!.Name : en.Name;
            string descZh = !string.IsNullOrWhiteSpace(zh?.Description) ? zh!.Description : en.Description;
            string lockedZh = !string.IsNullOrWhiteSpace(zh?.LockedDescription) ? zh!.LockedDescription : en.LockedDescription;

            bool hasOfficialZh =
                ContainsCjk(nameZh) ||
                ContainsCjk(descZh) ||
                ContainsCjk(lockedZh) ||
                (!string.Equals(nameZh, en.Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(nameZh));

            merged.Add(new CachedAchievement
            {
                Id = en.Id,
                NameEn = en.Name,
                DescriptionEn = en.Description,
                LockedDescriptionEn = en.LockedDescription,
                NameZh = nameZh,
                DescriptionZh = descZh,
                LockedDescriptionZh = lockedZh,
                HasOfficialZh = hasOfficialZh,
                IsMachineTranslatedZh = false,
                IsUnlocked = en.IsUnlocked,
                ProgressState = en.ProgressState,
                TimeUnlockedUtc = en.TimeUnlockedUtc,
                Gamerscore = en.Gamerscore,
                IsSecret = en.IsSecret,
                RarityPercentage = en.RarityPercentage,
                RarityCategory = en.RarityCategory,
                IconUrl = en.IconUrl,
                ProgressCurrent = en.ProgressCurrent,
                ProgressTarget = en.ProgressTarget
            });
        }

        return merged;
    }

    /// <summary>
    /// Optional on-demand machine translation (Free Auto / DeepL / OpenAI-Compatible)
    /// for games that do not provide official Chinese Xbox Live achievement metadata.
    /// Automatically detects and backfills partially translated cached entries too.
    /// </summary>
    public async Task<int> MachineTranslateMissingChineseAsync(
        List<CachedAchievement> achievements,
        TranslatorConfig? config = null,
        CancellationToken ct = default)
    {
        var targets = achievements
            .Where(NeedsChineseTranslation)
            .ToList();

        if (targets.Count == 0) return 0;

        var cfg = config ?? new TranslatorConfig();
        if (string.Equals(cfg.Provider, "deepl", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                throw new InvalidOperationException("请先在「设置 → 自动翻译引擎」中填入 DeepL API Key。");
            return await TranslateViaDeepLAsync(targets, cfg, ct);
        }

        if (string.Equals(cfg.Provider, "openai_compat", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                throw new InvalidOperationException("请先在「设置 → 自动翻译引擎」中填入 OpenAI 兼容接口 API Key。");
            return await TranslateViaOpenAiCompatAsync(targets, cfg, ct);
        }

        // 1. Collect all unique English texts that actually need Chinese translation (deduplicated!)
        var uniqueTexts = new List<string>();
        var uniqueSet = new HashSet<string>(StringComparer.Ordinal);
        void AddIfNeeded(string? en, string? zh, bool forceIfNeverTranslated)
        {
            var cleaned = CleanSingleLine(en ?? "");
            if (cleaned == "-" || !HasAsciiLetters(cleaned)) return;
            if (!forceIfNeverTranslated && !IsUntranslatedText(cleaned, zh)) return;
            if (uniqueSet.Add(cleaned))
            {
                uniqueTexts.Add(cleaned);
            }
        }

        foreach (var a in targets)
        {
            bool never = !a.IsMachineTranslatedZh;
            AddIfNeeded(a.NameEn, a.NameZh, never);
            var mainDesc = !string.IsNullOrWhiteSpace(a.DescriptionEn) ? a.DescriptionEn : a.LockedDescriptionEn;
            var mainDescZh = !string.IsNullOrWhiteSpace(a.DescriptionZh) ? a.DescriptionZh : a.LockedDescriptionZh;
            AddIfNeeded(mainDesc, mainDescZh, never);

            if (!string.IsNullOrWhiteSpace(a.LockedDescriptionEn) &&
                !string.Equals(CleanSingleLine(a.LockedDescriptionEn), CleanSingleLine(mainDesc), StringComparison.OrdinalIgnoreCase))
            {
                AddIfNeeded(a.LockedDescriptionEn, a.LockedDescriptionZh, never);
            }
        }

        var translatedMap = new Dictionary<string, string>(StringComparer.Ordinal);

        // 2. Primary fast batch engine: Microsoft Edge Translator (native JSON array batching,
        //    directly accessible in mainland China & globally, finishes 30-50 strings in ~1-2s).
        if (!IsEdgeCircuitOpen())
        {
            var edgeBatches = BuildTranslationChunks(uniqueTexts, maxItems: 35, maxChars: 3600);
            for (int b = 0; b < edgeBatches.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = edgeBatches[b];
                var batchOut = await TranslateBatchViaEdgeAsync(chunk, ct);
                if (batchOut.Count == 0 && b == 0)
                {
                    // Edge endpoint unavailable on this network; short-circuit straight to Google/MyMemory
                    RecordEdgeFailure();
                    break;
                }
                foreach (var kv in batchOut)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        translatedMap[kv.Key] = kv.Value;
                    }
                }
            }
        }

        // 3. Secondary batch fallback: Google GTX POST (6s timeout + circuit breaker so blocked networks never hang)
        var remainingAfterEdge = uniqueTexts.Where(s => !translatedMap.ContainsKey(s)).ToList();
        if (remainingAfterEdge.Count > 0 && !IsGoogleCircuitOpen())
        {
            var batches = BuildTranslationChunks(remainingAfterEdge, maxItems: 12, maxChars: 1100);
            for (int b = 0; b < batches.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                if (IsGoogleCircuitOpen()) break;
                if (b > 0)
                {
                    await Task.Delay(120, ct);
                }

                var chunk = batches[b];
                var batchOut = await TranslateIndexedBatchEnToZhAsync(chunk, ct);
                foreach (var kv in batchOut)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        translatedMap[kv.Key] = kv.Value;
                    }
                }
            }
        }

        // 4. Fast bounded gap-fill pass (max 3 concurrent, never stalls)
        var missed = uniqueTexts.Where(s => !translatedMap.ContainsKey(s)).ToList();
        if (missed.Count > 0)
        {
            using var gate = new SemaphoreSlim(3, 3);
            var gapTasks = missed.Take(20).Select(async text =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var single = await TranslateSingleEnToZhWithFallbackAsync(text, ct);
                    if (!string.IsNullOrWhiteSpace(single))
                    {
                        lock (translatedMap)
                        {
                            translatedMap[text] = single.Trim();
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();
            await Task.WhenAll(gapTasks);
        }

        // 4. Apply translations back cleanly and mark IsMachineTranslatedZh ONLY when complete
        int translatedCount = 0;
        foreach (var a in targets)
        {
            bool changed = false;

            var nameKey = CleanSingleLine(a.NameEn);
            if (translatedMap.TryGetValue(nameKey, out var nameZh) && !string.IsNullOrWhiteSpace(nameZh))
            {
                a.NameZh = nameZh;
                changed = true;
            }

            var mainDesc = !string.IsNullOrWhiteSpace(a.DescriptionEn) ? a.DescriptionEn : a.LockedDescriptionEn;
            var mainDescKey = CleanSingleLine(mainDesc);
            if (translatedMap.TryGetValue(mainDescKey, out var descZh) && !string.IsNullOrWhiteSpace(descZh))
            {
                a.DescriptionZh = descZh;
                if (string.IsNullOrWhiteSpace(a.LockedDescriptionEn) ||
                    string.Equals(CleanSingleLine(a.LockedDescriptionEn), mainDescKey, StringComparison.OrdinalIgnoreCase))
                {
                    a.LockedDescriptionZh = descZh;
                }
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(a.LockedDescriptionEn))
            {
                var lockedKey = CleanSingleLine(a.LockedDescriptionEn);
                if (translatedMap.TryGetValue(lockedKey, out var lockedZh) && !string.IsNullOrWhiteSpace(lockedZh))
                {
                    a.LockedDescriptionZh = lockedZh;
                    if (string.IsNullOrWhiteSpace(a.DescriptionZh))
                        a.DescriptionZh = lockedZh;
                    changed = true;
                }
            }

            // Only mark complete if we didn't leave an English description completely untranslated
            bool descStillMissing = NeedsDescriptionTranslation(a);
            if (changed && !descStillMissing)
            {
                a.IsMachineTranslatedZh = true;
                translatedCount++;
            }
            else if (changed)
            {
                translatedCount++;
            }
        }

        return translatedCount;
    }

    private static bool HasAsciiLetters(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        int count = 0;
        foreach (char c in s)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                count++;
                if (count >= 2) return true;
            }
        }
        return false;
    }

    private static bool IsUntranslatedText(string? en, string? zh)
    {
        var cleanEn = CleanSingleLine(en ?? "");
        if (cleanEn == "-" || !HasAsciiLetters(cleanEn)) return false;
        if (string.IsNullOrWhiteSpace(zh)) return true;
        var cleanZh = CleanSingleLine(zh);
        return string.Equals(cleanEn, cleanZh, StringComparison.OrdinalIgnoreCase);
    }

    private static bool NeedsDescriptionTranslation(CachedAchievement a)
    {
        var enDesc = !string.IsNullOrWhiteSpace(a.DescriptionEn) ? a.DescriptionEn : a.LockedDescriptionEn;
        var zhDesc = !string.IsNullOrWhiteSpace(a.DescriptionZh) ? a.DescriptionZh : a.LockedDescriptionZh;
        if (IsUntranslatedText(enDesc, zhDesc)) return true;
        if (!string.IsNullOrWhiteSpace(a.LockedDescriptionEn) && IsUntranslatedText(a.LockedDescriptionEn, a.LockedDescriptionZh))
            return true;
        return false;
    }

    private static bool NeedsChineseTranslation(CachedAchievement a)
    {
        if (a.HasOfficialZh) return false;
        if (!a.IsMachineTranslatedZh) return true;
        if (NeedsDescriptionTranslation(a)) return true;
        if (string.IsNullOrWhiteSpace(a.NameZh) && HasAsciiLetters(a.NameEn)) return true;
        return false;
    }

    private static List<List<string>> BuildTranslationChunks(List<string> items, int maxItems, int maxChars)
    {
        var chunks = new List<List<string>>();
        var cur = new List<string>();
        int curChars = 0;

        foreach (var item in items)
        {
            int itemLen = item.Length + 8;
            if (cur.Count > 0 && (cur.Count >= maxItems || curChars + itemLen > maxChars))
            {
                chunks.Add(cur);
                cur = new List<string>();
                curChars = 0;
            }
            cur.Add(item);
            curChars += itemLen;
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }

    private async Task<Dictionary<string, string>> TranslateIndexedBatchEnToZhAsync(List<string> chunk, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (chunk.Count == 0) return result;

        var sb = new StringBuilder();
        for (int i = 0; i < chunk.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append('[').Append(i).Append("] ").Append(chunk[i]);
        }

        var translated = await PostGoogleTranslateEnToZhAsync(sb.ToString(), ct);
        if (string.IsNullOrWhiteSpace(translated)) return result;

        // Parse indexed markers [0] ... [1] ... resiliently even if newlines shift or brackets become full-width 【0】
        var matches = Regex.Matches(translated, @"(?:\[|【)\s*(\d+)\s*(?:\]|】)\s*");
        if (matches.Count > 0)
        {
            for (int m = 0; m < matches.Count; m++)
            {
                if (!int.TryParse(matches[m].Groups[1].Value, out int idx)) continue;
                if (idx < 0 || idx >= chunk.Count) continue;

                int start = matches[m].Index + matches[m].Length;
                int end = (m + 1 < matches.Count) ? matches[m + 1].Index : translated.Length;
                string seg = translated[start..end].Trim();
                if (!string.IsNullOrWhiteSpace(seg))
                {
                    result[chunk[idx]] = seg;
                }
            }
            return result;
        }

        // Secondary line-count alignment fallback if engine stripped all markers
        var lines = translated.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == chunk.Count)
        {
            for (int i = 0; i < chunk.Count; i++)
            {
                var cleaned = lines[i].Trim();
                if (!string.IsNullOrWhiteSpace(cleaned))
                    result[chunk[i]] = cleaned;
            }
        }
        return result;
    }

    private async Task<int> TranslateViaDeepLAsync(List<CachedAchievement> targets, TranslatorConfig cfg, CancellationToken ct)
    {
        bool isFreeKey = cfg.ApiKey.Trim().EndsWith(":fx", StringComparison.OrdinalIgnoreCase);
        string endpoint = isFreeKey
            ? "https://api-free.deepl.com/v2/translate"
            : "https://api.deepl.com/v2/translate";
        string targetLang = string.IsNullOrWhiteSpace(cfg.TargetLang) || cfg.TargetLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "ZH"
            : cfg.TargetLang.ToUpperInvariant();

        int translatedCount = 0;
        const int batchSize = 20;

        for (int i = 0; i < targets.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = targets.Skip(i).Take(batchSize).ToList();
            var texts = new List<string>(batch.Count * 2);
            foreach (var a in batch)
            {
                texts.Add(CleanSingleLine(a.NameEn));
                var desc = !string.IsNullOrWhiteSpace(a.DescriptionEn) ? a.DescriptionEn : a.LockedDescriptionEn;
                texts.Add(CleanSingleLine(desc));
            }

            var bodyObj = new { text = texts, target_lang = targetLang };
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {cfg.ApiKey.Trim()}");
            req.Content = new StringContent(JsonSerializer.Serialize(bodyObj), Encoding.UTF8, "application/json");

            using var resp = await _translateHttp.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"DeepL 翻译请求失败 (HTTP {(int)resp.StatusCode})");

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("translations", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var outTexts = arr.EnumerateArray().Select(e => GetString(e, "text", "")).ToList();
                for (int j = 0; j < batch.Count && j * 2 + 1 < outTexts.Count; j++)
                {
                    var n = outTexts[j * 2].Trim();
                    var d = outTexts[j * 2 + 1].Trim();
                    if (!string.IsNullOrWhiteSpace(n) && n != "-") batch[j].NameZh = n;
                    if (!string.IsNullOrWhiteSpace(d) && d != "-")
                    {
                        batch[j].DescriptionZh = d;
                        batch[j].LockedDescriptionZh = d;
                    }
                    batch[j].IsMachineTranslatedZh = true;
                    translatedCount++;
                }
            }
        }

        return translatedCount;
    }

    private async Task<int> TranslateViaOpenAiCompatAsync(List<CachedAchievement> targets, TranslatorConfig cfg, CancellationToken ct)
    {
        string baseUrl = string.IsNullOrWhiteSpace(cfg.BaseUrl) ? "https://api.openai.com/v1" : cfg.BaseUrl.TrimEnd('/');
        string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";
        string model = string.IsNullOrWhiteSpace(cfg.Model) ? "gpt-4o-mini" : cfg.Model.Trim();

        int translatedCount = 0;
        const int batchSize = 20;

        for (int i = 0; i < targets.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = targets.Skip(i).Take(batchSize).ToList();
            var itemsPayload = batch.Select((a, idx) => new
            {
                i = idx,
                n = CleanSingleLine(a.NameEn),
                d = CleanSingleLine(!string.IsNullOrWhiteSpace(a.DescriptionEn) ? a.DescriptionEn : a.LockedDescriptionEn)
            }).ToArray();

            var reqBody = new
            {
                model,
                temperature = 0.2,
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "Translate Xbox video game achievements into natural Simplified Chinese. Return ONLY a JSON array matching input indices: [{\"i\":0,\"n\":\"中文名\",\"d\":\"中文说明\"}]. Keep game terminology accurate."
                    },
                    new
                    {
                        role = "user",
                        content = JsonSerializer.Serialize(itemsPayload)
                    }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {cfg.ApiKey.Trim()}");
            req.Content = new StringContent(JsonSerializer.Serialize(reqBody), Encoding.UTF8, "application/json");

            using var resp = await _translateHttp.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"OpenAI 兼容接口翻译失败 (HTTP {(int)resp.StatusCode})");

            using var doc = JsonDocument.Parse(raw);
            string content = "";
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg))
            {
                content = GetString(msg, "content", "");
            }

            var jsonMatch = Regex.Match(content, @"\[[\s\S]*\]");
            if (!jsonMatch.Success) continue;

            using var arrDoc = JsonDocument.Parse(jsonMatch.Value);
            if (arrDoc.RootElement.ValueKind != JsonValueKind.Array) continue;

            foreach (var item in arrDoc.RootElement.EnumerateArray())
            {
                int idx = GetInt(item, "i", -1);
                if (idx < 0 || idx >= batch.Count) continue;
                var n = GetString(item, "n", "").Trim();
                var d = GetString(item, "d", "").Trim();
                if (!string.IsNullOrWhiteSpace(n) && n != "-") batch[idx].NameZh = n;
                if (!string.IsNullOrWhiteSpace(d) && d != "-")
                {
                    batch[idx].DescriptionZh = d;
                    batch[idx].LockedDescriptionZh = d;
                }
                batch[idx].IsMachineTranslatedZh = true;
                translatedCount++;
            }
        }

        return translatedCount;
    }

    private static bool IsEdgeCircuitOpen()
        => DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _edgeBlockedUntilTicks);

    private static void RecordEdgeFailure()
        => Interlocked.Exchange(ref _edgeBlockedUntilTicks, DateTimeOffset.UtcNow.AddMinutes(3).UtcTicks);

    private static bool IsGoogleCircuitOpen()
        => DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _googleBlockedUntilTicks);

    private static void RecordGoogleFailure()
    {
        if (Interlocked.Increment(ref _googleConsecutiveFailures) >= 2)
        {
            Interlocked.Exchange(ref _googleBlockedUntilTicks, DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks);
        }
    }

    private static void RecordGoogleSuccess()
    {
        Interlocked.Exchange(ref _googleConsecutiveFailures, 0);
        Interlocked.Exchange(ref _googleBlockedUntilTicks, 0);
    }

    private async Task<string?> GetEdgeTranslateTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_edgeTranslateToken) && DateTimeOffset.UtcNow < _edgeTokenExpiresUtc)
        {
            return _edgeTranslateToken;
        }

        await _edgeTokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_edgeTranslateToken) && DateTimeOffset.UtcNow < _edgeTokenExpiresUtc)
            {
                return _edgeTranslateToken;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://edge.microsoft.com/translate/auth");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
            using var resp = await _translateHttp.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var token = (await resp.Content.ReadAsStringAsync(cts.Token)).Trim();
            if (string.IsNullOrWhiteSpace(token)) return null;

            _edgeTranslateToken = token;
            _edgeTokenExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(8);
            return token;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
        finally
        {
            _edgeTokenLock.Release();
        }
    }

    private async Task<Dictionary<string, string>> TranslateBatchViaEdgeAsync(List<string> chunk, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (chunk.Count == 0) return result;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetEdgeTranslateTokenAsync(forceRefresh: attempt > 0, ct);
            if (string.IsNullOrWhiteSpace(token)) return result;

            try
            {
                var payload = chunk.Select(text => new { Text = text }).ToArray();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));

                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    "https://api-edge.cognitive.microsofttranslator.com/translate?from=en&to=zh-CHS&api-version=3.0&includeSentenceLength=false");
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var resp = await _translateHttp.SendAsync(req, cts.Token);
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    if (attempt == 0) continue;
                    return result;
                }
                if (!resp.IsSuccessStatusCode) return result;

                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

                int i = 0;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (i >= chunk.Count) break;
                    if (item.TryGetProperty("translations", out var trArr) &&
                        trArr.ValueKind == JsonValueKind.Array &&
                        trArr.GetArrayLength() > 0)
                    {
                        var val = GetString(trArr[0], "text", "").Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            result[chunk[i]] = val;
                        }
                    }
                    i++;
                }
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return result;
            }
        }

        return result;
    }

    private async Task<string?> PostGoogleTranslateEnToZhAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (IsGoogleCircuitOpen()) return null;

        var endpoints = new[]
        {
            "https://translate.googleapis.com/translate_a/single?client=gtx&sl=en&tl=zh-CN&dt=t",
            "https://translate.google.com/translate_a/single?client=gtx&sl=en&tl=zh-CN&dt=t"
        };

        foreach (var endpoint in endpoints)
        {
            if (IsGoogleCircuitOpen()) return null;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(6));

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                req.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("q", text)
                });

                using var resp = await _translateHttp.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    RecordGoogleFailure();
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                    continue;

                var sb = new StringBuilder();
                var segments = doc.RootElement[0];
                if (segments.ValueKind == JsonValueKind.Array)
                {
                    foreach (var seg in segments.EnumerateArray())
                    {
                        if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0)
                        {
                            sb.Append(seg[0].GetString());
                        }
                    }
                }
                var res = sb.ToString();
                if (!string.IsNullOrWhiteSpace(res))
                {
                    RecordGoogleSuccess();
                    return res;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                RecordGoogleFailure();
            }
        }

        return null;
    }

    private async Task<string?> TranslateSingleEnToZhWithFallbackAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        if (!IsGoogleCircuitOpen())
        {
            var gRes = await PostGoogleTranslateEnToZhAsync(text, ct);
            if (!string.IsNullOrWhiteSpace(gRes))
                return gRes.Trim();
        }

        // Fast fallback to MyMemory free API (5s timeout so it never hangs)
        if (text.Length <= 480)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                var fbUrl = "https://api.mymemory.translated.net/get?langpair=en|zh-CN&q=" + Uri.EscapeDataString(text);
                using var fbResp = await _translateHttp.GetAsync(fbUrl, cts.Token);
                if (fbResp.IsSuccessStatusCode)
                {
                    var fbJson = await fbResp.Content.ReadAsStringAsync(cts.Token);
                    using var fbDoc = JsonDocument.Parse(fbJson);
                    if (fbDoc.RootElement.TryGetProperty("responseData", out var rd) &&
                        rd.TryGetProperty("translatedText", out var tt))
                    {
                        var val = tt.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val) && !val.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
                            return val;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return null;
    }

    private static string CleanSingleLine(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "-";
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private async Task<List<RawAchievement>?> TryFetchSingleLanguageAchievementsAsync(
        string xauth, string xuid, string titleId, bool isXbox360, string acceptLanguage, CancellationToken ct)
    {
        try
        {
            return await FetchSingleLanguageAchievementsAsync(xauth, xuid, titleId, isXbox360, acceptLanguage, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<RawAchievement>> FetchSingleLanguageAchievementsAsync(
        string xauth, string xuid, string titleId, bool isXbox360, string acceptLanguage, CancellationToken ct)
    {
        if (isXbox360)
        {
            var list360 = await Fetch360AchievementsAsync(xauth, xuid, titleId, acceptLanguage, ct);
            if (list360.Count > 0)
                return list360;
            // Some titles tagged as 360/Mobile actually use OneCore schema; fallback smoothly.
        }

        return await FetchOneCoreAchievementsAsync(xauth, xuid, titleId, acceptLanguage, ct);
    }

    private async Task<List<RawAchievement>> FetchOneCoreAchievementsAsync(
        string xauth, string xuid, string titleId, string acceptLanguage, CancellationToken ct)
    {
        var results = new List<RawAchievement>();
        string? continuationToken = null;
        int pageGuard = 0;

        do
        {
            pageGuard++;
            var url = $"https://achievements.xboxlive.com/users/xuid({xuid})/achievements?titleId={Uri.EscapeDataString(titleId)}&maxItems=1000";
            if (!string.IsNullOrWhiteSpace(continuationToken))
                url += "&continuationToken=" + Uri.EscapeDataString(continuationToken);

            using var doc = await GetJsonAsync(url, xauth, contractVersion: "4", acceptLanguage: acceptLanguage, ct);

            if (doc.RootElement.TryGetProperty("achievements", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var id = GetString(a, "id", "");
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var progressState = GetString(a, "progressState", "NotStarted");
                    bool isUnlocked = string.Equals(progressState, "Achieved", StringComparison.OrdinalIgnoreCase);

                    DateTimeOffset? timeUnlocked = null;
                    string? progCur = null;
                    string? progTarget = null;

                    if (a.TryGetProperty("progression", out var prog) && prog.ValueKind == JsonValueKind.Object)
                    {
                        var ts = GetString(prog, "timeUnlocked", "");
                        if (DateTimeOffset.TryParse(ts, out var parsed) && parsed.Year > 1900)
                        {
                            timeUnlocked = parsed;
                        }

                        if (prog.TryGetProperty("requirements", out var reqs) &&
                            reqs.ValueKind == JsonValueKind.Array &&
                            reqs.GetArrayLength() > 0)
                        {
                            var r = reqs[0];
                            var cur = GetString(r, "current", "");
                            var tgt = GetString(r, "target", "");
                            if (!string.IsNullOrWhiteSpace(tgt) && tgt != "0" && tgt != "1" && tgt != "100")
                            {
                                progCur = string.IsNullOrWhiteSpace(cur) ? "0" : cur;
                                progTarget = tgt;
                            }
                            else if (!string.IsNullOrWhiteSpace(cur) && !string.IsNullOrWhiteSpace(tgt) &&
                                     double.TryParse(cur, CultureInfo.InvariantCulture, out var cv) &&
                                     double.TryParse(tgt, CultureInfo.InvariantCulture, out var tv) &&
                                     cv > 0 && tv > 1 && cv < tv)
                            {
                                progCur = cur;
                                progTarget = tgt;
                            }
                        }
                    }

                    int gs = 0;
                    if (a.TryGetProperty("rewards", out var rewards) && rewards.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var rew in rewards.EnumerateArray())
                        {
                            if (string.Equals(GetString(rew, "type", ""), "Gamerscore", StringComparison.OrdinalIgnoreCase))
                            {
                                gs = ParseInt(GetString(rew, "value", "0"));
                                break;
                            }
                        }
                    }

                    double rarityPct = 0;
                    string rarityCat = "";
                    if (a.TryGetProperty("rarity", out var rarity) && rarity.ValueKind == JsonValueKind.Object)
                    {
                        rarityPct = GetDouble(rarity, "currentPercentage");
                        rarityCat = GetString(rarity, "currentCategory", "");
                    }

                    string iconUrl = "";
                    if (a.TryGetProperty("mediaAssets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            var u = GetString(asset, "url", "");
                            if (!string.IsNullOrWhiteSpace(u))
                            {
                                iconUrl = u;
                                if (string.Equals(GetString(asset, "type", ""), "Icon", StringComparison.OrdinalIgnoreCase))
                                    break;
                            }
                        }
                    }
                    if (iconUrl.Contains("store-images.s-microsoft.com", StringComparison.OrdinalIgnoreCase) &&
                        !iconUrl.Contains('?'))
                    {
                        iconUrl += "?w=128&h=128&format=jpg";
                    }

                    results.Add(new RawAchievement
                    {
                        Id = id,
                        Name = GetString(a, "name", "Unnamed Achievement"),
                        Description = GetString(a, "description", ""),
                        LockedDescription = GetString(a, "lockedDescription", ""),
                        IsUnlocked = isUnlocked,
                        ProgressState = progressState,
                        TimeUnlockedUtc = timeUnlocked,
                        Gamerscore = gs,
                        IsSecret = GetBool(a, "isSecret"),
                        RarityPercentage = rarityPct,
                        RarityCategory = rarityCat,
                        IconUrl = iconUrl,
                        ProgressCurrent = progCur,
                        ProgressTarget = progTarget
                    });
                }
            }

            continuationToken = null;
            if (doc.RootElement.TryGetProperty("pagingInfo", out var paging) && paging.ValueKind == JsonValueKind.Object)
            {
                continuationToken = GetString(paging, "continuationToken", "");
            }
        }
        while (!string.IsNullOrWhiteSpace(continuationToken) && pageGuard < 10);

        return results;
    }

    private async Task<List<RawAchievement>> Fetch360AchievementsAsync(
        string xauth, string xuid, string titleId, string acceptLanguage, CancellationToken ct)
    {
        var results = new List<RawAchievement>();
        var url = $"https://achievements.xboxlive.com/users/xuid({xuid})/titleachievements?titleId={Uri.EscapeDataString(titleId)}&maxItems=1000";

        using var doc = await TryGetJsonAsync(url, xauth, contractVersion: "3", acceptLanguage: acceptLanguage, ct)
                        ?? await TryGetJsonAsync(url, xauth, contractVersion: "1", acceptLanguage: acceptLanguage, ct);

        if (doc == null || !doc.RootElement.TryGetProperty("achievements", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return results;

        // Also fetch unlocked 360 achievements list to guarantee unlock timestamps/flags are accurate
        var unlockedMap = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        var unlockedUrl = $"https://achievements.xboxlive.com/users/xuid({xuid})/achievements?titleId={Uri.EscapeDataString(titleId)}&maxItems=1000";
        using var unlockedDoc = await TryGetJsonAsync(unlockedUrl, xauth, contractVersion: "1", acceptLanguage: acceptLanguage, ct);
        if (unlockedDoc != null &&
            unlockedDoc.RootElement.TryGetProperty("achievements", out var uArr) &&
            uArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ua in uArr.EnumerateArray())
            {
                var uid = GetString(ua, "id", "");
                if (string.IsNullOrWhiteSpace(uid)) continue;
                var ts = GetString(ua, "timeUnlocked", "");
                DateTimeOffset? parsedTs = DateTimeOffset.TryParse(ts, out var d) && d.Year > 1900 ? d : null;
                bool isU = GetBool(ua, "unlocked") || parsedTs.HasValue;
                if (isU) unlockedMap[uid] = parsedTs;
            }
        }

        foreach (var a in arr.EnumerateArray())
        {
            var id = GetString(a, "id", "");
            if (string.IsNullOrWhiteSpace(id)) continue;

            var ts = GetString(a, "timeUnlocked", "");
            DateTimeOffset? timeUnlocked = DateTimeOffset.TryParse(ts, out var d) && d.Year > 1900 ? d : null;
            bool isUnlocked = GetBool(a, "unlocked") || timeUnlocked.HasValue;

            if (!isUnlocked && unlockedMap.TryGetValue(id, out var mapTs))
            {
                isUnlocked = true;
                timeUnlocked ??= mapTs;
            }

            double rarityPct = 0;
            string rarityCat = "";
            if (a.TryGetProperty("rarity", out var rarity) && rarity.ValueKind == JsonValueKind.Object)
            {
                rarityPct = GetDouble(rarity, "currentPercentage");
                rarityCat = GetString(rarity, "currentCategory", "");
            }

            results.Add(new RawAchievement
            {
                Id = id,
                Name = GetString(a, "name", "Unnamed Achievement"),
                Description = GetString(a, "description", ""),
                LockedDescription = GetString(a, "lockedDescription", ""),
                IsUnlocked = isUnlocked,
                ProgressState = isUnlocked ? "Achieved" : "NotStarted",
                TimeUnlockedUtc = timeUnlocked,
                Gamerscore = GetInt(a, "gamerscore"),
                IsSecret = GetBool(a, "isSecret"),
                RarityPercentage = rarityPct,
                RarityCategory = rarityCat,
                IconUrl = ""
            });
        }

        return results;
    }

    private async Task<JsonDocument?> TryGetJsonAsync(
        string url, string xauth, string contractVersion, string acceptLanguage, CancellationToken ct)
    {
        try
        {
            return await GetJsonAsync(url, xauth, contractVersion, acceptLanguage, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonAsync(
        string url, string xauth, string contractVersion, string acceptLanguage, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", xauth);
        req.Headers.Add("x-xbl-contract-version", contractVersion);
        req.Headers.Add("Accept", "application/json");
        req.Headers.Add("Accept-Language", acceptLanguage);

        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new XboxUnauthorizedException("Xbox Live 登录已过期 (HTTP 401)。");

        var content = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Xbox API 请求失败 ({(int)resp.StatusCode}): {url}", null, resp.StatusCode);

        return JsonDocument.Parse(content);
    }

    private static bool ContainsCjk(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        }
        return false;
    }

    private static string GetString(JsonElement el, string prop, string fallback)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => fallback
        };
    }

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int si)) return si;
        return fallback;
    }

    private static double GetDouble(JsonElement el, string prop, double fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), CultureInfo.InvariantCulture, out double sd)) return sd;
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop, bool fallback = false)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        return fallback;
    }

    private static int ParseInt(string raw)
    {
        return int.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out int v) ? v : 0;
    }
}

public sealed class XboxUnauthorizedException : Exception
{
    public XboxUnauthorizedException(string message) : base(message) { }
}

public sealed class TitleHubRecord
{
    public string TitleId { get; set; } = "";
    public string Pfn { get; set; } = "";
    public string ServiceConfigId { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public List<string> Devices { get; set; } = new();
    public string MediaItemType { get; set; } = "";
    public bool IsXbox360 { get; set; }
    public DateTimeOffset LastTimePlayedUtc { get; set; }
    public int CurrentAchievements { get; set; }
    public int TotalAchievements { get; set; }
    public int CurrentGamerscore { get; set; }
    public int TotalGamerscore { get; set; }
    public double ProgressPercentage { get; set; }
}

public sealed class OwnedStoreSyncBatch
{
    public int TotalCollectionGameItems { get; set; }
    public Dictionary<string, int> AccountOwnedCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (List<string> Owners, DateTimeOffset Acquired)> OwnershipByProductId { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<OwnedStoreGameRecord> Records { get; set; } = new();
    public List<string> ProcessedProductIds { get; set; } = new();
}

public sealed class OwnedStoreGameRecord
{
    public string StoreProductId { get; set; } = "";
    public string TitleId { get; set; } = "";
    public string Pfn { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public List<string> Devices { get; set; } = new();
    public bool IsPlayAnywhere { get; set; }
    public bool IsGamesWithGold { get; set; }
    public DateTimeOffset AcquiredDateUtc { get; set; } = DateTimeOffset.MinValue;
    public List<string> OwnedByAccounts { get; set; } = new();
    public int TotalGamerscore { get; set; }
    public int TotalAchievements { get; set; }
}

internal sealed class CatalogParsedProduct
{
    public string ProductId { get; set; } = "";
    public string ProductKind { get; set; } = "";
    public string XboxTitleId { get; set; } = "";
    public string Pfn { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DisplayImage { get; set; } = "";
    public bool IsDemo { get; set; }
    public bool IsPlayAnywhere { get; set; }
    public bool HasPackages { get; set; }
    public List<string> Devices { get; set; } = new();
    public List<string> BundledIds { get; set; } = new();
}

internal sealed class RawAchievement
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string LockedDescription { get; set; } = "";
    public bool IsUnlocked { get; set; }
    public string ProgressState { get; set; } = "NotStarted";
    public DateTimeOffset? TimeUnlockedUtc { get; set; }
    public int Gamerscore { get; set; }
    public bool IsSecret { get; set; }
    public double RarityPercentage { get; set; }
    public string RarityCategory { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public string? ProgressCurrent { get; set; }
    public string? ProgressTarget { get; set; }
}
