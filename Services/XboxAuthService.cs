using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XboxAchievementHunter.Models;

namespace XboxAchievementHunter.Services;

public sealed class XboxAuthService
{
    public const string ClientId = "000000004424da1f"; // Official Xbox PC App public OAuth client ID
    public const string Scope = "service::user.auth.xboxlive.com::MBI_SSL";
    public const string RedirectUri = "https://login.live.com/oauth20_desktop.srf";
    public const string StoreClientId = "1f907974-e22b-4810-a9de-d9647380c97e"; // xbox.com client for Store Collections
    public const string StoreScope = "XboxLive.signin offline_access";
    public const string MarketplaceRelyingParty = "http://mp.microsoft.com/";
    private const string StoreDeviceCodeEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string StoreTokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string AuthorizeEndpoint = "https://login.live.com/oauth20_authorize.srf";
    private const string TokenEndpoint = "https://login.live.com/oauth20_token.srf";
    private const string DeviceAuthUrl = "https://device.auth.xboxlive.com/device/authenticate";
    private const string SisuAuthorizeUrl = "https://sisu.xboxlive.com/authorize";
    private const string UserAuthUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsAuthorizeUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string UserAgent = "XboxServicesAPI/2021.10.20211005.0 c";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _sessionPath;
    private readonly string _storeSessionPath;
    private readonly string _storeAccountsPath;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _authLock = new(1, 1);
    private readonly object _storeAccountsLock = new();
    private PersistedSession? _session;
    private List<StoreAccountEntry> _storeAccounts = new();
    private readonly Dictionary<string, (string XAuth, DateTimeOffset ExpiresUtc)> _marketplaceTokenCache = new(StringComparer.OrdinalIgnoreCase);

    public XboxAuthService(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        _sessionPath = Path.Combine(appDataDir, "session.dat");
        _storeSessionPath = Path.Combine(appDataDir, "store_session.dat");
        _storeAccountsPath = Path.Combine(appDataDir, "store_accounts.dat");
        _http = new HttpClient(new ResilientHttpHandler())
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _session = LoadSession();
        _storeAccounts = LoadStoreAccountsWithMigration();
    }

    public PersistedSession? CurrentSession => _session;
    public bool HasSession => _session != null && !string.IsNullOrWhiteSpace(_session.XAuthToken) && !string.IsNullOrWhiteSpace(_session.Xuid);
    public bool HasStoreCollectionsAuth
    {
        get
        {
            lock (_storeAccountsLock)
            {
                return _storeAccounts.Any(a => !string.IsNullOrWhiteSpace(a.RefreshToken));
            }
        }
    }

    private static bool IsPrimaryStoreAccount(StoreAccountEntry a, string primaryXuid) =>
        !string.IsNullOrWhiteSpace(primaryXuid) &&
        string.Equals(a.Xuid, primaryXuid, StringComparison.OrdinalIgnoreCase);

    private static bool IsEffectiveManualSyncOnly(StoreAccountEntry a, string primaryXuid) =>
        a.ManualSyncOnly ?? true;

    public List<StoreAccountDto> GetStoreAccountDtos()
    {
        var primaryXuid = _session?.Xuid ?? "";
        lock (_storeAccountsLock)
        {
            return _storeAccounts.Select(a =>
            {
                bool isPrimary = IsPrimaryStoreAccount(a, primaryXuid);
                return new StoreAccountDto
                {
                    Id = a.Id,
                    Label = a.Label,
                    Xuid = a.Xuid,
                    Gamertag = a.Gamertag,
                    IsPrimaryAccount = isPrimary,
                    LastSyncedUtc = a.LastSyncedUtc == DateTimeOffset.MinValue ? "" : a.LastSyncedUtc.ToString("O"),
                    LastOwnedCount = a.LastOwnedCount,
                    ManualSyncOnly = IsEffectiveManualSyncOnly(a, primaryXuid)
                };
            }).ToList();
        }
    }

    public bool SetStoreAccountManualSyncOnly(string id, bool manualSyncOnly)
    {
        lock (_storeAccountsLock)
        {
            var entry = _storeAccounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return false;
            entry.ManualSyncOnly = manualSyncOnly;
            if (manualSyncOnly)
            {
                // Drop any in-memory marketplace token so this account stays completely dormant until manual sync
                _marketplaceTokenCache.Remove(entry.Id);
            }
            SaveStoreAccountsUnlocked();
            return true;
        }
    }

