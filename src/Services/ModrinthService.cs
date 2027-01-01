using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherMC.Models;

namespace AetherMC.Services;

public class ModrinthService
{
    private const string ApiBase = "https://api.modrinth.com/v2";

    private readonly DownloadEngine _downloader;
    private readonly GameInstallerService _installer;
    private readonly CryptoStorageService _storage;

    public ModrinthService(DownloadEngine downloader, GameInstallerService installer, CryptoStorageService storage)
    {
        _downloader = downloader;
        _installer = installer;
        _storage = storage;
    }

    public async Task<ModrinthSearchResponse> SearchAsync(
        string query,
        string projectType = "mod",
        string? mcVersion = null,
        string? loader = null,
        string index = "downloads",
        int offset = 0,
        int limit = 20,
        CancellationToken ct = default)
    {
        var facets = new List<List<string>>
        {
            new() { $"project_type:{projectType}" }
        };

        if (!string.IsNullOrWhiteSpace(mcVersion) && mcVersion != "全部")
            facets.Add(new List<string> { $"versions:{mcVersion}" });

        if (!string.IsNullOrWhiteSpace(loader) && loader != "全部")
            facets.Add(new List<string> { $"categories:{loader.ToLowerInvariant()}" });

        var plan = await ModChineseNameService.ResolveSearchPlanAsync(query, projectType, ct);
        var facetsJson = JsonSerializer.Serialize(facets);
        var relPath = $"/search?query={Uri.EscapeDataString(plan.PrimaryEnglishQuery)}"
                      + $"&facets={Uri.EscapeDataString(facetsJson)}"
                      + $"&index={Uri.EscapeDataString(index)}"
                      + $"&offset={offset}&limit={limit}";

        // PCL2-style Dual-Path Search: run exact slug batch lookup in parallel with broad keyword search!
        var searchTask = HttpClientFactory.GetStringWithFallbackAsync(MirrorService.BuildModrinthApiUrls(relPath), ct);
        Task<List<ModrinthProjectHit>>? exactTask = (offset == 0 && plan.MatchedModrinthSlugs.Count > 0)
            ? FetchExactProjectsBySlugsAsync(plan.MatchedModrinthSlugs, projectType, mcVersion, loader, ct)
            : null;

        var json = await searchTask;
        var response = JsonSerializer.Deserialize<ModrinthSearchResponse>(json, CryptoStorageService.JsonOptions)
                       ?? new ModrinthSearchResponse();

        if (exactTask != null)
        {
            var exactHits = await exactTask;
            if (exactHits.Count > 0)
            {
                var merged = new List<ModrinthProjectHit>(exactHits.Count + response.Hits.Count);
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var eh in exactHits)
                {
                    if (seenIds.Add(eh.ProjectId))
                        merged.Add(eh);
                }
                foreach (var h in response.Hits)
                {
                    if (seenIds.Add(h.ProjectId))
                        merged.Add(h);
                }
                response.Hits = merged.Take(Math.Max(limit, exactHits.Count)).ToList();
                response.TotalHits = Math.Max(response.TotalHits, response.Hits.Count);
            }
        }

