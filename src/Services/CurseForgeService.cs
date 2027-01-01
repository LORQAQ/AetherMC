using System.IO;
using System.Text.Json;
using AetherMC.Models;

namespace AetherMC.Services;

/// <summary>
/// CurseForge online search & file listing service powered by CurseTools public proxy + ForgeCDN.
/// Maps results into the unified ModrinthProjectHit / ModrinthProjectVersion models for seamless dual-source UX.
/// </summary>
public class CurseForgeService
{
    private const string ApiBase = "https://api.curse.tools/v1";

    private readonly DownloadEngine _downloader;
    private readonly CryptoStorageService _storage;

    public CurseForgeService(DownloadEngine downloader, CryptoStorageService storage)
    {
        _downloader = downloader;
        _storage = storage;
    }

    public static int GetClassIdForProjectType(string projectType) => projectType switch
    {
        "modpack" => 4471,
        "resourcepack" => 12,
        "shader" => 6552,
        _ => 6 // mods
    };

    public static int GetModLoaderTypeId(string? loader) => loader?.ToLowerInvariant() switch
    {
        "forge" => 1,
        "fabric" => 4,
        "quilt" => 5,
        "neoforge" => 6,
        _ => 0
    };

    public async Task<ModrinthSearchResponse> SearchAsync(
        string query,
        string projectType = "mod",
        string? mcVersion = null,
        string? loader = null,
        string sortBy = "downloads",
        int offset = 0,
        int limit = 20,
        CancellationToken ct = default)
    {
        var translated = ModChineseNameService.TranslateSearchQuery(query);
        int classId = GetClassIdForProjectType(projectType);
        int sortField = sortBy switch
        {
            "relevance" => 1,
            "updated" => 3,
            _ => 6 // TotalDownloads
        };

        var qs = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["classId"] = classId.ToString(),
            ["gameId"] = "432",
            ["index"] = offset.ToString(),
            ["pageSize"] = limit.ToString(),
            ["sortField"] = sortField.ToString(),
            ["sortOrder"] = "desc"
        };

        if (!string.IsNullOrWhiteSpace(translated))
            qs["searchFilter"] = translated;
        if (!string.IsNullOrWhiteSpace(mcVersion) && mcVersion != "全部")
            qs["gameVersion"] = mcVersion;

        int loaderId = GetModLoaderTypeId(loader);
        if (loaderId > 0 && projectType == "mod")
            qs["modLoaderType"] = loaderId.ToString();

        var queryStr = string.Join("&", qs.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        var urls = MirrorService.BuildCurseForgeApiUrls($"/mods/search?{queryStr}");
        var json = await HttpClientFactory.GetStringWithFallbackAsync(urls, ct, perUrlTimeoutSec: 10);

        using var doc = JsonDocument.Parse(json);
        var result = new ModrinthSearchResponse { Offset = offset, Limit = limit };

        if (doc.RootElement.TryGetProperty("pagination", out var pag) &&
            pag.TryGetProperty("totalCount", out var total))
        {
            result.TotalHits = total.GetInt32();
        }

        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                var id = item.GetProperty("id").GetInt64().ToString();
                var slug = item.TryGetProperty("slug", out var sl) ? sl.GetString() ?? "" : "";
                var name = item.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                var summary = item.TryGetProperty("summary", out var sm) ? sm.GetString() ?? "" : "";
                long dlCount = item.TryGetProperty("downloadCount", out var dc) ? (long)dc.GetDouble() : 0;

                string author = "";
                if (item.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
                {
                    var first = authors.EnumerateArray().FirstOrDefault();
                    if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("name", out var an))
                        author = an.GetString() ?? "";
                }

                string? iconUrl = null;
                if (item.TryGetProperty("logo", out var logo) && logo.ValueKind == JsonValueKind.Object)
                {
                    iconUrl = logo.TryGetProperty("thumbnailUrl", out var tu) && tu.ValueKind == JsonValueKind.String
                        ? tu.GetString()
                        : (logo.TryGetProperty("url", out var lu) && lu.ValueKind == JsonValueKind.String ? lu.GetString() : null);
                }

                var cats = new List<string>();
                if (item.TryGetProperty("categories", out var catArr) && catArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in catArr.EnumerateArray().Take(4))
                    {
                        if (c.TryGetProperty("name", out var cn) && cn.ValueKind == JsonValueKind.String)
                            cats.Add(cn.GetString()!);
                    }
                }