    public (bool Ok, string OldLabel, string NewLabel) RenameStoreAccount(string id, string newLabel)
    {
        var cleaned = (newLabel ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new InvalidOperationException("账号备注名不能为空。");

        lock (_storeAccountsLock)
        {
            var entry = _storeAccounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return (false, "", "");
            var old = entry.Label;
            entry.Label = cleaned;
            SaveStoreAccountsUnlocked();
            return (true, old, cleaned);
        }
    }

    public (bool Ok, string RemovedLabel) RemoveStoreAccount(string id)
    {
        lock (_storeAccountsLock)
        {
            var entry = _storeAccounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return (false, "");
            var label = entry.Label;
            _storeAccounts.Remove(entry);
            _marketplaceTokenCache.Remove(entry.Id);
            SaveStoreAccountsUnlocked();
            if (_storeAccounts.Count == 0 && File.Exists(_storeSessionPath))
            {
                try { File.Delete(_storeSessionPath); } catch { }
            }
            return (true, label);
        }
    }

    public void UpdateStoreAccountSyncStats(Dictionary<string, int> countsByAccountId)
    {
        if (countsByAccountId == null || countsByAccountId.Count == 0) return;
        lock (_storeAccountsLock)
        {
            bool changed = false;
            foreach (var acc in _storeAccounts)
            {
                if (countsByAccountId.TryGetValue(acc.Id, out int count))
                {
                    acc.LastOwnedCount = count;
                    acc.LastSyncedUtc = DateTimeOffset.UtcNow;
                    changed = true;
                }
            }
            if (changed) SaveStoreAccountsUnlocked();
        }
    }

    private List<StoreAccountEntry> LoadStoreAccountsWithMigration()
    {
        var raw = LoadProtectedString(_storeAccountsPath);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<StoreAccountEntry>>(raw, JsonOptions);
                if (list != null && list.Count > 0)
                    return list;
            }
            catch { }
        }

        // Migrate legacy single store_session.dat seamlessly so the user keeps existing main Store auth!
        var legacyRefresh = LoadProtectedString(_storeSessionPath);
        if (!string.IsNullOrWhiteSpace(legacyRefresh))
        {
            var migrated = new StoreAccountEntry
            {
                Id = !string.IsNullOrWhiteSpace(_session?.Xuid) ? _session.Xuid : "primary-store",
                Xuid = _session?.Xuid ?? "",
                Gamertag = _session?.Gamertag ?? "",
                Label = !string.IsNullOrWhiteSpace(_session?.Gamertag) ? $"主号 ({_session.Gamertag})" : "主号",
                RefreshToken = legacyRefresh,
                AddedUtc = DateTimeOffset.UtcNow
            };
            var list = new List<StoreAccountEntry> { migrated };
            try
            {
                SaveProtectedString(_storeAccountsPath, JsonSerializer.Serialize(list));
            }
            catch { }
            return list;
        }

