using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherMC.Models;

namespace AetherMC.Services;

public class CryptoStorageService
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AetherMC-DPAPI-Vault-v1");

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string DataDirectory { get; }
    public string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public string AccountsPath => Path.Combine(DataDirectory, "accounts.json");
    public string RuntimesDirectory => Path.Combine(DataDirectory, "runtimes");
    public string CacheDirectory => Path.Combine(DataDirectory, "cache");
    public string LibrariesCacheDirectory => Path.Combine(DataDirectory, "tools");

    public CryptoStorageService(string? customDataDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(customDataDirectory))
        {
            DataDirectory = customDataDirectory;
        }
        else
        {
            // Portable first: try next to exe; fallback to AppData if read-only
            var portableDir = Path.Combine(AppContext.BaseDirectory, "AetherMC_Data");
            try
            {
                Directory.CreateDirectory(portableDir);
                var probe = Path.Combine(portableDir, ".write_test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                DataDirectory = portableDir;
            }
            catch
            {
                DataDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AetherMC");
            }
        }

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(RuntimesDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(LibrariesCacheDirectory);
    }

    public static string? ProtectSecret(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return null;
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var protectedBytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public static string? UnprotectSecret(string? protectedBase64)
    {
        if (string.IsNullOrEmpty(protectedBase64))
            return null;
        try
        {
            var protectedBytes = Convert.FromBase64String(protectedBase64);
            var bytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    public AppConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.MinecraftDirectory))
                        cfg.MinecraftDirectory = AppConfig.GetDefaultMinecraftDir();
                    return cfg;
                }
            }
        }
        catch { }
        return new AppConfig();
    }

    public void SaveConfig(AppConfig config)
    {
        AtomicWriteJson(ConfigPath, config);
    }

    public List<Account> LoadAccounts()
    {
        try
        {
            if (File.Exists(AccountsPath))
            {
                var json = File.ReadAllText(AccountsPath, Encoding.UTF8);
                return JsonSerializer.Deserialize<List<Account>>(json, JsonOptions) ?? new List<Account>();
            }
        }
        catch { }
        return new List<Account>();
    }

    public void SaveAccounts(List<Account> accounts)
    {
        AtomicWriteJson(AccountsPath, accounts);
    }

    public long GetCacheSizeBytes()
    {
        if (!Directory.Exists(CacheDirectory))
            return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(CacheDirectory, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    public void ClearCache()
    {
        if (!Directory.Exists(CacheDirectory))
            return;
        foreach (var file in Directory.EnumerateFiles(CacheDirectory, "*", SearchOption.AllDirectories))
        {
            try { File.Delete(file); } catch { }
        }
    }

    public static void AtomicWriteJson<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(value, JsonOptions);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}