                result.Hits.Add(new ModrinthProjectHit
                {
                    ProjectId = id,
                    Slug = slug,
                    ProjectType = projectType,
                    SourcePlatform = "CurseForge",
                    Title = name,
                    Description = summary,
                    Author = author,
                    IconUrl = iconUrl,
                    Downloads = dlCount,
                    Categories = cats
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(translated) && result.Hits.Count > 1)
        {
            result.Hits = result.Hits
                .OrderBy(h =>
                    string.Equals(h.Slug, translated, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(h.Title, translated, StringComparison.OrdinalIgnoreCase) ? 0
                    : h.Title.StartsWith(translated, StringComparison.OrdinalIgnoreCase) ? 1
                    : h.Title.Contains(translated, StringComparison.OrdinalIgnoreCase) ? 2 : 3)
                .ToList();
        }

        if (result.TotalHits == 0)
            result.TotalHits = result.Hits.Count;
        return result;
    }

    public async Task<List<ModrinthProjectVersion>> GetModFilesAsync(
        string projectId,
        string? mcVersion = null,
        string? loader = null,
        CancellationToken ct = default)
    {
        var qs = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["pageSize"] = "25"
        };
        if (!string.IsNullOrWhiteSpace(mcVersion) && mcVersion != "全部")
            qs["gameVersion"] = mcVersion;
        int loaderId = GetModLoaderTypeId(loader);
        if (loaderId > 0)
            qs["modLoaderType"] = loaderId.ToString();

        var queryStr = string.Join("&", qs.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        var urls = MirrorService.BuildCurseForgeApiUrls($"/mods/{Uri.EscapeDataString(projectId)}/files?{queryStr}");
        var json = await HttpClientFactory.GetStringWithFallbackAsync(urls, ct, perUrlTimeoutSec: 10);

        using var doc = JsonDocument.Parse(json);
        var list = new List<ModrinthProjectVersion>();
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var f in data.EnumerateArray())
        {
            long fileId = f.GetProperty("id").GetInt64();
            string displayName = f.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";
            string fileName = f.TryGetProperty("fileName", out var fn) ? fn.GetString() ?? "" : "";
            long size = f.TryGetProperty("fileLength", out var fl) ? fl.GetInt64() : 0;
            string? explicitUrl = f.TryGetProperty("downloadUrl", out var du) && du.ValueKind == JsonValueKind.String ? du.GetString() : null;
            int releaseType = f.TryGetProperty("releaseType", out var rt) ? rt.GetInt32() : 1;

            var hashes = new Dictionary<string, string>();
            if (f.TryGetProperty("hashes", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hArr.EnumerateArray())
                {
                    if (h.TryGetProperty("algo", out var algo) && algo.GetInt32() == 1 && h.TryGetProperty("value", out var hv))
                        hashes["sha1"] = hv.GetString() ?? "";
                }
            }

            var gameVers = new List<string>();
            var loaders = new List<string>();
            if (f.TryGetProperty("gameVersions", out var gvArr) && gvArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var gv in gvArr.EnumerateArray())
                {
                    var s = gv.GetString() ?? "";
                    if (s is "Forge" or "Fabric" or "NeoForge" or "Quilt")
                        loaders.Add(s.ToLowerInvariant());
                    else if (s.StartsWith("1.") || s.StartsWith("2"))
                        gameVers.Add(s);
                }
            }

            var cdnUrls = PackageImportService.BuildCurseForgeCdnUrls(fileId, fileName, explicitUrl);

            list.Add(new ModrinthProjectVersion
            {
                Id = fileId.ToString(),
                ProjectId = projectId,
                Name = string.IsNullOrWhiteSpace(displayName) ? fileName : displayName,
                VersionNumber = fileName,
                VersionType = releaseType switch { 1 => "release", 2 => "beta", _ => "alpha" },
                GameVersions = gameVers,
                Loaders = loaders,
                Files = new List<ModrinthFile>
                {
                    new()
                    {
                        Filename = fileName,
                        Url = cdnUrls.FirstOrDefault() ?? "",
                        Primary = true,
                        Size = size,
                        Hashes = hashes
                    }
                }
            });
        }

        return list;
    }

    public async Task<string> DownloadCurseForgeArchiveToCacheAsync(
        ModrinthProjectVersion version,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var file = version.PrimaryFile ?? throw new InvalidOperationException("找不到可下载的整合包文件");
        long.TryParse(version.Id, out long fileId);
        var urls = fileId > 0
            ? PackageImportService.BuildCurseForgeCdnUrls(fileId, file.Filename, file.Url)
            : new List<string> { file.Url };

        var dest = Path.Combine(_storage.CacheDirectory, GameInstallerService.SanitizeFolderName(file.Filename));
        file.Hashes.TryGetValue("sha1", out var sha1);

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"下载 {version.Name}",
            CurrentStage = $"正在从 CurseForge 下载 {file.Filename}...",
            Percent = 8
        });

        await _downloader.DownloadSingleAsync(new DownloadItem
        {
            DisplayName = file.Filename,
            CandidateUrls = urls,
            DestinationPath = dest,
            ExpectedSha1 = sha1,
            ExpectedSize = file.Size
        }, enableChunked: true, null, ct);

        return dest;
    }

    /// <summary>
    /// Fetches JSON from CurseTools while cleanly upgrading any reverse-proxy 302 http:// canonical redirects back to https://.
    /// </summary>
    public static async Task<string> GetJsonSafeHttpsAsync(string url, CancellationToken ct)
    {
        string current = url;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var resp = await HttpClientFactory.Client.GetAsync(current, ct);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 307 or 308 && resp.Headers.Location != null)
            {
                var loc = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location.ToString()
                    : new Uri(new Uri(current), resp.Headers.Location).ToString();
                if (loc.StartsWith("http://api.curse.tools/", StringComparison.OrdinalIgnoreCase))
                    loc = "https://" + loc["http://".Length..];
                current = loc;
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct);
        }
        throw new System.Net.Http.HttpRequestException("CurseForge API 重定向次数过多");
    }
}
