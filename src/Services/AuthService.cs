using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherMC.Models;

namespace AetherMC.Services;

public class AuthService
{
    public const string OfficialLiveClientId = "00000000402b5328";
    public const string OfficialLiveRedirectUri = "https://login.live.com/oauth20_desktop.srf";
    public const string OfficialLiveScope = "service::user.auth.xboxlive.com::MBI_SSL";
    public const string DefaultDeviceCodeClientId = "c36a9fb6-4f2a-41ff-90bd-ae7cc92031eb";

    private static readonly System.Text.RegularExpressions.Regex ValidMcNameRegex =
        new(@"^[A-Za-z0-9_]{3,16}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsValidMinecraftUsername(string? username) =>
        !string.IsNullOrWhiteSpace(username) && ValidMcNameRegex.IsMatch(username.Trim());

    public static string SuggestValidUsername(string? raw)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (char c in raw)
            {
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')
                    sb.Append(c);
            }
        }
        var cleaned = sb.ToString();
        if (cleaned.Length >= 3)
            return cleaned.Length > 16 ? cleaned[..16] : cleaned;

        int suffix = RandomNumberGenerator.GetInt32(1000, 9999);
        return string.IsNullOrEmpty(cleaned) ? $"Player_{suffix}" : $"{cleaned}_{suffix}";
    }

    public static string BuildMicrosoftAuthorizeUrl()
    {
        return "https://login.live.com/oauth20_authorize.srf"
               + $"?client_id={OfficialLiveClientId}"
               + "&response_type=code"
               + $"&scope={Uri.EscapeDataString(OfficialLiveScope)}"
               + $"&redirect_uri={Uri.EscapeDataString(OfficialLiveRedirectUri)}"
               + "&prompt=select_account";
    }

    /// <summary>
    /// Standard Mojang/Minecraft offline UUID v3: UUID.nameUUIDFromBytes("OfflinePlayer:" + username)
    /// </summary>
    public static string GenerateOfflineUuid(string username)
    {
        var input = Encoding.UTF8.GetBytes("OfflinePlayer:" + username);
        var hash = MD5.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30); // version 3
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // IETF RFC 4122 variant
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static Account CreateOfflineAccount(string username, bool slimSkin = false)
    {
        var trimmed = username.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("玩家名称不能为空");

        return new Account
        {
            Type = AccountType.Offline,
            Username = trimmed,
            Uuid = GenerateOfflineUuid(trimmed),
            UseSlimSkin = slimSkin,
            LastUsedUtc = DateTimeOffset.UtcNow
        };
    }

    #region Microsoft OAuth2 (Direct Web Code Flow + Device Code Flow + Auto Refresh)

    public async Task<Account> CompleteMicrosoftLiveCodeLoginAsync(string authCode, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = OfficialLiveClientId,
            ["code"] = authCode,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = OfficialLiveRedirectUri,
            ["scope"] = OfficialLiveScope
        };

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "https://login.live.com/oauth20_token.srf")
            {
                Content = new FormUrlEncodedContent(form)
            }, ct: ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"微软令牌交换失败 ({(int)resp.StatusCode}): {ExtractErrorMessage(body)}");

        using var doc = JsonDocument.Parse(body);
        var msAccessToken = doc.RootElement.GetProperty("access_token").GetString()!;
        var msRefreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;

        return await ExchangeMicrosoftTokenForMinecraftAccountAsync(msAccessToken, msRefreshToken, isAzureV2: false, ct);
    }

    public async Task<DeviceCodeInfo> RequestMicrosoftDeviceCodeAsync(string? azureClientId = null, CancellationToken ct = default)
    {
        var effectiveClientId = string.IsNullOrWhiteSpace(azureClientId) ? DefaultDeviceCodeClientId : azureClientId.Trim();

        var form = new Dictionary<string, string>
        {
            ["client_id"] = effectiveClientId,
            ["scope"] = "XboxLive.signin offline_access"
        };

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode")
            {
                Content = new FormUrlEncodedContent(form)
            }, ct: ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"获取设备码失败: {ExtractErrorMessage(body)}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        return new DeviceCodeInfo
        {
            DeviceCode = root.GetProperty("device_code").GetString()!,
            UserCode = root.GetProperty("user_code").GetString()!,
            VerificationUri = root.TryGetProperty("verification_uri", out var u) ? u.GetString()! : "https://www.microsoft.com/link",
            ExpiresInSeconds = root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 900,
            IntervalSeconds = root.TryGetProperty("interval", out var i) ? i.GetInt32() : 5,
            Message = root.TryGetProperty("message", out var m) ? m.GetString()! : ""
        };
    }

    public async Task<Account> PollMicrosoftDeviceCodeAsync(string? azureClientId, DeviceCodeInfo info, CancellationToken ct = default)
    {
        var effectiveClientId = string.IsNullOrWhiteSpace(azureClientId) ? DefaultDeviceCodeClientId : azureClientId.Trim();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(info.ExpiresInSeconds);
        int intervalSec = Math.Max(3, info.IntervalSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = effectiveClientId,
                ["device_code"] = info.DeviceCode
            };

            using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "https://login.microsoftonline.com/consumers/oauth2/v2.0/token")
                {
                    Content = new FormUrlEncodedContent(form)
                }, ct: ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                var msAccessToken = doc.RootElement.GetProperty("access_token").GetString()!;
                var msRefreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
                return await ExchangeMicrosoftTokenForMinecraftAccountAsync(msAccessToken, msRefreshToken, isAzureV2: true, azureClientIdUsed: effectiveClientId, ct);
            }

            using var errDoc = JsonDocument.Parse(body);
            var errCode = errDoc.RootElement.TryGetProperty("error", out var ec) ? ec.GetString() : "";
            if (errCode == "authorization_pending")
                continue;
            if (errCode == "slow_down")
            {
                intervalSec += 5;
                continue;
            }
            if (errCode == "authorization_declined")
                throw new OperationCanceledException("您已拒绝授权。");
            if (errCode == "expired_token")
                throw new TimeoutException("设备码已过期，请重新获取。");

            throw new InvalidOperationException($"设备码轮询失败: {ExtractErrorMessage(body)}");
        }

        throw new TimeoutException("等待微软登录超时。");
    }

    public async Task<Account> RefreshMicrosoftAccountAsync(Account existing, string? customAzureClientId = null, CancellationToken ct = default)
    {
        var refreshToken = CryptoStorageService.UnprotectSecret(existing.ProtectedRefreshToken);
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new InvalidOperationException("该微软账号缺少刷新令牌，请重新登录。");

        // Match whichever OAuth flow originally issued this refresh token (AzureV2 Device Code vs Live Desktop)
        bool useAzure = existing.YggdrasilServerName != null &&
                        existing.YggdrasilServerName.StartsWith("AzureV2", StringComparison.OrdinalIgnoreCase);
        string azureClientId = DefaultDeviceCodeClientId;
        if (existing.YggdrasilServerName != null && existing.YggdrasilServerName.StartsWith("AzureV2:", StringComparison.OrdinalIgnoreCase))
            azureClientId = existing.YggdrasilServerName["AzureV2:".Length..];
        else if (!string.IsNullOrWhiteSpace(customAzureClientId))
            azureClientId = customAzureClientId.Trim();

        string tokenUrl = useAzure
            ? "https://login.microsoftonline.com/consumers/oauth2/v2.0/token"
            : "https://login.live.com/oauth20_token.srf";

        var form = useAzure
            ? new Dictionary<string, string>
            {
                ["client_id"] = azureClientId,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
                ["scope"] = "XboxLive.signin offline_access"
            }
            : new Dictionary<string, string>
            {
                ["client_id"] = OfficialLiveClientId,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
                ["redirect_uri"] = OfficialLiveRedirectUri,
                ["scope"] = OfficialLiveScope
            };

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Post, tokenUrl)
            {
                Content = new FormUrlEncodedContent(form)
            }, ct: ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"微软令牌自动刷新失败，请重新登录: {ExtractErrorMessage(body)}");

        using var doc = JsonDocument.Parse(body);
        var msAccessToken = doc.RootElement.GetProperty("access_token").GetString()!;
        var newRefreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : refreshToken;

        var refreshed = await ExchangeMicrosoftTokenForMinecraftAccountAsync(msAccessToken, newRefreshToken, useAzure, useAzure ? azureClientId : null, ct);
        refreshed.Id = existing.Id;
        return refreshed;
    }

    private async Task<Account> ExchangeMicrosoftTokenForMinecraftAccountAsync(
        string msAccessToken,
        string? msRefreshToken,
        bool isAzureV2,
        CancellationToken ct) =>
        await ExchangeMicrosoftTokenForMinecraftAccountAsync(msAccessToken, msRefreshToken, isAzureV2, null, ct);

    private async Task<Account> ExchangeMicrosoftTokenForMinecraftAccountAsync(
        string msAccessToken,
        string? msRefreshToken,
        bool isAzureV2,
        string? azureClientIdUsed,
        CancellationToken ct)
    {
        // Step 1: Xbox Live authentication
        // For Azure v2 (XboxLive.signin), RpsTicket must start with "d="; for Live MBI_SSL, bare token or "t=" works.
        var rpsTicket = isAzureV2 ? $"d={msAccessToken}" : msAccessToken;
        var (xblToken, uhs) = await AuthenticateXboxLiveAsync(rpsTicket, ct);

        // Step 2: XSTS authentication
        var (xstsToken, xstsUhs) = await AuthenticateXstsAsync(xblToken, ct);

        // Step 3: Minecraft Services login
        var mcPayload = JsonSerializer.Serialize(new
        {
            identityToken = $"XBL3.0 x={xstsUhs};{xstsToken}"
        });
        using var mcResp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "https://api.minecraftservices.com/authentication/login_with_xbox")
            {
                Content = new StringContent(mcPayload, Encoding.UTF8, "application/json")
            }, ct: ct);
        var mcBody = await mcResp.Content.ReadAsStringAsync(ct);
        if (!mcResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Minecraft 服务登录失败 ({(int)mcResp.StatusCode}): {ExtractErrorMessage(mcBody)}");

        using var mcDoc = JsonDocument.Parse(mcBody);
        var mcAccessToken = mcDoc.RootElement.GetProperty("access_token").GetString()!;
        int expiresIn = mcDoc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 86400;

        // Step 4: Minecraft Profile (Username, UUID, Skin)
        using var profResp = await HttpClientFactory.SendWithProxyFallbackAsync(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcAccessToken);
            return r;
        }, ct: ct);
        var profBody = await profResp.Content.ReadAsStringAsync(ct);
        if (!profResp.IsSuccessStatusCode)
        {
            if ((int)profResp.StatusCode == 404)
                throw new InvalidOperationException("该微软账号未购买 Minecraft Java 版，或尚未创建游戏角色档案。");
            throw new InvalidOperationException($"获取 Minecraft 角色信息失败 ({(int)profResp.StatusCode}): {ExtractErrorMessage(profBody)}");
        }

        using var profDoc = JsonDocument.Parse(profBody);
        var uuid = profDoc.RootElement.GetProperty("id").GetString()!;
        var name = profDoc.RootElement.GetProperty("name").GetString()!;

        string? skinUrl = null;
        bool slim = false;
        if (profDoc.RootElement.TryGetProperty("skins", out var skins) && skins.ValueKind == JsonValueKind.Array)
        {
            foreach (var skin in skins.EnumerateArray())
            {
                if (skin.TryGetProperty("state", out var st) && st.GetString() == "ACTIVE")
                {
                    skinUrl = skin.TryGetProperty("url", out var u) ? u.GetString() : null;
                    slim = skin.TryGetProperty("variant", out var v) && string.Equals(v.GetString(), "SLIM", StringComparison.OrdinalIgnoreCase);
                    break;
                }
            }
        }

        return new Account
        {
            Type = AccountType.Microsoft,
            Username = name,
            Uuid = uuid.Replace("-", "").ToLowerInvariant(),
            ProtectedAccessToken = CryptoStorageService.ProtectSecret(mcAccessToken),
            ProtectedRefreshToken = CryptoStorageService.ProtectSecret(msRefreshToken),
            TokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresIn),
            SkinUrl = skinUrl,
            UseSlimSkin = slim,
            YggdrasilServerName = isAzureV2 ? $"AzureV2:{azureClientIdUsed ?? DefaultDeviceCodeClientId}" : null,
            LastUsedUtc = DateTimeOffset.UtcNow
        };
    }

    private static async Task<(string Token, string Uhs)> AuthenticateXboxLiveAsync(string rpsTicket, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = rpsTicket
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        });

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "https://user.auth.xboxlive.com/user/authenticate")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            r.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
            return r;
        }, ct: ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        // Retry with "t=" or "d=" prefix if bare token was rejected
        if (!resp.IsSuccessStatusCode && !rpsTicket.StartsWith("t=") && !rpsTicket.StartsWith("d="))
        {
            return await AuthenticateXboxLiveAsync("t=" + rpsTicket, ct);
        }
        if (!resp.IsSuccessStatusCode && rpsTicket.StartsWith("t="))
        {
            return await AuthenticateXboxLiveAsync("d=" + rpsTicket[2..], ct);
        }

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Xbox Live 认证失败 ({(int)resp.StatusCode}): {ExtractErrorMessage(body)}");

        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("Token").GetString()!;
        var uhs = doc.RootElement.GetProperty("DisplayClaims").GetProperty("xui")[0].GetProperty("uhs").GetString()!;
        return (token, uhs);
    }

    private static async Task<(string Token, string Uhs)> AuthenticateXstsAsync(string xblToken, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        });

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(() =>
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "https://xsts.auth.xboxlive.com/xsts/authorize")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            r.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");
            return r;
        }, ct: ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            if (body.Contains("2148916233"))
                throw new InvalidOperationException("此微软账号尚未创建 Xbox 档案，请先登录 xbox.com 创建 Xbox 玩家代号。");
            if (body.Contains("2148916235"))
                throw new InvalidOperationException("当前账号所在地区暂不支持 Xbox Live。");
            if (body.Contains("2148916238"))
                throw new InvalidOperationException("未成年人账号需要由家长将其加入微软家庭组后才能登录。");
            throw new InvalidOperationException($"XSTS 授权失败 ({(int)resp.StatusCode}): {ExtractErrorMessage(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("Token").GetString()!;
        var uhs = doc.RootElement.GetProperty("DisplayClaims").GetProperty("xui")[0].GetProperty("uhs").GetString()!;
        return (token, uhs);
    }

    #endregion

    #region Authlib-Injector / Yggdrasil (LittleSkin / Blessing Skin)

    public async Task<(string ApiRoot, string ServerName, string PrefetchedBase64)> DiscoverYggdrasilServerAsync(string inputUrl, CancellationToken ct = default)
    {
        var url = inputUrl.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Get, url), ct: ct, timeoutSec: 12);
        string apiRoot = url;

        // ALI (API Location Indication) header support
        if (resp.Headers.TryGetValues("X-Authlib-Injector-API-Location", out var values))
        {
            var location = values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(location))
            {
                apiRoot = new Uri(new Uri(url), location).ToString();
            }
        }

        if (!apiRoot.EndsWith('/'))
            apiRoot += "/";

        using var metaResp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Get, apiRoot), ct: ct, timeoutSec: 12);
        metaResp.EnsureSuccessStatusCode();
        var metaJson = await metaResp.Content.ReadAsStringAsync(ct);

        string serverName = new Uri(apiRoot).Host;
        try
        {
            using var doc = JsonDocument.Parse(metaJson);
            if (doc.RootElement.TryGetProperty("meta", out var meta) &&
                meta.TryGetProperty("serverName", out var sn) &&
                !string.IsNullOrWhiteSpace(sn.GetString()))
            {
                serverName = sn.GetString()!;
            }
        }
        catch { }

        var prefetchedBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(metaJson));
        return (apiRoot, serverName, prefetchedBase64);
    }

    public async Task<YggdrasilAuthResult> AuthenticateYggdrasilAsync(
        string serverInputUrl,
        string emailOrUsername,
        string password,
        CancellationToken ct = default)
    {
        var (apiRoot, serverName, prefetchedBase64) = await DiscoverYggdrasilServerAsync(serverInputUrl, ct);
        var clientToken = Guid.NewGuid().ToString("N");

        var payload = JsonSerializer.Serialize(new
        {
            agent = new { name = "Minecraft", version = 1 },
            username = emailOrUsername.Trim(),
            password,
            clientToken,
            requestUser = true
        });

        using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
            () => new HttpRequestMessage(HttpMethod.Post, apiRoot + "authserver/authenticate")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            }, ct: ct, timeoutSec: 12);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"外置登录失败 ({serverName}): {ExtractErrorMessage(body)}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var result = new YggdrasilAuthResult
        {
            AccessToken = root.GetProperty("accessToken").GetString()!,
            ClientToken = root.TryGetProperty("clientToken", out var ctEl) ? ctEl.GetString()! : clientToken,
            ApiRoot = apiRoot,
            ServerName = serverName,
            PrefetchedBase64 = prefetchedBase64
        };

        if (root.TryGetProperty("availableProfiles", out var avail) && avail.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in avail.EnumerateArray())
            {
                result.Profiles.Add(new YggdrasilProfileOption
                {
                    Id = p.GetProperty("id").GetString()!,
                    Name = p.GetProperty("name").GetString()!
                });
            }
        }

        if (root.TryGetProperty("selectedProfile", out var sel) && sel.ValueKind == JsonValueKind.Object)
        {
            var selId = sel.GetProperty("id").GetString()!;
            result.SelectedProfile = result.Profiles.FirstOrDefault(p => p.Id == selId) ?? new YggdrasilProfileOption
            {
                Id = selId,
                Name = sel.GetProperty("name").GetString()!
            };
        }

        if (result.Profiles.Count == 0 && result.SelectedProfile != null)
            result.Profiles.Add(result.SelectedProfile);

        if (result.Profiles.Count == 0)
            throw new InvalidOperationException("登录成功，但该皮肤站账号下尚未创建任何游戏角色，请先前往网页创建角色。");

        // Try fetching skin URL for profiles
        foreach (var profile in result.Profiles)
        {
            profile.SkinUrl = await TryFetchYggdrasilSkinUrlAsync(apiRoot, profile.Id, ct);
        }

        return result;
    }

    public Account BuildYggdrasilAccount(YggdrasilAuthResult auth, YggdrasilProfileOption profile, string email)
    {
        return new Account
        {
            Type = AccountType.AuthlibInjector,
            Username = profile.Name,
            Uuid = profile.Id.Replace("-", "").ToLowerInvariant(),
            ProtectedAccessToken = CryptoStorageService.ProtectSecret(auth.AccessToken),
            YggdrasilApiRoot = auth.ApiRoot,
            YggdrasilServerName = auth.ServerName,
            YggdrasilClientToken = auth.ClientToken,
            YggdrasilPrefetchedBase64 = auth.PrefetchedBase64,
            YggdrasilEmail = email,
            SkinUrl = profile.SkinUrl,
            LastUsedUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task<bool> RefreshYggdrasilIfNeededAsync(Account account, CancellationToken ct = default)
    {
        if (account.Type != AccountType.AuthlibInjector || string.IsNullOrWhiteSpace(account.YggdrasilApiRoot))
            return true;

        var accessToken = CryptoStorageService.UnprotectSecret(account.ProtectedAccessToken);
        if (string.IsNullOrWhiteSpace(accessToken))
            return false;

        // Validate first
        var valPayload = JsonSerializer.Serialize(new
        {
            accessToken,
            clientToken = account.YggdrasilClientToken
        });

        try
        {
            using var valResp = await HttpClientFactory.SendWithProxyFallbackAsync(
                () => new HttpRequestMessage(HttpMethod.Post, account.YggdrasilApiRoot + "authserver/validate")
                {
                    Content = new StringContent(valPayload, Encoding.UTF8, "application/json")
                }, ct: ct, timeoutSec: 10);
            if (valResp.IsSuccessStatusCode)
                return true;

            // Try refresh
            var refPayload = JsonSerializer.Serialize(new
            {
                accessToken,
                clientToken = account.YggdrasilClientToken,
                selectedProfile = new { id = account.Uuid, name = account.Username }
            });
            using var refResp = await HttpClientFactory.SendWithProxyFallbackAsync(
                () => new HttpRequestMessage(HttpMethod.Post, account.YggdrasilApiRoot + "authserver/refresh")
                {
                    Content = new StringContent(refPayload, Encoding.UTF8, "application/json")
                }, ct: ct, timeoutSec: 10);
            if (!refResp.IsSuccessStatusCode)
                return false;

            var body = await refResp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var newToken = doc.RootElement.GetProperty("accessToken").GetString();
            if (!string.IsNullOrWhiteSpace(newToken))
            {
                account.ProtectedAccessToken = CryptoStorageService.ProtectSecret(newToken);
                return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<string> EnsureAuthlibInjectorJarAsync(
        CryptoStorageService storage,
        MirrorService mirror,
        DownloadEngine downloader,
        CancellationToken ct = default)
    {
        var jarPath = Path.Combine(storage.LibrariesCacheDirectory, "authlib-injector.jar");
        if (File.Exists(jarPath) && new FileInfo(jarPath).Length > 100_000)
            return jarPath;

        var json = await HttpClientFactory.GetStringWithFallbackAsync(mirror.GetAuthlibInjectorLatestUrls(), ct);
        using var doc = JsonDocument.Parse(json);
        var downloadUrl = doc.RootElement.GetProperty("download_url").GetString()!;
        string? sha256 = null;
        if (doc.RootElement.TryGetProperty("checksums", out var c) && c.TryGetProperty("sha256", out var s))
            sha256 = s.GetString();

        var item = new DownloadItem
        {
            DisplayName = "authlib-injector.jar",
            CandidateUrls = mirror.BuildCandidateUrls(downloadUrl),
            DestinationPath = jarPath
        };
        await downloader.DownloadSingleAsync(item, enableChunked: false, null, ct);
        _ = sha256;
        return jarPath;
    }

    private static async Task<string?> TryFetchYggdrasilSkinUrlAsync(string apiRoot, string uuid, CancellationToken ct)
    {
        try
        {
            var url = $"{apiRoot}sessionserver/session/minecraft/profile/{uuid.Replace("-", "")}";
            var json = await HttpClientFactory.GetStringWithFallbackAsync([url], ct, perUrlTimeoutSec: 8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("properties", out var props))
            {
                foreach (var prop in props.EnumerateArray())
                {
                    if (prop.GetProperty("name").GetString() == "textures")
                    {
                        var valB64 = prop.GetProperty("value").GetString();
                        if (string.IsNullOrEmpty(valB64)) continue;
                        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(valB64));
                        using var texDoc = JsonDocument.Parse(decoded);
                        if (texDoc.RootElement.TryGetProperty("textures", out var tex) &&
                            tex.TryGetProperty("SKIN", out var skin) &&
                            skin.TryGetProperty("url", out var skinUrl))
                        {
                            return skinUrl.GetString();
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    #endregion

    private static string ExtractErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            foreach (var key in new[] { "errorMessage", "error_description", "message", "error" })
            {
                if (root.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                    return val.GetString() ?? body;
            }
        }
        catch { }
        return body.Length > 220 ? body[..220] + "..." : body;
    }
}
