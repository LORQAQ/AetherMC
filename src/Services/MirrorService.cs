using System.Diagnostics;
using System.Net.Http;
using AetherMC.Models;

namespace AetherMC.Services;

public class MirrorService
{
    public const string BmclBase = "https://bmclapi2.bangbang93.com";
    public const string McimBase = "https://mod.mcimirror.top";

    private MirrorSourceMode _configuredMode = MirrorSourceMode.Auto;
    private MirrorSourceMode _resolvedFastestMode = MirrorSourceMode.BmclApi;
    private List<MirrorPingResult> _lastPingResults = new();

    public MirrorSourceMode ConfiguredMode
    {
        get => _configuredMode;
        set => _configuredMode = value;
    }

    public MirrorSourceMode EffectiveMode =>
        _configuredMode == MirrorSourceMode.Auto ? _resolvedFastestMode : _configuredMode;

    public IReadOnlyList<MirrorPingResult> LastPingResults => _lastPingResults;

    public string ActiveMirrorDisplayName => EffectiveMode switch
    {
        MirrorSourceMode.BmclApi => "BMCLAPI 高速镜像",
        MirrorSourceMode.Official => "Mojang 官方源",
        _ => "自动"
    };

    public async Task<List<MirrorPingResult>> MeasureMirrorsAsync(CancellationToken ct = default)
    {
        var targets = new (MirrorSourceMode Mode, string Name, string Url)[]
        {
            (MirrorSourceMode.BmclApi, "BMCLAPI 镜像", $"{BmclBase}/mc/game/version_manifest_v2.json"),
            (MirrorSourceMode.Official, "Mojang 官方源", "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json")
        };

        var tasks = targets.Select(async t =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                // Download actual manifest payload (~100 KB) to measure genuine transfer throughput, not just a 0-byte HEAD!
                using var resp = await HttpClientFactory.SendWithProxyFallbackAsync(
                    () => new HttpRequestMessage(HttpMethod.Get, t.Url),
                    HttpCompletionOption.ResponseContentRead,
                    ct,
                    timeoutSec: 6);
                resp.EnsureSuccessStatusCode();
                var payload = await resp.Content.ReadAsByteArrayAsync(ct);
                sw.Stop();
                if (payload.Length < 1024)
                    return new MirrorPingResult { Mode = t.Mode, Name = t.Name, LatencyMs = -1 };
                return new MirrorPingResult { Mode = t.Mode, Name = t.Name, LatencyMs = Math.Max(1, (int)sw.ElapsedMilliseconds) };
            }
            catch
            {
                return new MirrorPingResult { Mode = t.Mode, Name = t.Name, LatencyMs = -1 };
            }
        });

        var results = (await Task.WhenAll(tasks)).ToList();
        _lastPingResults = results;

        // Always pick the genuinely fastest reachable source measured on THIS user's real network!
        // (DownloadEngine additionally races both sources dynamically during downloads.)
        var fastest = results.Where(r => r.IsReachable).OrderBy(r => r.LatencyMs).FirstOrDefault();
        if (fastest != null)
            _resolvedFastestMode = fastest.Mode;
        return results;
    }

    public List<string> GetVersionManifestUrls()
    {
        const string official = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
        const string bmcl = $"{BmclBase}/mc/game/version_manifest_v2.json";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetFabricLoaderListUrls(string mcVersion)
    {
        var official = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}";
        var bmcl = $"{BmclBase}/fabric-meta/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetFabricProfileUrls(string mcVersion, string loaderVersion)
    {
        var official = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
        var bmcl = $"{BmclBase}/fabric-meta/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetQuiltLoaderListUrls(string mcVersion)
    {
        var official = $"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}";
        var bmcl = $"{BmclBase}/quilt-meta/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetQuiltProfileUrls(string mcVersion, string loaderVersion)
    {
        var official = $"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
        var bmcl = $"{BmclBase}/quilt-meta/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetForgeListUrls(string mcVersion)
    {
        return new List<string>
        {
            $"{BmclBase}/forge/minecraft/{Uri.EscapeDataString(mcVersion)}"
        };
    }

    public List<string> GetForgeInstallerUrls(string mcVersion, string forgeVersion, string? branch = null)
    {
        var fullVer = string.IsNullOrEmpty(branch) ? $"{mcVersion}-{forgeVersion}" : $"{mcVersion}-{forgeVersion}-{branch}";
        var bmcl = $"{BmclBase}/forge/download?mcversion={Uri.EscapeDataString(mcVersion)}&version={Uri.EscapeDataString(forgeVersion)}&category=installer&format=jar"
                   + (string.IsNullOrEmpty(branch) ? "" : $"&branch={Uri.EscapeDataString(branch)}");
        var official = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{fullVer}/forge-{fullVer}-installer.jar";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetNeoForgeListUrls(string mcVersion)
    {
        return new List<string>
        {
            $"{BmclBase}/neoforge/list/{Uri.EscapeDataString(mcVersion)}"
        };
    }

    public List<string> GetNeoForgeInstallerUrls(string neoForgeVersion)
    {
        var rel = $"net/neoforged/neoforge/{neoForgeVersion}/neoforge-{neoForgeVersion}-installer.jar";
        var bmcl = $"{BmclBase}/maven/{rel}";
        var official = $"https://maven.neoforged.net/releases/{rel}";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetOptiFineListUrls(string mcVersion)
    {
        return new List<string>
        {
            $"{BmclBase}/optifine/{Uri.EscapeDataString(mcVersion)}"
        };
    }

    public List<string> GetOptiFineDownloadUrls(string mcVersion, string type, string patch)
    {
        return new List<string>
        {
            $"{BmclBase}/optifine/{Uri.EscapeDataString(mcVersion)}/{Uri.EscapeDataString(type)}/{Uri.EscapeDataString(patch)}"
        };
    }

    public List<string> GetAuthlibInjectorLatestUrls()
    {
        const string bmcl = $"{BmclBase}/mirrors/authlib-injector/artifact/latest.json";
        const string official = "https://authlib-injector.yushi.moe/artifact/latest.json";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> GetAssetObjectUrls(string hash)
    {
        var prefix = hash[..2];
        var bmcl = $"{BmclBase}/assets/{prefix}/{hash}";
        var official = $"https://resources.download.minecraft.net/{prefix}/{hash}";
        return EffectiveMode == MirrorSourceMode.BmclApi
            ? new List<string> { bmcl, official }
            : new List<string> { official, bmcl };
    }

    public List<string> BuildCandidateUrls(string originalUrl)
    {
        if (string.IsNullOrWhiteSpace(originalUrl))
            return new List<string>();

        string? bmclUrl = RewriteToBmcl(originalUrl);
        var list = new List<string>(2);

        if (EffectiveMode == MirrorSourceMode.BmclApi && bmclUrl != null)
        {
            list.Add(bmclUrl);
            if (!string.Equals(bmclUrl, originalUrl, StringComparison.OrdinalIgnoreCase))
                list.Add(originalUrl);
        }
        else
        {
            list.Add(originalUrl);
            if (bmclUrl != null && !string.Equals(bmclUrl, originalUrl, StringComparison.OrdinalIgnoreCase))
                list.Add(bmclUrl);
        }
        return list;
    }

    public static List<string> BuildModrinthApiUrls(string relativePathWithLeadingSlash)
    {
        // Always prioritize domestic MCIM first so China direct network works cleanly even on non-zh Windows;
        // hedged 900ms racing automatically queries official API in parallel if MCIM is ever slow.
        var mcim = $"{McimBase}/modrinth/v2{relativePathWithLeadingSlash}";
        var official = $"https://api.modrinth.com/v2{relativePathWithLeadingSlash}";
        return new List<string> { mcim, official };
    }

    public static List<string> BuildCurseForgeApiUrls(string relativePathWithLeadingSlash)
    {
        // MCIM domestic China mirror works cleanly with zero VPN (whereas api.curse.tools returns 403 in China without VPN!)
        var mcim = $"{McimBase}/curseforge/v1{relativePathWithLeadingSlash}";
        var curseTools = $"https://api.curse.tools/v1{relativePathWithLeadingSlash}";
        return new List<string> { mcim, curseTools };
    }

    public static List<string> BuildModrinthCdnUrls(string originalUrl)
    {
        var list = new List<string>(2);
        if (string.IsNullOrWhiteSpace(originalUrl)) return list;

        string? mcimUrl = null;
        if (originalUrl.StartsWith("https://cdn.modrinth.com/", StringComparison.OrdinalIgnoreCase))
            mcimUrl = $"{McimBase}/" + originalUrl["https://cdn.modrinth.com/".Length..];
        else if (originalUrl.StartsWith("https://media.forgecdn.net/", StringComparison.OrdinalIgnoreCase))
            mcimUrl = $"{McimBase}/" + originalUrl["https://media.forgecdn.net/".Length..];
        else if (originalUrl.StartsWith("https://mediafilez.forgecdn.net/", StringComparison.OrdinalIgnoreCase))
            mcimUrl = $"{McimBase}/" + originalUrl["https://mediafilez.forgecdn.net/".Length..];

        if (mcimUrl != null)
        {
            list.Add(mcimUrl);
            list.Add(originalUrl);
        }
        else
        {
            list.Add(originalUrl);
        }
        return list;
    }

    public static string? RewriteToBmcl(string url)
    {
        var replacements = new (string From, string To)[]
        {
            ("https://piston-meta.mojang.com", BmclBase),
            ("https://piston-data.mojang.com", BmclBase),
            ("https://launchermeta.mojang.com", BmclBase),
            ("https://launcher.mojang.com", BmclBase),
            ("https://resources.download.minecraft.net", $"{BmclBase}/assets"),
            ("https://libraries.minecraft.net", $"{BmclBase}/maven"),
            ("https://maven.minecraftforge.net", $"{BmclBase}/maven"),
            ("https://files.minecraftforge.net/maven", $"{BmclBase}/maven"),
            ("https://maven.fabricmc.net", $"{BmclBase}/maven"),
            ("https://maven.neoforged.net/releases", $"{BmclBase}/maven"),
            ("https://maven.quiltmc.org/repository/release", $"{BmclBase}/maven"),
            ("https://meta.fabricmc.net", $"{BmclBase}/fabric-meta"),
            ("https://meta.quiltmc.org", $"{BmclBase}/quilt-meta"),
            ("https://authlib-injector.yushi.moe", $"{BmclBase}/mirrors/authlib-injector")
        };

        foreach (var (from, to) in replacements)
        {
            if (url.StartsWith(from, StringComparison.OrdinalIgnoreCase))
            {
                return to + url[from.Length..];
            }
        }
        return null;
    }
}
