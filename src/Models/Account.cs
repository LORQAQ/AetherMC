using System.Text.Json.Serialization;

namespace AetherMC.Models;

public enum AccountType
{
    Microsoft,
    Offline,
    AuthlibInjector
}

public class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public AccountType Type { get; set; } = AccountType.Offline;
    public string Username { get; set; } = "Player";
    public string Uuid { get; set; } = string.Empty;

    // Protected (DPAPI base64) tokens stored on disk
    public string? ProtectedAccessToken { get; set; }
    public string? ProtectedRefreshToken { get; set; }
    public DateTimeOffset? TokenExpiresAtUtc { get; set; }

    // Authlib-Injector / Yggdrasil specific
    public string? YggdrasilApiRoot { get; set; }
    public string? YggdrasilServerName { get; set; }
    public string? YggdrasilClientToken { get; set; }
    public string? YggdrasilPrefetchedBase64 { get; set; }
    public string? YggdrasilEmail { get; set; }

    // Cosmetic / UI
    public string? SkinUrl { get; set; }
    public bool UseSlimSkin { get; set; } = false;
    public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string TypeDisplayName => Type switch
    {
        AccountType.Microsoft => "微软正版",
        AccountType.AuthlibInjector => string.IsNullOrWhiteSpace(YggdrasilServerName) ? "外置登录" : YggdrasilServerName,
        _ => "离线模式"
    };

    [JsonIgnore]
    public string TypeBadgeColor => Type switch
    {
        AccountType.Microsoft => "#10B981",
        AccountType.AuthlibInjector => "#8B5CF6",
        _ => "#38BDF8"
    };

    [JsonIgnore]
    public string FormattedUuid => Uuid.Length == 32
        ? $"{Uuid[..8]}-{Uuid[8..12]}-{Uuid[12..16]}-{Uuid[16..20]}-{Uuid[20..]}"
        : Uuid;

    public override string ToString() => $"{Username} ({TypeDisplayName})";
}

public class YggdrasilProfileOption
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? SkinUrl { get; set; }

    public override string ToString() => Name;
}

public class YggdrasilAuthResult
{
    public string AccessToken { get; set; } = string.Empty;
    public string ClientToken { get; set; } = string.Empty;
    public string ApiRoot { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string PrefetchedBase64 { get; set; } = string.Empty;
    public List<YggdrasilProfileOption> Profiles { get; set; } = new();
    public YggdrasilProfileOption? SelectedProfile { get; set; }
}

public class DeviceCodeInfo
{
    public string DeviceCode { get; set; } = string.Empty;
    public string UserCode { get; set; } = string.Empty;
    public string VerificationUri { get; set; } = "https://www.microsoft.com/link";
    public int ExpiresInSeconds { get; set; } = 900;
    public int IntervalSeconds { get; set; } = 5;
    public string Message { get; set; } = string.Empty;
}