        return new List<StoreAccountEntry>();
    }

    private void SaveStoreAccountsUnlocked()
    {
        try
        {
            SaveProtectedString(_storeAccountsPath, JsonSerializer.Serialize(_storeAccounts));
        }
        catch { }
    }

    public string BuildAuthorizeUrl(bool forceSelectAccount = false)
    {
        var qs = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri,
            ["scope"] = Scope
        };
        // Omit prompt=select_account by default so WebView2's Windows OS Primary Account SSO
        // can automatically reuse the user's signed-in Windows / Xbox Microsoft account!
        if (forceSelectAccount)
        {
            qs["prompt"] = "select_account";
        }
        var encoded = string.Join("&", qs.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{AuthorizeEndpoint}?{encoded}";
    }

    public async Task<PersistedSession> CompleteOAuthCodeLoginAsync(string authorizationCode, CancellationToken ct = default)
    {
        await _authLock.WaitAsync(ct);
        try
        {
            var tokenRes = await ExchangeOAuthTokenAsync(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["code"] = authorizationCode,
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = RedirectUri,
                ["scope"] = Scope
            }, ct);

            var session = await ExchangeMicrosoftTokenForXboxAsync(tokenRes.AccessToken, tokenRes.RefreshToken, ct);
            _session = session;
            SaveSession(session);
            return session;
        }
        finally
        {
            _authLock.Release();
        }
    }

    public async Task<PersistedSession?> TrySilentRefreshAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        await _authLock.WaitAsync(ct);
        try
        {
            if (_session == null)
                return null;

            // If we have a non-expired XAuth token and aren't forcing refresh, keep using it
            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_session.XAuthToken) &&
                !string.IsNullOrWhiteSpace(_session.Xuid) &&
                (_session.IsManualToken || _session.XAuthExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(10)))
            {
                return _session;
            }

            if (string.IsNullOrWhiteSpace(_session.RefreshToken))
                return _session.IsManualToken ? _session : null;

            var tokenRes = await ExchangeOAuthTokenAsync(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["refresh_token"] = _session.RefreshToken,
                ["grant_type"] = "refresh_token",
                ["scope"] = Scope
            }, ct);

            var nextRefresh = string.IsNullOrWhiteSpace(tokenRes.RefreshToken)
                ? _session.RefreshToken
                : tokenRes.RefreshToken;

            var refreshed = await ExchangeMicrosoftTokenForXboxAsync(tokenRes.AccessToken, nextRefresh, ct);
            _session = refreshed;
            SaveSession(refreshed);
            return refreshed;
        }
        finally
        {
            _authLock.Release();
        }
    }

    public async Task<PersistedSession> SetManualXAuthTokenAsync(string rawToken, XboxApiService api, CancellationToken ct = default)
    {
        await _authLock.WaitAsync(ct);
        try
        {
            var clean = SanitizeXAuth(rawToken);
            if (!clean.StartsWith("XBL3.0 x=", StringComparison.Ordinal))
                throw new InvalidOperationException("Token 格式不正确，应以 \"XBL3.0 x=\" 开头。");

            var (xuid, gamertag) = await api.VerifyBasicProfileAsync(clean, ct);
            var session = new PersistedSession
            {
                XAuthToken = clean,
                Xuid = xuid,
                Gamertag = gamertag,
                XAuthExpiresUtc = DateTimeOffset.UtcNow.AddHours(12),
                IsManualToken = true
            };
            _session = session;
            SaveSession(session);
            return session;
        }
        finally
        {
            _authLock.Release();
        }
    }

    public void Logout()
    {
        _authLock.Wait();
        try
        {
            _session = null;
            if (File.Exists(_sessionPath)) File.Delete(_sessionPath);
            lock (_storeAccountsLock)
            {
                _storeAccounts.Clear();
                _marketplaceTokenCache.Clear();
            }
            if (File.Exists(_storeSessionPath)) File.Delete(_storeSessionPath);
            if (File.Exists(_storeAccountsPath)) File.Delete(_storeAccountsPath);
        }
        finally
        {
            _authLock.Release();
        }
    }

    // --- Microsoft Store Collections (Owned Unplayed Games) Auth ---
    public async Task<StoreDeviceCodeInfo> StartStoreDeviceCodeAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, StoreDeviceCodeEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = StoreClientId,
                ["scope"] = StoreScope
            })
        };
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"无法发起微软商店设备授权 ({(int)resp.StatusCode}): {ExtractErrorDetail(body)}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        string userCode = root.TryGetProperty("user_code", out var uc) ? uc.GetString() ?? "" : "";
        string deviceCode = root.TryGetProperty("device_code", out var dc) ? dc.GetString() ?? "" : "";
        string verUri = root.TryGetProperty("verification_uri", out var vu) ? vu.GetString() ?? "https://www.microsoft.com/link" : "https://www.microsoft.com/link";
        int expiresIn = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out int eiv) ? eiv : 600;
        int interval = root.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out int ivv) ? ivv : 5;

        return new StoreDeviceCodeInfo
        {
            UserCode = userCode,
            DeviceCode = deviceCode,
            VerificationUri = verUri,
            LinkWithCode = $"{verUri}?otc={Uri.EscapeDataString(userCode)}",
            ExpiresIn = expiresIn,
            Interval = Math.Max(interval, 4)
        };
    }

    public async Task<StoreAccountDto> CompleteStoreDeviceCodeAsync(
        StoreDeviceCodeInfo code, string? customLabel = null, CancellationToken ct = default)
    {
        int interval = Math.Max(code.Interval, 4);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Min(code.ExpiresIn > 0 ? code.ExpiresIn : 600, 600));

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            using var req = new HttpRequestMessage(HttpMethod.Post, StoreTokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = StoreClientId,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["device_code"] = code.DeviceCode
                })
            };
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("access_token", out var atEl) && !string.IsNullOrWhiteSpace(atEl.GetString()))
            {
                string accessToken = atEl.GetString()!;
                string refresh = root.TryGetProperty("refresh_token", out var rtEl) ? (rtEl.GetString() ?? "") : "";

                // Mint Marketplace XSTS + Xbox Live identity (to detect Gamertag & XUID cleanly!)
                var minted = await MintMarketplaceAndIdentityAsync(accessToken, "d=", ct);
                string primaryXuid = _session?.Xuid ?? "";
                bool isPrimary = !string.IsNullOrWhiteSpace(primaryXuid) &&
                                 string.Equals(minted.Xuid, primaryXuid, StringComparison.OrdinalIgnoreCase);

                string trimmedCustom = (customLabel ?? "").Trim();
                string entryId;
                StoreAccountEntry savedEntry;

                lock (_storeAccountsLock)
                {
                    StoreAccountEntry? existing = null;
                    if (!string.IsNullOrWhiteSpace(minted.Xuid))
                    {
                        existing = _storeAccounts.FirstOrDefault(a =>
                            string.Equals(a.Xuid, minted.Xuid, StringComparison.OrdinalIgnoreCase));
                    }

                    if (existing != null)
                    {
                        if (!string.IsNullOrWhiteSpace(refresh)) existing.RefreshToken = refresh;
                        if (!string.IsNullOrWhiteSpace(minted.Gamertag)) existing.Gamertag = minted.Gamertag;
                        if (!string.IsNullOrWhiteSpace(trimmedCustom)) existing.Label = trimmedCustom;
                        savedEntry = existing;
                    }
                    else
                    {
                        string autoLabel = !string.IsNullOrWhiteSpace(trimmedCustom)
                            ? trimmedCustom
                            : (isPrimary
                                ? (!string.IsNullOrWhiteSpace(minted.Gamertag) ? $"主号 ({minted.Gamertag})" : "主号")
                                : (!string.IsNullOrWhiteSpace(minted.Gamertag) ? minted.Gamertag : $"副号 {_storeAccounts.Count + 1}"));

                        savedEntry = new StoreAccountEntry
                        {
                            Id = !string.IsNullOrWhiteSpace(minted.Xuid) ? minted.Xuid : Guid.NewGuid().ToString("N")[..12],
                            Xuid = minted.Xuid,
                            Gamertag = minted.Gamertag,
                            Label = autoLabel,
                            RefreshToken = refresh,
                            AddedUtc = DateTimeOffset.UtcNow,
                            // All bound Store accounts (Primary & Alt) default to Manual Sync Only so daily Fast Sync never hits Store tokens unnecessarily!
                            ManualSyncOnly = true
                        };
                        _storeAccounts.Add(savedEntry);
                    }

                    entryId = savedEntry.Id;
                    _marketplaceTokenCache[entryId] = (minted.MarketplaceXAuth, minted.MarketplaceExpiresUtc);
                    SaveStoreAccountsUnlocked();
                }

                return new StoreAccountDto
                {
                    Id = savedEntry.Id,
                    Label = savedEntry.Label,
                    Xuid = savedEntry.Xuid,
                    Gamertag = savedEntry.Gamertag,
                    IsPrimaryAccount = isPrimary,
                    LastSyncedUtc = savedEntry.LastSyncedUtc == DateTimeOffset.MinValue ? "" : savedEntry.LastSyncedUtc.ToString("O"),
                    LastOwnedCount = savedEntry.LastOwnedCount,
                    ManualSyncOnly = IsEffectiveManualSyncOnly(savedEntry, primaryXuid)
                };
            }

            string err = root.TryGetProperty("error", out var errEl) ? errEl.GetString() ?? "" : "";
            if (err == "authorization_pending") continue;
            if (err == "slow_down") { interval = Math.Min(interval + 4, 20); continue; }
            if (err == "authorization_declined" || err == "access_denied")
                throw new InvalidOperationException("已取消微软商店授权。");
            if (err == "expired_token")
                throw new InvalidOperationException("授权码已过期，请重试。");
            throw new InvalidOperationException($"微软商店授权失败: {err}");
        }

        throw new InvalidOperationException("微软商店授权超时，请重试。");
    }

    public async Task<List<StoreMarketplaceToken>> GetAllStoreMarketplaceTokensAsync(
        bool forceRefresh = false,
        bool includeManualOnly = false,
        string? onlyAccountId = null,
        CancellationToken ct = default)
    {
        var primaryXuid = _session?.Xuid ?? "";
        List<StoreAccountEntry> snapshot;
        bool hasAnyBoundAccounts;
        lock (_storeAccountsLock)
        {
            hasAnyBoundAccounts = _storeAccounts.Any(a => !string.IsNullOrWhiteSpace(a.RefreshToken));
            IEnumerable<StoreAccountEntry> query = _storeAccounts;
            if (!string.IsNullOrWhiteSpace(onlyAccountId))
            {
                query = query.Where(a => string.Equals(a.Id, onlyAccountId, StringComparison.OrdinalIgnoreCase));
            }
            else if (!includeManualOnly)
            {
                query = query.Where(a => !IsEffectiveManualSyncOnly(a, primaryXuid));
            }

            snapshot = query.Select(a => new StoreAccountEntry
            {
                Id = a.Id,
                Label = a.Label,
                Xuid = a.Xuid,
                Gamertag = a.Gamertag,
                RefreshToken = a.RefreshToken,
                ManualSyncOnly = a.ManualSyncOnly
            }).ToList();
        }

        var results = new List<StoreMarketplaceToken>();

        foreach (var acc in snapshot)
        {
            if (string.IsNullOrWhiteSpace(acc.RefreshToken)) continue;

            if (!forceRefresh)
            {
                lock (_storeAccountsLock)
                {
                    if (_marketplaceTokenCache.TryGetValue(acc.Id, out var cached) &&
                        !string.IsNullOrWhiteSpace(cached.XAuth) &&
                        cached.ExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(10))
                    {
                        results.Add(new StoreMarketplaceToken
                        {
                            AccountId = acc.Id,
                            Label = acc.Label,
                            Xuid = acc.Xuid,
                            Gamertag = acc.Gamertag,
                            IsPrimaryAccount = !string.IsNullOrWhiteSpace(primaryXuid) &&
                                               string.Equals(acc.Xuid, primaryXuid, StringComparison.OrdinalIgnoreCase),
                            MarketplaceXAuth = cached.XAuth,
                            UsedStoreClient = true
                        });
                        continue;
                    }
                }
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, StoreTokenEndpoint)
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["client_id"] = StoreClientId,
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = acc.RefreshToken,
                        ["scope"] = StoreScope
                    })
                };
                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                if (root.TryGetProperty("access_token", out var atEl) && !string.IsNullOrWhiteSpace(atEl.GetString()))
                {
                    string newAccess = atEl.GetString()!;
                    string? newRefresh = root.TryGetProperty("refresh_token", out var rtEl) ? rtEl.GetString() : null;
                    bool needIdentity = string.IsNullOrWhiteSpace(acc.Xuid) || string.IsNullOrWhiteSpace(acc.Gamertag);

                    string mpXauth;
                    DateTimeOffset mpExp;
                    string xuid = acc.Xuid;
                    string gt = acc.Gamertag;

                    if (needIdentity)
                    {
                        var minted = await MintMarketplaceAndIdentityAsync(newAccess, "d=", ct);
                        mpXauth = minted.MarketplaceXAuth;
                        mpExp = minted.MarketplaceExpiresUtc;
                        if (!string.IsNullOrWhiteSpace(minted.Xuid)) xuid = minted.Xuid;
                        if (!string.IsNullOrWhiteSpace(minted.Gamertag)) gt = minted.Gamertag;
                    }
                    else
                    {
                        var mp = await MintXstsFromMsAccessTokenAsync(newAccess, "d=", MarketplaceRelyingParty, ct);
                        mpXauth = mp.XAuth;
                        mpExp = mp.ExpiresUtc;
                    }

                    lock (_storeAccountsLock)
                    {
                        var live = _storeAccounts.FirstOrDefault(a => string.Equals(a.Id, acc.Id, StringComparison.OrdinalIgnoreCase));
                        if (live != null)
                        {
                            if (!string.IsNullOrWhiteSpace(newRefresh)) live.RefreshToken = newRefresh;
                            if (!string.IsNullOrWhiteSpace(xuid)) live.Xuid = xuid;
                            if (!string.IsNullOrWhiteSpace(gt)) live.Gamertag = gt;
                            SaveStoreAccountsUnlocked();
                        }
                        _marketplaceTokenCache[acc.Id] = (mpXauth, mpExp);
                    }

                    results.Add(new StoreMarketplaceToken
                    {
                        AccountId = acc.Id,
                        Label = acc.Label,
                        Xuid = xuid,
                        Gamertag = gt,
                        IsPrimaryAccount = !string.IsNullOrWhiteSpace(primaryXuid) &&
                                           string.Equals(xuid, primaryXuid, StringComparison.OrdinalIgnoreCase),
                        MarketplaceXAuth = mpXauth,
                        UsedStoreClient = true
                    });
                }
            }
            catch
            {
                // Isolate per-account refresh failure so other accounts still sync cleanly
            }
        }

        if (results.Count > 0 || hasAnyBoundAccounts || !string.IsNullOrWhiteSpace(onlyAccountId))
            return results;

        // Fallback: Try minting http://mp.microsoft.com/ from primary XboxAppPC OAuth token if no dedicated Store accounts exist
        if (_session != null && !string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            string? fallbackXauth = null;
            try
            {
                using var signer = new XboxCryptoSigner();
                string deviceToken = await RequestDeviceTokenAsync(signer, ct);
                var mp = await RequestSisuForRelyingPartyAsync(signer, _session.AccessToken, deviceToken, MarketplaceRelyingParty, ct);
                fallbackXauth = mp.XAuth;
            }
            catch
            {
                try
                {
                    var mp = await MintXstsFromMsAccessTokenAsync(_session.AccessToken, "t=", MarketplaceRelyingParty, ct);
                    fallbackXauth = mp.XAuth;
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(fallbackXauth))
            {
                results.Add(new StoreMarketplaceToken
                {
                    AccountId = _session.Xuid,
                    Label = !string.IsNullOrWhiteSpace(_session.Gamertag) ? $"主号 ({_session.Gamertag})" : "主号",
                    Xuid = _session.Xuid,
                    Gamertag = _session.Gamertag,
                    IsPrimaryAccount = true,
                    MarketplaceXAuth = fallbackXauth,
                    UsedStoreClient = false
                });
            }
        }

        return results;
    }

    private async Task<(string MarketplaceXAuth, DateTimeOffset MarketplaceExpiresUtc, string Xuid, string Gamertag)> MintMarketplaceAndIdentityAsync(
        string msAccessToken, string ticketPrefix, CancellationToken ct)
    {
        var userBody = JsonSerializer.Serialize(new
        {
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = ticketPrefix + msAccessToken
            }
        });
        using var userReq = new HttpRequestMessage(HttpMethod.Post, UserAuthUrl)
        {
            Content = new StringContent(userBody, Encoding.UTF8, "application/json")
        };
        userReq.Headers.Add("x-xbl-contract-version", "1");
        userReq.Headers.Add("Accept", "application/json");
        using var userResp = await _http.SendAsync(userReq, ct);
        var userRespBody = await userResp.Content.ReadAsStringAsync(ct);
        if (!userResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"UserToken failed: {(int)userResp.StatusCode}");

        using var userDoc = JsonDocument.Parse(userRespBody);
        var userToken = userDoc.RootElement.GetProperty("Token").GetString()
            ?? throw new InvalidOperationException("UserToken empty");

        // 1. Marketplace XSTS (required for collections.mp.microsoft.com)
        var mp = await RequestXstsFromUserTokenAsync(userToken, MarketplaceRelyingParty, msAccessToken, ct);

        // 2. Xbox Live XSTS (optional, best-effort to read exact XUID + Gamertag of the signed-in account!)
        string xuid = "";
        string gt = "";
        try
        {
            var xbl = await RequestXstsFromUserTokenAsync(userToken, "http://xboxlive.com", msAccessToken, ct);
            xuid = xbl.Xuid;
            gt = xbl.Gamertag;
        }
        catch { }

        return (mp.XAuthToken, mp.XAuthExpiresUtc, xuid, gt);
    }

    private async Task<PersistedSession> RequestXstsFromUserTokenAsync(
        string userToken, string relyingParty, string msAccessToken, CancellationToken ct)
    {
        var xstsBody = JsonSerializer.Serialize(new
        {
            RelyingParty = relyingParty,
            TokenType = "JWT",
            Properties = new
            {
                UserTokens = new[] { userToken },
                SandboxId = "RETAIL"
            }
        });
        using var xstsReq = new HttpRequestMessage(HttpMethod.Post, XstsAuthorizeUrl)
        {
            Content = new StringContent(xstsBody, Encoding.UTF8, "application/json")
        };
        xstsReq.Headers.Add("x-xbl-contract-version", "1");
        xstsReq.Headers.Add("Accept", "application/json");
        using var xstsResp = await _http.SendAsync(xstsReq, ct);
        var xstsRespBody = await xstsResp.Content.ReadAsStringAsync(ct);
        if (!xstsResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"XSTS ({relyingParty}) failed: {(int)xstsResp.StatusCode}");

        using var xstsDoc = JsonDocument.Parse(xstsRespBody);
        return ParseXstsAuthorizationElement(xstsDoc.RootElement, msAccessToken, "");
    }

    private async Task<(string XAuth, DateTimeOffset ExpiresUtc)> RequestSisuForRelyingPartyAsync(
        XboxCryptoSigner signer, string msAccessToken, string deviceToken, string relyingParty, CancellationToken ct)
    {
        var bodyObj = new
        {
            AccessToken = "t=" + msAccessToken,
            AppId = ClientId,
            DeviceToken = deviceToken,
            Sandbox = "RETAIL",
            UseModernGamertag = true,
            SiteName = "user.auth.xboxlive.com",
            RelyingParty = relyingParty,
            ProofKey = signer.ProofKey
        };
        var json = JsonSerializer.Serialize(bodyObj);
        using var req = new HttpRequestMessage(HttpMethod.Post, SisuAuthorizeUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Signature", signer.SignPostRequest(SisuAuthorizeUrl, "", json));
        req.Headers.Add("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        using var resp = await _http.SendAsync(req, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"SISU ({relyingParty}) failed: {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(respBody);
        var parsed = ParseXstsAuthorizationElement(doc.RootElement.GetProperty("AuthorizationToken"), msAccessToken, "");
        return (parsed.XAuthToken, parsed.XAuthExpiresUtc);
    }

    private async Task<(string XAuth, DateTimeOffset ExpiresUtc)> MintXstsFromMsAccessTokenAsync(
        string msAccessToken, string ticketPrefix, string relyingParty, CancellationToken ct)
    {
        var userBody = JsonSerializer.Serialize(new
        {
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = ticketPrefix + msAccessToken
            }
        });
        using var userReq = new HttpRequestMessage(HttpMethod.Post, UserAuthUrl)
        {
            Content = new StringContent(userBody, Encoding.UTF8, "application/json")
        };
        userReq.Headers.Add("x-xbl-contract-version", "1");
        userReq.Headers.Add("Accept", "application/json");
        using var userResp = await _http.SendAsync(userReq, ct);
        var userRespBody = await userResp.Content.ReadAsStringAsync(ct);
        if (!userResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"UserToken failed: {(int)userResp.StatusCode}");

        using var userDoc = JsonDocument.Parse(userRespBody);
        var userToken = userDoc.RootElement.GetProperty("Token").GetString()
            ?? throw new InvalidOperationException("UserToken empty");

        var xstsBody = JsonSerializer.Serialize(new
        {
            RelyingParty = relyingParty,
            TokenType = "JWT",
            Properties = new
            {
                UserTokens = new[] { userToken },
                SandboxId = "RETAIL"
            }
        });
        using var xstsReq = new HttpRequestMessage(HttpMethod.Post, XstsAuthorizeUrl)
        {
            Content = new StringContent(xstsBody, Encoding.UTF8, "application/json")
        };
        xstsReq.Headers.Add("x-xbl-contract-version", "1");
        xstsReq.Headers.Add("Accept", "application/json");
        using var xstsResp = await _http.SendAsync(xstsReq, ct);
        var xstsRespBody = await xstsResp.Content.ReadAsStringAsync(ct);
        if (!xstsResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"XSTS ({relyingParty}) failed: {(int)xstsResp.StatusCode}");

        using var xstsDoc = JsonDocument.Parse(xstsRespBody);
        var parsed = ParseXstsAuthorizationElement(xstsDoc.RootElement, msAccessToken, "");
        return (parsed.XAuthToken, parsed.XAuthExpiresUtc);
    }

    private static string? LoadProtectedString(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            byte[] enc = File.ReadAllBytes(path);
            byte[] plain = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }

    private static void SaveProtectedString(string path, string value)
    {
        byte[] plain = Encoding.UTF8.GetBytes(value);
        byte[] enc = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, enc);
        File.Move(tmp, path, overwrite: true);
    }

    private static string SanitizeXAuth(string raw)
    {
        var trimmed = raw.Trim();
        int idx = trimmed.IndexOf("XBL3.0 x=", StringComparison.Ordinal);
        return idx >= 0 ? trimmed[idx..].Trim() : trimmed;
    }

    private async Task<(string AccessToken, string RefreshToken)> ExchangeOAuthTokenAsync(
        Dictionary<string, string> formFields, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(formFields)
        };
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.Add("Accept", "application/json");
        req.Headers.Add("Accept-Language", "en-US");

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Microsoft OAuth 令牌交换失败 ({(int)resp.StatusCode}): {ExtractErrorDetail(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : "";

        if (string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("Microsoft OAuth 未返回有效的 access_token。");

        return (accessToken, refreshToken ?? "");
    }

    private async Task<PersistedSession> ExchangeMicrosoftTokenForXboxAsync(
        string msAccessToken, string refreshToken, CancellationToken ct)
    {
        Exception? sisuError = null;

        // Primary: Signed DeviceToken + SISU Authorization (matches official Xbox PC App & XAU)
        try
        {
            using var signer = new XboxCryptoSigner();
            string deviceToken = await RequestDeviceTokenAsync(signer, ct);
            return await RequestSisuAuthorizationAsync(signer, msAccessToken, refreshToken, deviceToken, ct);
        }
        catch (Exception ex)
        {
            sisuError = ex;
        }

        // Fallback: Standard UserToken + XSTS
        try
        {
            return await RequestClassicXstsAsync(msAccessToken, refreshToken, ct);
        }
        catch (Exception fallbackEx)
        {
            throw new InvalidOperationException(
                $"Xbox Live 鉴权失败。SISU 错误: {sisuError?.Message} | XSTS 回退错误: {fallbackEx.Message}");
        }
    }

    private async Task<string> RequestDeviceTokenAsync(XboxCryptoSigner signer, CancellationToken ct)
    {
        var bodyObj = new
        {
            Properties = new
            {
                AuthMethod = "ProofOfPossession",
                Id = "{" + Guid.NewGuid() + "}",
                DeviceType = "Win32",
                SerialNumber = "{" + Guid.NewGuid() + "}",
                Version = "0.0.0",
                ProofKey = signer.ProofKey
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        };

        var json = JsonSerializer.Serialize(bodyObj);
        using var req = new HttpRequestMessage(HttpMethod.Post, DeviceAuthUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Signature", signer.SignPostRequest(DeviceAuthUrl, "", json));
        req.Headers.Add("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.Add("Cache-Control", "no-store, must-revalidate, no-cache");

        using var resp = await _http.SendAsync(req, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"DeviceToken 请求失败 ({(int)resp.StatusCode}): {ExtractErrorDetail(respBody)}");

        using var doc = JsonDocument.Parse(respBody);
        var token = doc.RootElement.GetProperty("Token").GetString();
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("DeviceToken 响应为空。");
        return token;
    }

    private async Task<PersistedSession> RequestSisuAuthorizationAsync(
        XboxCryptoSigner signer, string msAccessToken, string refreshToken, string deviceToken, CancellationToken ct)
    {
        var bodyObj = new
        {
            AccessToken = "t=" + msAccessToken,
            AppId = ClientId,
            DeviceToken = deviceToken,
            Sandbox = "RETAIL",
            UseModernGamertag = true,
            SiteName = "user.auth.xboxlive.com",
            RelyingParty = "http://xboxlive.com",
            ProofKey = signer.ProofKey
        };

        var json = JsonSerializer.Serialize(bodyObj);
        using var req = new HttpRequestMessage(HttpMethod.Post, SisuAuthorizeUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Signature", signer.SignPostRequest(SisuAuthorizeUrl, "", json));
        req.Headers.Add("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.Add("Cache-Control", "no-store, must-revalidate, no-cache");

        using var resp = await _http.SendAsync(req, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"SISU 授权失败 ({(int)resp.StatusCode}): {ExtractErrorDetail(respBody)}");

        using var doc = JsonDocument.Parse(respBody);
        if (!doc.RootElement.TryGetProperty("AuthorizationToken", out var authTokenEl))
            throw new InvalidOperationException("SISU 响应中缺少 AuthorizationToken（可能该账号尚未开通 Xbox 档案）。");

        return ParseXstsAuthorizationElement(authTokenEl, msAccessToken, refreshToken);
    }

    private async Task<PersistedSession> RequestClassicXstsAsync(
        string msAccessToken, string refreshToken, CancellationToken ct)
    {
        // Step 1: User Token
        var userBody = JsonSerializer.Serialize(new
        {
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "t=" + msAccessToken
            }
        });

        using var userReq = new HttpRequestMessage(HttpMethod.Post, UserAuthUrl)
        {
            Content = new StringContent(userBody, Encoding.UTF8, "application/json")
        };
        userReq.Headers.Add("x-xbl-contract-version", "0");
        userReq.Headers.Add("Accept", "application/json");

        using var userResp = await _http.SendAsync(userReq, ct);
        var userRespBody = await userResp.Content.ReadAsStringAsync(ct);
        if (!userResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"UserToken 失败 ({(int)userResp.StatusCode}): {ExtractErrorDetail(userRespBody)}");

        using var userDoc = JsonDocument.Parse(userRespBody);
        var userToken = userDoc.RootElement.GetProperty("Token").GetString()
            ?? throw new InvalidOperationException("UserToken 为空。");

        // Step 2: XSTS Token
        var xstsBody = JsonSerializer.Serialize(new
        {
            RelyingParty = "http://xboxlive.com",
            TokenType = "JWT",
            Properties = new
            {
                UserTokens = new[] { userToken },
                SandboxId = "RETAIL"
            }
        });

        using var xstsReq = new HttpRequestMessage(HttpMethod.Post, XstsAuthorizeUrl)
        {
            Content = new StringContent(xstsBody, Encoding.UTF8, "application/json")
        };
        xstsReq.Headers.Add("x-xbl-contract-version", "1");
        xstsReq.Headers.Add("Accept", "application/json");

        using var xstsResp = await _http.SendAsync(xstsReq, ct);
        var xstsRespBody = await xstsResp.Content.ReadAsStringAsync(ct);
        if (!xstsResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"XSTS 失败 ({(int)xstsResp.StatusCode}): {ExtractErrorDetail(xstsRespBody)}");

        using var xstsDoc = JsonDocument.Parse(xstsRespBody);
        return ParseXstsAuthorizationElement(xstsDoc.RootElement, msAccessToken, refreshToken);
    }

    private static PersistedSession ParseXstsAuthorizationElement(
        JsonElement authEl, string msAccessToken, string refreshToken)
    {
        var token = authEl.GetProperty("Token").GetString()
            ?? throw new InvalidOperationException("缺少 Xbox Token。");

        DateTimeOffset expires = DateTimeOffset.UtcNow.AddHours(12);
        if (authEl.TryGetProperty("NotAfter", out var naEl) &&
            DateTimeOffset.TryParse(naEl.GetString(), out var parsedExp))
        {
            expires = parsedExp;
        }

        string uhs = "";
        string xuid = "";
        string gamertag = "";

        if (authEl.TryGetProperty("DisplayClaims", out var claims) &&
            claims.TryGetProperty("xui", out var xuiArr) &&
            xuiArr.ValueKind == JsonValueKind.Array &&
            xuiArr.GetArrayLength() > 0)
        {
            var first = xuiArr[0];
            if (first.TryGetProperty("uhs", out var uhsEl)) uhs = uhsEl.GetString() ?? "";
            if (first.TryGetProperty("xid", out var xidEl)) xuid = xidEl.GetString() ?? "";
            if (first.TryGetProperty("gtg", out var gtgEl)) gamertag = gtgEl.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(gamertag) && first.TryGetProperty("mgt", out var mgtEl))
                gamertag = mgtEl.GetString() ?? "";
        }

        if (string.IsNullOrWhiteSpace(uhs))
            throw new InvalidOperationException("Xbox 授权响应中缺少用户哈希 (uhs)。");

        return new PersistedSession
        {
            AccessToken = msAccessToken,
            RefreshToken = refreshToken,
            XAuthToken = $"XBL3.0 x={uhs};{token}",
            Xuid = xuid,
            Gamertag = gamertag,
            XAuthExpiresUtc = expires,
            IsManualToken = false
        };
    }

    private static string ExtractErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "(empty response)";
        return body.Length > 260 ? body[..260] + "..." : body;
    }

    private PersistedSession? LoadSession()
    {
        try
        {
            if (!File.Exists(_sessionPath)) return null;
            byte[] encrypted = File.ReadAllBytes(_sessionPath);
            byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            string json = Encoding.UTF8.GetString(plain);
            return JsonSerializer.Deserialize<PersistedSession>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void SaveSession(PersistedSession session)
    {
        string json = JsonSerializer.Serialize(session, JsonOptions);
        byte[] plain = Encoding.UTF8.GetBytes(json);
        byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        string tmp = _sessionPath + ".tmp";
        File.WriteAllBytes(tmp, encrypted);
        File.Move(tmp, _sessionPath, overwrite: true);
    }
}

public sealed class StoreDeviceCodeInfo
{
    public string UserCode { get; set; } = "";
    public string DeviceCode { get; set; } = "";
    public string VerificationUri { get; set; } = "";
    public string LinkWithCode { get; set; } = "";
    public int ExpiresIn { get; set; }
    public int Interval { get; set; }
}

public sealed class StoreMarketplaceToken
{
    public string AccountId { get; set; } = "";
    public string Label { get; set; } = "";
    public string Xuid { get; set; } = "";
    public string Gamertag { get; set; } = "";
    public bool IsPrimaryAccount { get; set; }
    public string MarketplaceXAuth { get; set; } = "";
    public bool UsedStoreClient { get; set; }
}