        // Batch-enrich Chinese descriptions via domestic MCIM Translate API (~57ms, non-fatal)
        await ModChineseNameService.EnrichModrinthChineseDescriptionsAsync(response.Hits, ct);
        return response;
    }

    private static async Task<List<ModrinthProjectHit>> FetchExactProjectsBySlugsAsync(
        IReadOnlyList<string> slugs,
        string projectType,
        string? mcVersion,
        string? loader,
        CancellationToken ct)
    {
        var results = new List<ModrinthProjectHit>();
        try
        {
            var idsJson = JsonSerializer.Serialize(slugs);
            var relPath = $"/projects?ids={Uri.EscapeDataString(idsJson)}";
            var json = await HttpClientFactory.GetStringWithFallbackAsync(
                MirrorService.BuildModrinthApiUrls(relPath), ct, perUrlTimeoutSec: 5);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

            var bySlug = new Dictionary<string, ModrinthProjectHit>(StringComparer.OrdinalIgnoreCase);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var pType = el.TryGetProperty("project_type", out var pt) ? pt.GetString() ?? "mod" : "mod";
                if (!string.Equals(pType, projectType, StringComparison.OrdinalIgnoreCase)) continue;

                var gameVers = new List<string>();
                if (el.TryGetProperty("game_versions", out var gvEl) && gvEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in gvEl.EnumerateArray())
                        if (v.GetString() is string s) gameVers.Add(s);
                }
                if (!string.IsNullOrWhiteSpace(mcVersion) && mcVersion != "全部" &&
                    gameVers.Count > 0 && !gameVers.Contains(mcVersion, StringComparer.OrdinalIgnoreCase))
                    continue;

                var loaders = new List<string>();
                if (el.TryGetProperty("loaders", out var ldEl) && ldEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var l in ldEl.EnumerateArray())
                        if (l.GetString() is string s) loaders.Add(s);
                }
                if (!string.IsNullOrWhiteSpace(loader) && loader != "全部" &&
                    loaders.Count > 0 && !loaders.Contains(loader, StringComparer.OrdinalIgnoreCase))
                    continue;

                var cats = new List<string>();
                if (el.TryGetProperty("categories", out var cEl) && cEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in cEl.EnumerateArray().Take(4))
                        if (c.GetString() is string s) cats.Add(s);
                }

                var slug = el.TryGetProperty("slug", out var sl) ? sl.GetString() ?? "" : "";
                var hit = new ModrinthProjectHit
                {
                    ProjectId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
                    Slug = slug,
                    ProjectType = pType,
                    SourcePlatform = "Modrinth",
                    Title = el.TryGetProperty("title", out var tl) ? tl.GetString() ?? "" : "",
                    Description = el.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "",
                    IconUrl = el.TryGetProperty("icon_url", out var ic) && ic.ValueKind == JsonValueKind.String ? ic.GetString() : null,
                    Downloads = el.TryGetProperty("downloads", out var dl) ? dl.GetInt64() : 0,
                    Follows = el.TryGetProperty("followers", out var fl) ? fl.GetInt32() : 0,
                    Categories = cats,
                    Versions = gameVers
                };
                if (!string.IsNullOrWhiteSpace(hit.ProjectId))
                    bySlug[slug] = hit;
            }

            // Preserve original matched slug priority order
            foreach (var s in slugs)
            {
                if (bySlug.TryGetValue(s, out var h))
                    results.Add(h);
            }
        }
        catch { }
        return results;
    }

    public async Task<List<ModrinthProjectVersion>> GetProjectVersionsAsync(
        string projectId,
        string? mcVersion = null,
        string? loader = null,
        CancellationToken ct = default)
    {
        var queryParams = new List<string>();
        if (!string.IsNullOrWhiteSpace(mcVersion) && mcVersion != "全部")
            queryParams.Add($"game_versions={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { mcVersion }))}");
        if (!string.IsNullOrWhiteSpace(loader) && loader != "全部")
            queryParams.Add($"loaders={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader.ToLowerInvariant() }))}");

        var qs = queryParams.Count > 0 ? "?" + string.Join("&", queryParams) : "";
        var relPath = $"/project/{Uri.EscapeDataString(projectId)}/version{qs}";
        var json = await HttpClientFactory.GetStringWithFallbackAsync(MirrorService.BuildModrinthApiUrls(relPath), ct);
        return JsonSerializer.Deserialize<List<ModrinthProjectVersion>>(json, CryptoStorageService.JsonOptions)
               ?? new List<ModrinthProjectVersion>();
    }

    public async Task<ModrinthProjectVersion?> GetVersionByIdAsync(string versionId, CancellationToken ct = default)
    {
        var relPath = $"/version/{Uri.EscapeDataString(versionId)}";
        var json = await HttpClientFactory.GetStringWithFallbackAsync(MirrorService.BuildModrinthApiUrls(relPath), ct);
        return JsonSerializer.Deserialize<ModrinthProjectVersion>(json, CryptoStorageService.JsonOptions);
    }

    public async Task<int> InstallResourceAsync(
        ModrinthProjectVersion version,
        string projectType,
        LocalVersionInfo targetVersion,
        bool installDependencies,
        int maxConcurrency,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        string subFolder = projectType switch
        {
            "resourcepack" => "resourcepacks",
            "shader" => "shaderpacks",
            _ => "mods"
        };
        string destDir = Path.Combine(targetVersion.GameDirectory, subFolder);
        Directory.CreateDirectory(destDir);

        var itemsToDownload = new List<DownloadItem>();
        var visitedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { version.ProjectId };

        void AddVersionFile(ModrinthProjectVersion ver)
        {
            var file = ver.PrimaryFile;
            if (file == null || string.IsNullOrWhiteSpace(file.Url)) return;
            file.Hashes.TryGetValue("sha1", out var sha1);
            file.Hashes.TryGetValue("sha512", out var sha512);
            var urls = BuildResourceDownloadUrls(ver, file);
            itemsToDownload.Add(new DownloadItem
            {
                DisplayName = file.Filename,
                CandidateUrls = urls,
                DestinationPath = Path.Combine(destDir, GameInstallerService.SanitizeFolderName(file.Filename)),
                ExpectedSha1 = sha1,
                ExpectedSha512 = sha512,
                ExpectedSize = file.Size
            });
        }

        AddVersionFile(version);

        // Resolve required mod dependencies automatically
        if (installDependencies && projectType == "mod" && version.Dependencies.Count > 0)
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装 {version.Name}",
                CurrentStage = "正在自动解析前置依赖模组...",
                Percent = 10
            });

            foreach (var dep in version.Dependencies.Where(d => string.Equals(d.DependencyType, "required", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    ModrinthProjectVersion? depVer = null;
                    if (!string.IsNullOrWhiteSpace(dep.VersionId))
                    {
                        depVer = await GetVersionByIdAsync(dep.VersionId, ct);
                    }
                    else if (!string.IsNullOrWhiteSpace(dep.ProjectId) && visitedProjects.Add(dep.ProjectId))
                    {
                        var candidates = await GetProjectVersionsAsync(
                            dep.ProjectId,
                            targetVersion.MinecraftVersion,
                            string.IsNullOrEmpty(targetVersion.ModrinthLoaderSlug) ? null : targetVersion.ModrinthLoaderSlug,
                            ct);
                        depVer = candidates.FirstOrDefault();
                    }

                    if (depVer != null && visitedProjects.Add(depVer.ProjectId))
                        AddVersionFile(depVer);
                    else if (depVer != null && depVer.ProjectId != version.ProjectId)
                        AddVersionFile(depVer);
                }
                catch { }
            }
        }

        await _downloader.DownloadBatchAsync(
            $"安装 {version.Name}",
            itemsToDownload,
            Math.Min(maxConcurrency, 16),
            enableChunked,
            progress,
            ct);

        return itemsToDownload.Count;
    }

    public static List<string> BuildResourceDownloadUrls(ModrinthProjectVersion ver, ModrinthFile file)
    {
        bool looksCurseForge = file.Url.Contains("forgecdn.net", StringComparison.OrdinalIgnoreCase)
                               || file.Url.Contains("/files/", StringComparison.OrdinalIgnoreCase);
        if (looksCurseForge && long.TryParse(ver.Id, out long cfFileId) && cfFileId > 0)
            return PackageImportService.BuildCurseForgeCdnUrls(cfFileId, file.Filename, file.Url);

        return MirrorService.BuildModrinthCdnUrls(file.Url);
    }

    /// <summary>
    /// Downloads a Mod / Shader / Resource Pack / Modpack file directly to any user-chosen local path
    /// (with multi-mirror China racing, SHA verification, and automatic partial cleanup on cancel).
    /// </summary>
    public async Task DownloadResourceToFileAsync(
        ModrinthProjectVersion version,
        string destinationPath,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var file = version.PrimaryFile ?? throw new InvalidOperationException("该版本没有可下载的文件");
        var urls = BuildResourceDownloadUrls(version, file);
        file.Hashes.TryGetValue("sha1", out var sha1);
        file.Hashes.TryGetValue("sha512", out var sha512);

        var item = new DownloadItem
        {
            DisplayName = file.Filename,
            CandidateUrls = urls,
            DestinationPath = destinationPath,
            ExpectedSha1 = sha1,
            ExpectedSha512 = sha512,
            ExpectedSize = file.Size
        };

        await _downloader.DownloadBatchAsync(
            $"下载 {file.Filename}",
            new List<DownloadItem> { item },
            maxConcurrency: 4,
            enableChunked: enableChunked,
            progress: progress,
            ct: ct);
    }

    /// <summary>
    /// Lists existing Minecraft world saves inside a version's gameDirectory/saves folder (sorted by most recently played).
    /// </summary>
    public static List<string> ListWorldSaves(string? gameDirectory)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(gameDirectory)) return list;
        var savesDir = Path.Combine(gameDirectory, "saves");
        if (!Directory.Exists(savesDir)) return list;

        try
        {
            var dirs = new DirectoryInfo(savesDir)
                .EnumerateDirectories()
                .Where(d => File.Exists(Path.Combine(d.FullName, "level.dat")))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .Select(d => d.Name)
                .ToList();
            list.AddRange(dirs);
        }
        catch { }
        return list;
    }

    /// <summary>
    /// Installs a Datapack (.zip) directly into a chosen Minecraft world save's saves/&lt;worldName&gt;/datapacks/ directory.
    /// </summary>
    public async Task<string> InstallDatapackAsync(
        ModrinthProjectVersion version,
        LocalVersionInfo targetVersion,
        string targetWorldName,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var file = version.PrimaryFile ?? throw new InvalidOperationException("找不到可下载的数据包文件");
        if (string.IsNullOrWhiteSpace(targetWorldName))
            throw new InvalidOperationException("请先选择一个目标存档世界。");

        var datapacksDir = Path.Combine(targetVersion.GameDirectory, "saves", targetWorldName, "datapacks");
        Directory.CreateDirectory(datapacksDir);

        var safeName = GameInstallerService.SanitizeFolderName(file.Filename);
        var destPath = Path.Combine(datapacksDir, safeName);
        await DownloadResourceToFileAsync(version, destPath, enableChunked, progress, ct);
        return destPath;
    }

    /// <summary>
    /// Downloads a Minecraft World / Map (.zip) and safely extracts the folder containing level.dat into
    /// &lt;gameDirectory&gt;/saves/&lt;uniqueWorldName&gt;/. Protects against Zip-Slip &amp; never overwrites existing saves!
    /// </summary>
    public async Task<string> InstallWorldMapAsync(
        ModrinthProjectVersion version,
        LocalVersionInfo targetVersion,
        string? customWorldName,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var file = version.PrimaryFile ?? throw new InvalidOperationException("找不到可下载的地图压缩包");
        var cacheZip = Path.Combine(_storage.CacheDirectory, $"map_{Guid.NewGuid():N}_{GameInstallerService.SanitizeFolderName(file.Filename)}");

        string baseName = !string.IsNullOrWhiteSpace(customWorldName)
            ? GameInstallerService.SanitizeFolderName(customWorldName)
            : GameInstallerService.SanitizeFolderName(Path.GetFileNameWithoutExtension(file.Filename));
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "Downloaded_World";

        var savesRoot = Path.Combine(targetVersion.GameDirectory, "saves");
        Directory.CreateDirectory(savesRoot);

        // Pick a unique world folder name so we NEVER overwrite an existing player save!
        string finalWorldName = baseName;
        int suffix = 2;
        while (Directory.Exists(Path.Combine(savesRoot, finalWorldName)))
            finalWorldName = $"{baseName}_{suffix++}";
        var finalWorldDir = Path.Combine(savesRoot, finalWorldName);

        try
        {
            await DownloadResourceToFileAsync(version, cacheZip, enableChunked, progress, ct);

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装地图 {finalWorldName}",
                CurrentStage = "正在解压地图存档到 saves 目录...",
                Percent = 92
            });

            await Task.Run(() => ExtractWorldArchiveSafe(cacheZip, finalWorldDir, ct), ct);

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装地图 {finalWorldName}",
                CurrentStage = $"地图「{finalWorldName}」已安装完成！",
                Percent = 100
            });
            return finalWorldName;
        }
        catch
        {
            DownloadEngine.TryDeleteDirectoryQuietly(finalWorldDir);
            throw;
        }
        finally
        {
            DownloadEngine.TryDeleteQuietly(cacheZip);
            DownloadEngine.TryDeleteQuietly(cacheZip + ".aether.part");
        }
    }

    public static void ExtractWorldArchiveSafe(string zipPath, string destinationWorldDir, CancellationToken ct = default)
    {
        using var archive = ZipFile.OpenRead(zipPath);

        // Locate level.dat inside archive (handles flat root, single nested folder, or deeper nested map folder!)
        var levelEntry = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name) && e.Name.Equals("level.dat", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c is '/' or '\\'))
            .FirstOrDefault();

        string rootPrefix = "";
        if (levelEntry != null)
        {
            var norm = levelEntry.FullName.Replace('\\', '/');
            int slash = norm.LastIndexOf('/');
            if (slash >= 0) rootPrefix = norm[..(slash + 1)];
        }
        else
        {
            // Fallback: if all entries share a single top-level directory, strip it cleanly
            var topDirs = archive.Entries
                .Select(e => e.FullName.Replace('\\', '/'))
                .Where(p => !string.IsNullOrWhiteSpace(p) && !p.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Contains('/') ? p[..(p.IndexOf('/') + 1)] : "")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (topDirs.Count == 1 && !string.IsNullOrEmpty(topDirs[0]))
                rootPrefix = topDirs[0];
        }

        Directory.CreateDirectory(destinationWorldDir);
        var fullDestRoot = Path.GetFullPath(destinationWorldDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        int extractedFiles = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var norm = entry.FullName.Replace('\\', '/');
            if (norm.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(rootPrefix))
            {
                if (!norm.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                norm = norm[rootPrefix.Length..];
            }
            if (string.IsNullOrWhiteSpace(norm) || norm.EndsWith('/')) continue;

            var relOs = norm.Replace('/', Path.DirectorySeparatorChar);
            var outPath = Path.GetFullPath(Path.Combine(destinationWorldDir, relOs));
            if (!outPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                continue; // Zip-Slip defense

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            entry.ExtractToFile(outPath, overwrite: true);
            extractedFiles++;
        }

        if (extractedFiles == 0)
            throw new InvalidDataException("地图压缩包内未找到有效的世界存档文件。");
    }

    /// <summary>
    /// Installs a list of user-selected Mods, Shaders, and Resource Packs directly alongside
    /// a newly installed Minecraft version, automatically resolving compatible versions,
    /// shader loader helpers (Iris/Oculus), and required dependencies!
    /// </summary>
    public async Task<(int InstalledCount, List<string> SkippedItems)> InstallBundledAddonsAsync(
        string mcDir,
        string versionId,
        string mcVersion,
        ModLoaderType loader,
        IReadOnlyList<BundledAddonSelection> addons,
        int maxConcurrency,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (addons.Count == 0)
            return (0, new List<string>());

        var versionDir = Path.Combine(mcDir, "versions", versionId);
        // Ensure isolated game directory when bundling addons with a version
        var verCfg = VersionService.LoadVersionCustomConfig(versionDir);
        verCfg.IsolateOverride = true;
        VersionService.SaveVersionCustomConfig(versionDir, verCfg);

        string loaderSlug = loader switch
        {
            ModLoaderType.Fabric => "fabric",
            ModLoaderType.Forge => "forge",
            ModLoaderType.NeoForge => "neoforge",
            ModLoaderType.Quilt => "quilt",
            _ => ""
        };

        var effectiveAddons = addons.ToList();

        // Smart helper: if user bundled a shader on a modded loader without a shader engine, auto-queue Iris / Oculus
        bool hasShader = effectiveAddons.Any(a => a.ProjectType == "shader");
        bool hasShaderEngine = effectiveAddons.Any(a =>
            a.Slug.Equals("iris", StringComparison.OrdinalIgnoreCase) ||
            a.Slug.Equals("oculus", StringComparison.OrdinalIgnoreCase));
        if (hasShader && !hasShaderEngine && loader is ModLoaderType.Fabric or ModLoaderType.NeoForge or ModLoaderType.Quilt)
        {
            effectiveAddons.Insert(0, new BundledAddonSelection { ProjectId = "iris", Slug = "iris", Title = "Iris Shaders", ProjectType = "mod" });
        }
        else if (hasShader && !hasShaderEngine && loader == ModLoaderType.Forge)
        {
            effectiveAddons.Insert(0, new BundledAddonSelection { ProjectId = "oculus", Slug = "oculus", Title = "Oculus", ProjectType = "mod" });
        }

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"装配附加内容 ({versionId})",
            CurrentStage = $"正在匹配 {effectiveAddons.Count} 项模组/光影/资源包版本...",
            Percent = 65
        });

        var downloads = new List<DownloadItem>();
        var skipped = new List<string>();
        var seenProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void QueueFile(ModrinthProjectVersion ver, string projectType)
        {
            var file = ver.PrimaryFile;
            if (file == null || string.IsNullOrWhiteSpace(file.Url)) return;
            string sub = projectType switch
            {
                "shader" => "shaderpacks",
                "resourcepack" => "resourcepacks",
                _ => "mods"
            };
            string destDir = Path.Combine(versionDir, sub);
            Directory.CreateDirectory(destDir);
            file.Hashes.TryGetValue("sha1", out var sha1);
            file.Hashes.TryGetValue("sha512", out var sha512);
            downloads.Add(new DownloadItem
            {
                DisplayName = file.Filename,
                CandidateUrls = MirrorService.BuildModrinthCdnUrls(file.Url),
                DestinationPath = Path.Combine(versionDir, sub, GameInstallerService.SanitizeFolderName(file.Filename)),
                ExpectedSha1 = sha1,
                ExpectedSha512 = sha512,
                ExpectedSize = file.Size
            });
        }

        foreach (var addon in effectiveAddons)
        {
            ct.ThrowIfCancellationRequested();
            var idOrSlug = !string.IsNullOrWhiteSpace(addon.ProjectId) ? addon.ProjectId : addon.Slug;
            if (string.IsNullOrWhiteSpace(idOrSlug) || !seenProjects.Add(idOrSlug))
                continue;

            try
            {
                List<ModrinthProjectVersion> versions;
                if (addon.ProjectType == "mod")
                {
                    if (string.IsNullOrEmpty(loaderSlug))
                    {
                        skipped.Add($"{addon.Title} (纯净原版不支持模组)");
                        continue;
                    }
                    versions = await GetProjectVersionsAsync(idOrSlug, mcVersion, loaderSlug, ct);
                }
                else
                {
                    // Shaders & resource packs work across nearby MC versions; try exact MC version first, then latest release
                    versions = await GetProjectVersionsAsync(idOrSlug, mcVersion, null, ct);
                    if (versions.Count == 0)
                        versions = await GetProjectVersionsAsync(idOrSlug, null, null, ct);
                }

                var best = versions.FirstOrDefault();
                if (best == null)
                {
                    skipped.Add($"{addon.Title} (暂不支持 {mcVersion})");
                    continue;
                }

                seenProjects.Add(best.ProjectId);
                QueueFile(best, addon.ProjectType);

                // Auto-resolve required mod dependencies (e.g. Fabric API, Sodium for Iris, etc.)
                if (addon.ProjectType == "mod" && best.Dependencies.Count > 0)
                {
                    foreach (var dep in best.Dependencies.Where(d => string.Equals(d.DependencyType, "required", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            ModrinthProjectVersion? depVer = null;
                            if (!string.IsNullOrWhiteSpace(dep.VersionId))
                            {
                                depVer = await GetVersionByIdAsync(dep.VersionId, ct);
                            }
                            else if (!string.IsNullOrWhiteSpace(dep.ProjectId) && seenProjects.Add(dep.ProjectId))
                            {
                                var depList = await GetProjectVersionsAsync(dep.ProjectId, mcVersion, loaderSlug, ct);
                                depVer = depList.FirstOrDefault();
                            }

                            if (depVer != null && seenProjects.Add(depVer.ProjectId))
                                QueueFile(depVer, "mod");
                        }
                        catch { }
                    }
                }
            }
            catch
            {
                skipped.Add(addon.Title);
            }
        }

        // Deduplicate by destination path
        var uniqueDownloads = downloads
            .GroupBy(d => d.DestinationPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (uniqueDownloads.Count > 0)
        {
            await _downloader.DownloadBatchAsync(
                $"下载附加模组与资源 ({versionId})",
                uniqueDownloads,
                Math.Min(maxConcurrency, 24),
                enableChunked,
                progress,
                ct);
        }

        return (uniqueDownloads.Count, skipped);
    }

    public static List<BundledAddonSelection> GetQuickPresetAddons(ModLoaderType loader) => loader switch
    {
        ModLoaderType.Fabric or ModLoaderType.Quilt => new List<BundledAddonSelection>
        {
            new() { ProjectId = "fabric-api", Slug = "fabric-api", Title = "Fabric API", ProjectType = "mod" },
            new() { ProjectId = "sodium", Slug = "sodium", Title = "Sodium 钠", ProjectType = "mod" },
            new() { ProjectId = "lithium", Slug = "lithium", Title = "Lithium 锂", ProjectType = "mod" },
            new() { ProjectId = "iris", Slug = "iris", Title = "Iris 光影", ProjectType = "mod" },
            new() { ProjectId = "modmenu", Slug = "modmenu", Title = "Mod Menu", ProjectType = "mod" },
            new() { ProjectId = "complementary-reimagined", Slug = "complementary-reimagined", Title = "Complementary 光影", ProjectType = "shader" }
        },
        ModLoaderType.NeoForge => new List<BundledAddonSelection>
        {
            new() { ProjectId = "sodium", Slug = "sodium", Title = "Sodium 钠", ProjectType = "mod" },
            new() { ProjectId = "iris", Slug = "iris", Title = "Iris 光影", ProjectType = "mod" },
            new() { ProjectId = "jei", Slug = "jei", Title = "JEI", ProjectType = "mod" },
            new() { ProjectId = "ferrite-core", Slug = "ferrite-core", Title = "FerriteCore", ProjectType = "mod" },
            new() { ProjectId = "complementary-reimagined", Slug = "complementary-reimagined", Title = "Complementary 光影", ProjectType = "shader" }
        },
        ModLoaderType.Forge => new List<BundledAddonSelection>
        {
            new() { ProjectId = "embeddium", Slug = "embeddium", Title = "Embeddium", ProjectType = "mod" },
            new() { ProjectId = "oculus", Slug = "oculus", Title = "Oculus 光影", ProjectType = "mod" },
            new() { ProjectId = "jei", Slug = "jei", Title = "JEI", ProjectType = "mod" },
            new() { ProjectId = "ferrite-core", Slug = "ferrite-core", Title = "FerriteCore", ProjectType = "mod" },
            new() { ProjectId = "complementary-reimagined", Slug = "complementary-reimagined", Title = "Complementary 光影", ProjectType = "shader" }
        },
        _ => new List<BundledAddonSelection>
        {
            new() { ProjectId = "complementary-reimagined", Slug = "complementary-reimagined", Title = "Complementary 光影", ProjectType = "shader" },
            new() { ProjectId = "bsl-shaders", Slug = "bsl-shaders", Title = "BSL 光影", ProjectType = "shader" },
            new() { ProjectId = "faithful-32x", Slug = "faithful-32x", Title = "Faithful 32x", ProjectType = "resourcepack" }
        }
    };

    public async Task<string> InstallModpackFromModrinthAsync(
        ModrinthProjectVersion version,
        string mcDir,
        string? customPackName,
        int maxConcurrency,
        bool enableChunked,
        string? javaExePathForProcessors,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var file = version.PrimaryFile ?? throw new InvalidOperationException("该整合包版本没有可下载的 .mrpack 文件");
        var mrpackPath = Path.Combine(_storage.CacheDirectory, GameInstallerService.SanitizeFolderName(file.Filename));
        bool mrpackExistedBefore = File.Exists(mrpackPath);

        try
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装整合包 {customPackName ?? version.Name}",
                CurrentStage = $"正在下载整合包清单 {file.Filename}...",
                Percent = 5
            });

            file.Hashes.TryGetValue("sha1", out var sha1);
            file.Hashes.TryGetValue("sha512", out var sha512);

            await _downloader.DownloadSingleAsync(new DownloadItem
            {
                DisplayName = file.Filename,
                CandidateUrls = MirrorService.BuildModrinthCdnUrls(file.Url),
                DestinationPath = mrpackPath,
                ExpectedSha1 = sha1,
                ExpectedSha512 = sha512,
                ExpectedSize = file.Size
            }, enableChunked, null, ct);

            return await InstallModpackFromFileAsync(
                mrpackPath,
                mcDir,
                customPackName,
                maxConcurrency,
                enableChunked,
                javaExePathForProcessors,
                progress,
                ct);
        }
        catch (OperationCanceledException)
        {
            if (!mrpackExistedBefore) DownloadEngine.TryDeleteQuietly(mrpackPath);
            throw;
        }
    }

    public async Task<string> InstallModpackFromFileAsync(
        string mrpackPath,
        string mcDir,
        string? customPackName,
        int maxConcurrency,
        bool enableChunked,
        string? javaExePathForProcessors,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(mrpackPath))
            throw new FileNotFoundException("找不到整合包文件", mrpackPath);

        using var zip = ZipFile.OpenRead(mrpackPath);
        var indexEntry = zip.GetEntry("modrinth.index.json")
                         ?? throw new InvalidOperationException("无效的 .mrpack 文件：缺少 modrinth.index.json");

        string indexJson;
        using (var sr = new StreamReader(indexEntry.Open(), Encoding.UTF8))
            indexJson = await sr.ReadToEndAsync(ct);

        var index = JsonSerializer.Deserialize<MrpackIndex>(indexJson, CryptoStorageService.JsonOptions)
                    ?? throw new InvalidOperationException("无法解析 modrinth.index.json");

        if (!index.Dependencies.TryGetValue("minecraft", out var mcVersion) || string.IsNullOrWhiteSpace(mcVersion))
            throw new InvalidOperationException("整合包未声明所需的 Minecraft 版本");

        var (loader, loaderVer) = ResolveMrpackLoader(index.Dependencies);
        var instanceName = GameInstallerService.SanitizeFolderName(
            !string.IsNullOrWhiteSpace(customPackName) ? customPackName : index.Name);
        var plannedInstanceDir = Path.Combine(mcDir, "versions", instanceName);
        bool instanceExistedBefore = Directory.Exists(plannedInstanceDir);

        try
        {
            // 1. Install base MC + Mod Loader into dedicated isolated version directory
            var loaderOpt = loader == ModLoaderType.Vanilla
                ? null
                : new LoaderVersionOption { Version = loaderVer!, DisplayText = loaderVer! };

            var installedId = await _installer.InstallGameAsync(
                mcDir,
                mcVersion,
                loader,
                loaderOpt,
                instanceName,
                maxConcurrency,
                enableChunked,
                javaExePathForProcessors,
                progress,
                ct);

            var instanceDir = Path.Combine(mcDir, "versions", installedId);
            // Force version isolation ON for modpacks!
            var verCfg = VersionService.LoadVersionCustomConfig(instanceDir);
            verCfg.IsolateOverride = true;
            verCfg.Notes = $"整合包: {index.Name} ({index.VersionId})";
            VersionService.SaveVersionCustomConfig(instanceDir, verCfg);

            // 2. Download all client files from mrpack
            var downloads = new List<DownloadItem>();
            var fullInstanceDir = Path.GetFullPath(instanceDir);

            foreach (var f in index.Files)
            {
                if (string.Equals(f.Env?.Client, "unsupported", StringComparison.OrdinalIgnoreCase))
                    continue;

                var destPath = Path.GetFullPath(Path.Combine(fullInstanceDir, f.Path.Replace('/', Path.DirectorySeparatorChar)));
                // Prevent Zip Slip path traversal
                if (!destPath.StartsWith(fullInstanceDir, StringComparison.OrdinalIgnoreCase))
                    continue;

                f.Hashes.TryGetValue("sha1", out var sha1);
                f.Hashes.TryGetValue("sha512", out var sha512);
                var mrUrls = new List<string>();
                foreach (var rawU in f.Downloads)
                {
                    foreach (var expanded in MirrorService.BuildModrinthCdnUrls(rawU))
                        if (!mrUrls.Contains(expanded, StringComparer.OrdinalIgnoreCase)) mrUrls.Add(expanded);
                }
                downloads.Add(new DownloadItem
                {
                    DisplayName = Path.GetFileName(destPath),
                    CandidateUrls = mrUrls,
                    DestinationPath = destPath,
                    ExpectedSha1 = sha1,
                    ExpectedSha512 = sha512,
                    ExpectedSize = f.FileSize
                });
            }

            if (downloads.Count > 0)
            {
                await _downloader.DownloadBatchAsync(
                    $"下载整合包模组 ({index.Name})",
                    downloads,
                    maxConcurrency,
                    enableChunked,
                    progress,
                    ct);
            }

            // 3. Extract overrides/ and client-overrides/
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装整合包 {index.Name}",
                CurrentStage = "正在解压整合包配置文件 (overrides)...",
                Percent = 95
            });

            await Task.Run(() =>
            {
                foreach (var prefix in new[] { "overrides/", "client-overrides/" })
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || entry.FullName.EndsWith('/'))
                            continue;

                        var rel = entry.FullName[prefix.Length..];
                        var dest = Path.GetFullPath(Path.Combine(fullInstanceDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (!dest.StartsWith(fullInstanceDir, StringComparison.OrdinalIgnoreCase))
                            continue;

                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        entry.ExtractToFile(dest, overwrite: true);
                    }
                }
            }, ct);

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装整合包 {index.Name}",
                CurrentStage = $"整合包 {installedId} 安装完成！",
                Percent = 100
            });

            return installedId;
        }
        catch (OperationCanceledException)
        {
            if (!instanceExistedBefore)
                DownloadEngine.TryDeleteDirectoryQuietly(plannedInstanceDir);
            throw;
        }
    }

    public static (ModLoaderType Loader, string? Version) ResolveMrpackLoader(Dictionary<string, string> deps)
    {
        if (deps.TryGetValue("fabric-loader", out var fabric))
            return (ModLoaderType.Fabric, fabric);
        if (deps.TryGetValue("neoforge", out var neo))
            return (ModLoaderType.NeoForge, neo);
        if (deps.TryGetValue("forge", out var forge))
            return (ModLoaderType.Forge, forge);
        if (deps.TryGetValue("quilt-loader", out var quilt))
            return (ModLoaderType.Quilt, quilt);
        return (ModLoaderType.Vanilla, null);
    }

    /// <summary>
    /// Batch-checks installed mods against Modrinth via SHA1 hashes in a single HTTP POST.
    /// Marks every mod that has a newer compatible release for the target Minecraft version & loader.
    /// </summary>
    public async Task<int> CheckModUpdatesBySha1Async(
        List<LocalModItem> mods,
        string mcVersion,
        string? loaderSlug,
        CancellationToken ct = default)
    {
        var hashToMod = new Dictionary<string, LocalModItem>(StringComparer.OrdinalIgnoreCase);
        await Task.Run(() =>
        {
            foreach (var mod in mods)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(mod.FullPath)) continue;
                try
                {
                    using var fs = File.OpenRead(mod.FullPath);
                    var hash = Convert.ToHexString(SHA1.HashData(fs)).ToLowerInvariant();
                    hashToMod[hash] = mod;
                }
                catch { }
            }
        }, ct);

        if (hashToMod.Count == 0) return 0;

        var payloadObj = new Dictionary<string, object>
        {
            ["hashes"] = hashToMod.Keys.ToList(),
            ["algorithm"] = "sha1",
            ["game_versions"] = new[] { mcVersion },
            ["loaders"] = string.IsNullOrWhiteSpace(loaderSlug)
                ? new[] { "fabric", "neoforge", "forge", "quilt" }
                : new[] { loaderSlug }
        };

        var bodyJson = JsonSerializer.Serialize(payloadObj);
        var respText = await HttpClientFactory.PostJsonWithFallbackAsync(
            MirrorService.BuildModrinthApiUrls("/version_files/update"),
            bodyJson,
            ct,
            perUrlTimeoutSec: 10);
        var map = JsonSerializer.Deserialize<Dictionary<string, ModrinthProjectVersion>>(respText, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (map == null) return 0;

        int updatesFound = 0;
        foreach (var kv in map)
        {
            if (!hashToMod.TryGetValue(kv.Key, out var mod)) continue;
            var latestFile = kv.Value.PrimaryFile;
            if (latestFile == null) continue;

            latestFile.Hashes.TryGetValue("sha1", out var latestSha1);
            if (!string.IsNullOrWhiteSpace(latestSha1) &&
                !string.Equals(latestSha1, kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                mod.LatestVersionLabel = kv.Value.VersionNumber;
                mod.LatestDownloadUrl = latestFile.Url;
                mod.LatestFileName = latestFile.Filename;
                mod.LatestSha1 = latestSha1;
                updatesFound++;
            }
        }
        return updatesFound;
    }

    public async Task ApplyModUpdateAsync(LocalModItem mod, bool enableChunked, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mod.LatestDownloadUrl) || string.IsNullOrWhiteSpace(mod.LatestFileName))
            return;

        var dir = Path.GetDirectoryName(mod.FullPath)!;
        var finalName = mod.IsEnabled ? mod.LatestFileName : mod.LatestFileName + ".disabled";
        var destPath = Path.Combine(dir, finalName);

        await _downloader.DownloadSingleAsync(new DownloadItem
        {
            DisplayName = mod.LatestFileName,
            CandidateUrls = MirrorService.BuildModrinthCdnUrls(mod.LatestDownloadUrl),
            DestinationPath = destPath,
            ExpectedSha1 = mod.LatestSha1
        }, enableChunked, null, ct);

        if (!string.Equals(mod.FullPath, destPath, StringComparison.OrdinalIgnoreCase) && File.Exists(mod.FullPath))
        {
            try { File.Delete(mod.FullPath); } catch { }
        }
    }
}
