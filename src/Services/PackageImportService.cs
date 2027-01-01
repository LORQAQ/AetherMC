using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherMC.Models;

namespace AetherMC.Services;

public enum ImportPackageKind
{
    Unknown,
    ModrinthMrpack,
    CurseForgePack,
    McbbsPack,
    MultiMcPack,
    MinecraftBundleArchive,
    LocalVersionDirectory
}

public class PackageInspectionResult
{
    public ImportPackageKind Kind { get; set; } = ImportPackageKind.Unknown;
    public string SourcePath { get; set; } = string.Empty;
    public string RootPrefix { get; set; } = string.Empty; // Inside ZIP, e.g. "" or "MyPack/"
    public string SuggestedName { get; set; } = string.Empty;
    public string? MinecraftVersion { get; set; }
    public ModLoaderType LoaderType { get; set; } = ModLoaderType.Vanilla;
    public string? LoaderVersion { get; set; }
    public string? Author { get; set; }
    public string? PackVersion { get; set; }
    public string? Description { get; set; }
    public int EstimatedModCount { get; set; }
    public List<string> DiscoveredVersions { get; set; } = new();
    public string? OverridesFolderName { get; set; } = "overrides";
    public bool IsDirectory { get; set; }

    public string KindDisplayName => Kind switch
    {
        ImportPackageKind.ModrinthMrpack => "Modrinth 整合包 (.mrpack)",
        ImportPackageKind.CurseForgePack => "CurseForge 整合包 (.zip)",
        ImportPackageKind.McbbsPack => "MCBBS / HMCL 整合包 (.zip)",
        ImportPackageKind.MultiMcPack => "MultiMC / Prism 整合包 (.zip)",
        ImportPackageKind.MinecraftBundleArchive => "成品整合包 / 版本压缩包 (.zip)",
        ImportPackageKind.LocalVersionDirectory => "本地游戏版本 / 整合包文件夹",
        _ => "未识别的格式"
    };

    public string SummaryLine
    {
        get
        {
            var parts = new List<string> { KindDisplayName };
            if (!string.IsNullOrWhiteSpace(MinecraftVersion))
                parts.Add($"MC {MinecraftVersion}");
            if (LoaderType != ModLoaderType.Vanilla)
                parts.Add(string.IsNullOrWhiteSpace(LoaderVersion) ? LoaderType.ToString() : $"{LoaderType} {LoaderVersion}");
            if (EstimatedModCount > 0)
                parts.Add($"约 {EstimatedModCount} 个模组/文件");
            if (!string.IsNullOrWhiteSpace(Author))
                parts.Add($"作者: {Author}");
            return string.Join(" · ", parts);
        }
    }
}

public class PackageImportResult
{
    public string InstalledVersionId { get; set; } = string.Empty;
    public int DownloadedModsCount { get; set; }
    public List<string> FailedFiles { get; set; } = new();
}

/// <summary>
/// Universal all-format Modpack & Local Game Version importer:
/// Modrinth (.mrpack), CurseForge (.zip), MCBBS (mcbbs.packmeta), MultiMC/Prism (mmc-pack.json),
/// Pre-packaged .minecraft / versions .zip bundles, and Local Version Folders.
/// </summary>
public class PackageImportService
{
    private readonly DownloadEngine _downloader;
    private readonly GameInstallerService _installer;
    private readonly ModrinthService _modrinth;
    private readonly VersionService _versionService;

    public PackageImportService(
        DownloadEngine downloader,
        GameInstallerService installer,
        ModrinthService modrinth,
        VersionService versionService)
    {
        _downloader = downloader;
        _installer = installer;
        _modrinth = modrinth;
        _versionService = versionService;
    }

    #region Auto-Inspection (Archive & Directory)

    public PackageInspectionResult InspectArchive(string archivePath)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("找不到指定的压缩包文件", archivePath);

        using var zip = ZipFile.OpenRead(archivePath);
        string fallbackName = GameInstallerService.SanitizeFolderName(Path.GetFileNameWithoutExtension(archivePath));

        // 1. Modrinth (.mrpack / modrinth.index.json)
        var mrEntry = FindEntryByName(zip, "modrinth.index.json", maxDepth: 2);
        if (mrEntry != null)
        {
            var index = JsonSerializer.Deserialize<MrpackIndex>(ReadEntryText(mrEntry), CryptoStorageService.JsonOptions);
            var (loader, loaderVer) = index != null ? ModrinthService.ResolveMrpackLoader(index.Dependencies) : (ModLoaderType.Vanilla, null);
            string? mcVer = index != null && index.Dependencies.TryGetValue("minecraft", out var mv) ? mv : null;
            return new PackageInspectionResult
            {
                Kind = ImportPackageKind.ModrinthMrpack,
                SourcePath = archivePath,
                RootPrefix = GetPrefixBeforeFile(mrEntry.FullName),
                SuggestedName = GameInstallerService.SanitizeFolderName(string.IsNullOrWhiteSpace(index?.Name) ? fallbackName : index!.Name),
                MinecraftVersion = mcVer,
                LoaderType = loader,
                LoaderVersion = loaderVer,
                PackVersion = index?.VersionId,
                Description = index?.Summary,
                EstimatedModCount = index?.Files.Count(f => !string.Equals(f.Env?.Client, "unsupported", StringComparison.OrdinalIgnoreCase)) ?? 0
            };
        }

        // 2. MCBBS Pack (mcbbs.packmeta)
        var mcbbsEntry = FindEntryByName(zip, "mcbbs.packmeta", maxDepth: 2);
        if (mcbbsEntry != null)
        {
            using var doc = JsonDocument.Parse(ReadEntryText(mcbbsEntry));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : fallbackName;
            var author = root.TryGetProperty("author", out var a) ? a.GetString() : null;
            var ver = root.TryGetProperty("version", out var v) ? v.GetString() : null;
            var desc = root.TryGetProperty("description", out var d) ? d.GetString() : null;
            var (mcVer, loader, loaderVer) = ParseMcbbsAddons(root);
            int fileCount = root.TryGetProperty("files", out var fl) && fl.ValueKind == JsonValueKind.Array ? fl.GetArrayLength() : 0;
            int jarCount = zip.Entries.Count(e => e.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));

            return new PackageInspectionResult
            {
                Kind = ImportPackageKind.McbbsPack,
                SourcePath = archivePath,
                RootPrefix = GetPrefixBeforeFile(mcbbsEntry.FullName),
                SuggestedName = GameInstallerService.SanitizeFolderName(string.IsNullOrWhiteSpace(name) ? fallbackName : name!),
                MinecraftVersion = mcVer,
                LoaderType = loader,
                LoaderVersion = loaderVer,
                Author = author,
                PackVersion = ver,
                Description = desc,
                EstimatedModCount = Math.Max(fileCount, jarCount)
            };
        }

        // 3. CurseForge Pack (manifest.json with minecraft.version)
        var cfEntry = FindEntryByName(zip, "manifest.json", maxDepth: 2);
        if (cfEntry != null)
        {
            try
            {
                using var doc = JsonDocument.Parse(ReadEntryText(cfEntry));
                var root = doc.RootElement;
                if (root.TryGetProperty("minecraft", out var mcObj) && mcObj.ValueKind == JsonValueKind.Object)
                {
                    var name = root.TryGetProperty("name", out var n) ? n.GetString() : fallbackName;
                    var author = root.TryGetProperty("author", out var a) ? a.GetString() : null;
                    var packVer = root.TryGetProperty("version", out var v) ? v.GetString() : null;
                    var overrides = root.TryGetProperty("overrides", out var ov) ? ov.GetString() : "overrides";
                    var mcVer = mcObj.TryGetProperty("version", out var mv) ? mv.GetString() : null;
                    var (loader, loaderVer) = ParseCurseForgeModLoaders(mcObj);
                    int fileCount = root.TryGetProperty("files", out var fl) && fl.ValueKind == JsonValueKind.Array ? fl.GetArrayLength() : 0;

                    return new PackageInspectionResult
                    {
                        Kind = ImportPackageKind.CurseForgePack,
                        SourcePath = archivePath,
                        RootPrefix = GetPrefixBeforeFile(cfEntry.FullName),
                        SuggestedName = GameInstallerService.SanitizeFolderName(string.IsNullOrWhiteSpace(name) ? fallbackName : name!),
                        MinecraftVersion = mcVer,
                        LoaderType = loader,
                        LoaderVersion = loaderVer,
                        Author = author,
                        PackVersion = packVer,
                        OverridesFolderName = string.IsNullOrWhiteSpace(overrides) ? "overrides" : overrides,
                        EstimatedModCount = fileCount
                    };
                }
            }
            catch { }
        }

        // 4. MultiMC / Prism Launcher Pack (mmc-pack.json or instance.cfg)
        var mmcEntry = FindEntryByName(zip, "mmc-pack.json", maxDepth: 2);
        var cfgEntry = FindEntryByName(zip, "instance.cfg", maxDepth: 2);
        if (mmcEntry != null || cfgEntry != null)
        {
            string prefix = GetPrefixBeforeFile((mmcEntry ?? cfgEntry)!.FullName);
            string name = fallbackName;
            if (cfgEntry != null)
            {
                foreach (var line in ReadEntryText(cfgEntry).Split('\n'))
                {
                    var t = line.Trim();
                    if (t.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = t[5..].Trim();
                        if (!string.IsNullOrWhiteSpace(val)) name = val;
                    }
                }
            }

            string? mcVer = null;
            ModLoaderType loader = ModLoaderType.Vanilla;
            string? loaderVer = null;
            if (mmcEntry != null)
                (mcVer, loader, loaderVer) = ParseMultiMcComponents(ReadEntryText(mmcEntry));

            int jarCount = zip.Entries.Count(e => e.FullName.Contains("/mods/", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));

            return new PackageInspectionResult
            {
                Kind = ImportPackageKind.MultiMcPack,
                SourcePath = archivePath,
                RootPrefix = prefix,
                SuggestedName = GameInstallerService.SanitizeFolderName(name),
                MinecraftVersion = mcVer,
                LoaderType = loader,
                LoaderVersion = loaderVer,
                EstimatedModCount = jarCount
            };
        }

        // 5. Domestic Pre-packaged .minecraft / versions/<ver>/<ver>.json / standalone <ver>.json bundle ZIP
        var bundleProbe = DetectMinecraftBundleInZip(zip, fallbackName);
        if (bundleProbe != null)
        {
            bundleProbe.SourcePath = archivePath;
            return bundleProbe;
        }

        return new PackageInspectionResult
        {
            Kind = ImportPackageKind.Unknown,
            SourcePath = archivePath,
            SuggestedName = fallbackName,
            Description = "未在压缩包内发现 Modrinth、CurseForge、MCBBS、MultiMC 整合包清单或有效的 Minecraft 版本 JSON。"
        };
    }

    public PackageInspectionResult InspectDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
            throw new DirectoryNotFoundException($"找不到目录: {directoryPath}");

        string folderName = GameInstallerService.SanitizeFolderName(Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        var result = new PackageInspectionResult
        {
            Kind = ImportPackageKind.LocalVersionDirectory,
            SourcePath = directoryPath,
            IsDirectory = true,
            SuggestedName = folderName
        };

        // Case A: Directory itself is a version folder (contains a valid MC version .json)
        var directVersionJson = FindVersionJsonInSingleFolder(directoryPath);
        if (directVersionJson != null)
        {
            var raw = VersionService.ReadVersionJson(directVersionJson);
            if (raw != null)
            {
                var (lt, lv, mv) = VersionService.DetectLoaderAndMcVersion(raw, raw, folderName);
                result.DiscoveredVersions.Add(folderName);
                result.SuggestedName = folderName;
                result.MinecraftVersion = mv;
                result.LoaderType = lt;
                result.LoaderVersion = lv;
                var modsDir = Path.Combine(directoryPath, "mods");
                result.EstimatedModCount = Directory.Exists(modsDir) ? Directory.EnumerateFiles(modsDir, "*.jar").Count() : 0;
                return result;
            }
        }

        // Case B: Directory is .minecraft, or contains .minecraft/, or contains versions/
        string? versionsRoot = ResolveVersionsRootInDirectory(directoryPath);
        if (versionsRoot != null && Directory.Exists(versionsRoot))
        {
            foreach (var sub in Directory.EnumerateDirectories(versionsRoot))
            {
                var vJson = FindVersionJsonInSingleFolder(sub);
                if (vJson != null)
                    result.DiscoveredVersions.Add(Path.GetFileName(sub));
            }

            if (result.DiscoveredVersions.Count > 0)
            {
                var primary = result.DiscoveredVersions[0];
                var pDir = Path.Combine(versionsRoot, primary);
                var raw = VersionService.ReadVersionJson(FindVersionJsonInSingleFolder(pDir)!);
                if (raw != null)
                {
                    var (lt, lv, mv) = VersionService.DetectLoaderAndMcVersion(raw, raw, primary);
                    result.MinecraftVersion = mv;
                    result.LoaderType = lt;
                    result.LoaderVersion = lv;
                }
                result.SuggestedName = result.DiscoveredVersions.Count == 1 && !folderName.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) && !folderName.Equals("versions", StringComparison.OrdinalIgnoreCase)
                    ? folderName
                    : primary;

                // Count mods either inside version or at parent .minecraft/mods
                var mcRoot = Path.GetDirectoryName(versionsRoot)!;
                int m1 = Directory.Exists(Path.Combine(pDir, "mods")) ? Directory.EnumerateFiles(Path.Combine(pDir, "mods"), "*.jar").Count() : 0;
                int m2 = Directory.Exists(Path.Combine(mcRoot, "mods")) ? Directory.EnumerateFiles(Path.Combine(mcRoot, "mods"), "*.jar").Count() : 0;
                result.EstimatedModCount = Math.Max(m1, m2);
                return result;
            }
        }

        result.Kind = ImportPackageKind.Unknown;
        result.Description = "所选文件夹中未发现有效的 Minecraft 版本（未找到版本 .json 或 versions/ 子目录）。";
        return result;
    }

    #endregion

    #region Unified Import Execution

    public async Task<PackageImportResult> ImportAsync(
        PackageInspectionResult inspection,
        string targetMcDir,
        string customInstanceName,
        string? selectedVersionInsideBundle,
        bool forceIsolation,
        bool autoCompleteFiles,
        int maxConcurrency,
        bool enableChunked,
        string? javaExePath,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var safeName = GameInstallerService.SanitizeFolderName(
            string.IsNullOrWhiteSpace(customInstanceName) ? inspection.SuggestedName : customInstanceName);
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = $"Imported_{DateTime.Now:MMdd_HHmm}";

        var plannedDir = Path.Combine(targetMcDir, "versions", safeName);
        bool dirExistedBefore = Directory.Exists(plannedDir);

        try
        {
            return inspection.Kind switch
            {
                ImportPackageKind.ModrinthMrpack => await ImportModrinthAsync(inspection, targetMcDir, safeName, maxConcurrency, enableChunked, javaExePath, progress, ct),
                ImportPackageKind.CurseForgePack => await ImportCurseForgeAsync(inspection, targetMcDir, safeName, maxConcurrency, enableChunked, javaExePath, progress, ct),
                ImportPackageKind.McbbsPack => await ImportMcbbsAsync(inspection, targetMcDir, safeName, maxConcurrency, enableChunked, javaExePath, progress, ct),
                ImportPackageKind.MultiMcPack => await ImportMultiMcAsync(inspection, targetMcDir, safeName, maxConcurrency, enableChunked, javaExePath, progress, ct),
                ImportPackageKind.MinecraftBundleArchive => await ImportMinecraftBundleArchiveAsync(inspection, targetMcDir, safeName, selectedVersionInsideBundle, forceIsolation, autoCompleteFiles, maxConcurrency, enableChunked, progress, ct),
                ImportPackageKind.LocalVersionDirectory => await ImportLocalDirectoryAsync(inspection, targetMcDir, safeName, selectedVersionInsideBundle, forceIsolation, autoCompleteFiles, maxConcurrency, enableChunked, progress, ct),
                _ => throw new NotSupportedException("不支持导入该格式的压缩包或目录。")
            };
        }
        catch (OperationCanceledException)
        {
            if (!dirExistedBefore)
                DownloadEngine.TryDeleteDirectoryQuietly(plannedDir);
            throw;
        }
    }

    private async Task<PackageImportResult> ImportModrinthAsync(
        PackageInspectionResult info, string mcDir, string name,
        int maxConcurrency, bool enableChunked, string? javaExe,
        IProgress<DownloadProgressSnapshot>? progress, CancellationToken ct)
    {
        var id = await _modrinth.InstallModpackFromFileAsync(info.SourcePath, mcDir, name, maxConcurrency, enableChunked, javaExe, progress, ct);
        return new PackageImportResult { InstalledVersionId = id, DownloadedModsCount = info.EstimatedModCount };
    }

    private async Task<PackageImportResult> ImportCurseForgeAsync(
        PackageInspectionResult info, string mcDir, string name,
        int maxConcurrency, bool enableChunked, string? javaExe,
        IProgress<DownloadProgressSnapshot>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(info.SourcePath);
        var manifestEntry = FindEntryByName(zip, "manifest.json", 2)
                            ?? throw new InvalidOperationException("缺少 CurseForge manifest.json");
        using var doc = JsonDocument.Parse(ReadEntryText(manifestEntry));
        var root = doc.RootElement;

        string mcVer = info.MinecraftVersion ?? throw new InvalidOperationException("CurseForge 清单缺少 Minecraft 版本");

        // 1. Install base MC + Mod Loader into dedicated isolated directory
        var loaderOpt = info.LoaderType == ModLoaderType.Vanilla
            ? null
            : new LoaderVersionOption { Version = info.LoaderVersion!, DisplayText = info.LoaderVersion! };

        var installedId = await _installer.InstallGameAsync(
            mcDir, mcVer, info.LoaderType, loaderOpt, name,
            maxConcurrency, enableChunked, javaExe, progress, ct);

        var instanceDir = Path.Combine(mcDir, "versions", installedId);
        MarkVersionIsolated(instanceDir, $"CurseForge 整合包: {info.SuggestedName} {info.PackVersion}");

        // 2. Parse file IDs and resolve download URLs via CurseTools / CFWidget
        var fileRefs = new List<(long ProjectId, long FileId)>();
        if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filesEl.EnumerateArray())
            {
                if (f.TryGetProperty("projectID", out var pid) && f.TryGetProperty("fileID", out var fid))
                    fileRefs.Add((pid.GetInt64(), fid.GetInt64()));
            }
        }

        var (dlItems, failedList) = await ResolveCurseForgeDownloadsAsync(fileRefs, instanceDir, progress, ct);

        if (dlItems.Count > 0)
        {
            await _downloader.DownloadBatchAsync(
                $"下载 CurseForge 模组 ({name})",
                dlItems,
                Math.Min(maxConcurrency, 32),
                enableChunked,
                progress,
                ct);
        }

        // 3. Extract overrides/
        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"导入 {name}",
            CurrentStage = "正在解压整合包 overrides 配置与自带资源...",
            Percent = 94
        });

        string ovPrefix = info.RootPrefix + (info.OverridesFolderName ?? "overrides").Trim('/') + "/";
        await ExtractZipSubtreeAsync(zip, ovPrefix, instanceDir, ct);

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"导入 {name}",
            CurrentStage = $"CurseForge 整合包「{installedId}」导入完成！",
            Percent = 100
        });

        return new PackageImportResult
        {
            InstalledVersionId = installedId,
            DownloadedModsCount = dlItems.Count,
            FailedFiles = failedList
        };
    }

    private async Task<PackageImportResult> ImportMcbbsAsync(
        PackageInspectionResult info, string mcDir, string name,
        int maxConcurrency, bool enableChunked, string? javaExe,
        IProgress<DownloadProgressSnapshot>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(info.SourcePath);
        var metaEntry = FindEntryByName(zip, "mcbbs.packmeta", 2)
                        ?? throw new InvalidOperationException("缺少 mcbbs.packmeta");
        using var doc = JsonDocument.Parse(ReadEntryText(metaEntry));
        var root = doc.RootElement;

        string mcVer = info.MinecraftVersion ?? throw new InvalidOperationException("mcbbs.packmeta 未声明 Minecraft 版本");
        var loaderOpt = info.LoaderType == ModLoaderType.Vanilla
            ? null
            : new LoaderVersionOption { Version = info.LoaderVersion!, DisplayText = info.LoaderVersion! };

        var installedId = await _installer.InstallGameAsync(
            mcDir, mcVer, info.LoaderType, loaderOpt, name,
            maxConcurrency, enableChunked, javaExe, progress, ct);

        var instanceDir = Path.Combine(mcDir, "versions", installedId);
        MarkVersionIsolated(instanceDir, $"MCBBS 整合包: {info.SuggestedName} {info.PackVersion}");

        // Resolve any CurseForge or direct files listed in mcbbs.packmeta
        var cfRefs = new List<(long ProjectId, long FileId)>();
        var directDownloads = new List<DownloadItem>();
        if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filesEl.EnumerateArray())
            {
                var type = f.TryGetProperty("type", out var t) ? t.GetString() : "";
                if (string.Equals(type, "curse", StringComparison.OrdinalIgnoreCase) &&
                    f.TryGetProperty("projectID", out var pid) && f.TryGetProperty("fileID", out var fid))
                {
                    cfRefs.Add((pid.GetInt64(), fid.GetInt64()));
                }
                else if (f.TryGetProperty("path", out var pEl) && f.TryGetProperty("downloads", out var dlEl) && dlEl.ValueKind == JsonValueKind.Array)
                {
                    var rel = pEl.GetString()!;
                    var dest = SafeCombine(instanceDir, rel);
                    if (dest != null)
                    {
                        var urls = dlEl.EnumerateArray().Select(u => u.GetString() ?? "").Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
                        string? sha1 = f.TryGetProperty("hash", out var h) ? h.GetString() : null;
                        if (urls.Count > 0)
                            directDownloads.Add(new DownloadItem { DisplayName = Path.GetFileName(dest), CandidateUrls = urls, DestinationPath = dest, ExpectedSha1 = sha1 });
                    }
                }
            }
        }

        var (cfItems, failedList) = await ResolveCurseForgeDownloadsAsync(cfRefs, instanceDir, progress, ct);
        directDownloads.AddRange(cfItems);

        if (directDownloads.Count > 0)
            await _downloader.DownloadBatchAsync($"下载整合包模组 ({name})", directDownloads, Math.Min(maxConcurrency, 32), enableChunked, progress, ct);

        progress?.Report(new DownloadProgressSnapshot { TaskName = $"导入 {name}", CurrentStage = "正在解压 overrides 文件...", Percent = 94 });
        await ExtractZipSubtreeAsync(zip, info.RootPrefix + "overrides/", instanceDir, ct);

        progress?.Report(new DownloadProgressSnapshot { TaskName = $"导入 {name}", CurrentStage = $"MCBBS 整合包「{installedId}」导入完成！", Percent = 100 });
        return new PackageImportResult { InstalledVersionId = installedId, DownloadedModsCount = directDownloads.Count, FailedFiles = failedList };
    }

    private async Task<PackageImportResult> ImportMultiMcAsync(
        PackageInspectionResult info, string mcDir, string name,
        int maxConcurrency, bool enableChunked, string? javaExe,
        IProgress<DownloadProgressSnapshot>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(info.SourcePath);
        string mcVer = info.MinecraftVersion ?? throw new InvalidOperationException("MultiMC/Prism 整合包缺少 Minecraft 版本信息");

        var loaderOpt = info.LoaderType == ModLoaderType.Vanilla
            ? null
            : new LoaderVersionOption { Version = info.LoaderVersion!, DisplayText = info.LoaderVersion! };

        var installedId = await _installer.InstallGameAsync(
            mcDir, mcVer, info.LoaderType, loaderOpt, name,
            maxConcurrency, enableChunked, javaExe, progress, ct);

        var instanceDir = Path.Combine(mcDir, "versions", installedId);
        MarkVersionIsolated(instanceDir, $"MultiMC / Prism 整合包: {info.SuggestedName}");

        progress?.Report(new DownloadProgressSnapshot { TaskName = $"导入 {name}", CurrentStage = "正在解压 MultiMC/Prism 实例文件 (.minecraft)...", Percent = 90 });

        bool extractedDot = await ExtractZipSubtreeAsync(zip, info.RootPrefix + ".minecraft/", instanceDir, ct);
        if (!extractedDot)
            await ExtractZipSubtreeAsync(zip, info.RootPrefix + "minecraft/", instanceDir, ct);

        progress?.Report(new DownloadProgressSnapshot { TaskName = $"导入 {name}", CurrentStage = $"MultiMC 整合包「{installedId}」导入完成！", Percent = 100 });
        return new PackageImportResult { InstalledVersionId = installedId, DownloadedModsCount = info.EstimatedModCount };
    }

    private async Task<PackageImportResult> ImportMinecraftBundleArchiveAsync(
        PackageInspectionResult info,
        string mcDir,
        string targetName,
        string? selectedVersionInsideBundle,
        bool forceIsolation,
        bool autoCompleteFiles,
        int maxConcurrency,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(mcDir);
        string versionToImport = !string.IsNullOrWhiteSpace(selectedVersionInsideBundle)
            ? selectedVersionInsideBundle
            : info.DiscoveredVersions.FirstOrDefault() ?? targetName;

        string targetVersionDir = Path.Combine(mcDir, "versions", targetName);
        if (Directory.Exists(targetVersionDir))
            targetName = $"{targetName}_{DateTime.Now:HHmmss}";
        targetVersionDir = Path.Combine(mcDir, "versions", targetName);
        Directory.CreateDirectory(targetVersionDir);

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"导入 {targetName}",
            CurrentStage = "正在解压整合包/版本核心与资源文件...",
            Percent = 18
        });

        using var zip = ZipFile.OpenRead(info.SourcePath);

        // Determine if archive has a versions/<ver>/ folder or is a flat single-version archive
        string versionPrefix = info.RootPrefix + $"versions/{versionToImport}/";
        bool hasVersionsSubfolder = zip.Entries.Any(e => e.FullName.StartsWith(versionPrefix, StringComparison.OrdinalIgnoreCase));

        await Task.Run(() =>
        {
            // 1. Merge bundled libraries/ and assets/ without overwriting existing files
            MergeZipFolderNonDestructive(zip, info.RootPrefix + "libraries/", Path.Combine(mcDir, "libraries"));
            MergeZipFolderNonDestructive(zip, info.RootPrefix + "assets/", Path.Combine(mcDir, "assets"));

            // Also copy parent vanilla version if inheritsFrom exists in the bundle!
            string? inheritedId = null;

            if (hasVersionsSubfolder)
            {
                ExtractZipSubtreeSync(zip, versionPrefix, targetVersionDir);
                inheritedId = RewriteImportedVersionJson(targetVersionDir, versionToImport, targetName);

                if (!string.IsNullOrWhiteSpace(inheritedId))
                {
                    var parentDir = Path.Combine(mcDir, "versions", inheritedId);
                    if (!Directory.Exists(parentDir))
                    {
                        string parentPrefix = info.RootPrefix + $"versions/{inheritedId}/";
                        if (zip.Entries.Any(e => e.FullName.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase)))
                        {
                            Directory.CreateDirectory(parentDir);
                            ExtractZipSubtreeSync(zip, parentPrefix, parentDir);
                        }
                    }
                }

                // If bundle has root-level mods/config/saves/resourcepacks/shaderpacks/options.txt,
                // move them directly into the new isolated version folder so they stay self-contained!
                string[] gameDataFolders = { "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "saves", "kubejs", "scripts", "schematics" };
                foreach (var gf in gameDataFolders)
                {
                    string gfPrefix = info.RootPrefix + gf + "/";
                    if (zip.Entries.Any(e => e.FullName.StartsWith(gfPrefix, StringComparison.OrdinalIgnoreCase)))
                        ExtractZipSubtreeSync(zip, gfPrefix, Path.Combine(targetVersionDir, gf));
                }
                foreach (var rootFile in new[] { "options.txt", "optionsof.txt", "optionsshaders.txt", "servers.dat" })
                {
                    var rfEntry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, info.RootPrefix + rootFile, StringComparison.OrdinalIgnoreCase));
                    if (rfEntry != null)
                        rfEntry.ExtractToFile(Path.Combine(targetVersionDir, rootFile), overwrite: true);
                }
            }
            else
            {
                // Flat version archive: extract directly into targetVersionDir
                ExtractZipSubtreeSync(zip, info.RootPrefix, targetVersionDir);
                RewriteImportedVersionJson(targetVersionDir, versionToImport, targetName);
            }
        }, ct);

        if (forceIsolation)
            MarkVersionIsolated(targetVersionDir, $"从压缩包导入: {Path.GetFileName(info.SourcePath)}");

        // Ensure inherited vanilla JSON exists if not bundled
        var rawImported = VersionService.ReadVersionJson(Path.Combine(targetVersionDir, $"{targetName}.json"));
        if (!string.IsNullOrWhiteSpace(rawImported?.InheritsFrom))
        {
            try { await _installer.EnsureVanillaVersionJsonAsync(mcDir, rawImported.InheritsFrom, ct); } catch { }
        }

        if (autoCompleteFiles)
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"导入 {targetName}",
                CurrentStage = "正在校验并自动补全缺失的依赖库与资源文件...",
                Percent = 55
            });
            await _installer.CompleteVersionFilesAsync(mcDir, targetName, maxConcurrency, enableChunked, progress, ct);
        }

        progress?.Report(new DownloadProgressSnapshot { TaskName = $"导入 {targetName}", CurrentStage = $"「{targetName}」导入完成！", Percent = 100 });
        return new PackageImportResult { InstalledVersionId = targetName };
    }

    private async Task<PackageImportResult> ImportLocalDirectoryAsync(
        PackageInspectionResult info,
        string targetMcDir,
        string targetName,
        string? selectedVersionInsideBundle,
        bool forceIsolation,
        bool autoCompleteFiles,
        int maxConcurrency,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(targetMcDir);
        string srcPath = info.SourcePath;

        string targetVersionDir = Path.Combine(targetMcDir, "versions", targetName);
        if (Directory.Exists(targetVersionDir))
            targetName = $"{targetName}_{DateTime.Now:HHmmss}";
        targetVersionDir = Path.Combine(targetMcDir, "versions", targetName);
        Directory.CreateDirectory(targetVersionDir);

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"导入本地版本 {targetName}",
            CurrentStage = "正在复制版本文件与模组配置...",
            Percent = 20
        });

        string sourceVersionName = !string.IsNullOrWhiteSpace(selectedVersionInsideBundle)
            ? selectedVersionInsideBundle
            : info.DiscoveredVersions.FirstOrDefault() ?? targetName;

        await Task.Run(() =>
        {
            var directJson = FindVersionJsonInSingleFolder(srcPath);
            if (directJson != null)
            {
                CopyDirectoryRecursive(srcPath, targetVersionDir, overwriteExisting: true);
                var oldId = Path.GetFileNameWithoutExtension(directJson);
                RewriteImportedVersionJson(targetVersionDir, oldId, targetName);
            }
            else
            {
                var versionsRoot = ResolveVersionsRootInDirectory(srcPath)
                                   ?? throw new InvalidOperationException("未找到有效的 versions 目录");
                var mcRoot = Path.GetDirectoryName(versionsRoot)!;
                var srcVerDir = Path.Combine(versionsRoot, sourceVersionName);
                if (!Directory.Exists(srcVerDir))
                    throw new DirectoryNotFoundException($"未找到版本目录: {srcVerDir}");

                // Merge local libraries/ & assets/ if present (non-destructive)
                var srcLibs = Path.Combine(mcRoot, "libraries");
                if (Directory.Exists(srcLibs))
                    CopyDirectoryRecursive(srcLibs, Path.Combine(targetMcDir, "libraries"), overwriteExisting: false);
                var srcAssets = Path.Combine(mcRoot, "assets");
                if (Directory.Exists(srcAssets))
                    CopyDirectoryRecursive(srcAssets, Path.Combine(targetMcDir, "assets"), overwriteExisting: false);

                CopyDirectoryRecursive(srcVerDir, targetVersionDir, overwriteExisting: true);
                var inheritedId = RewriteImportedVersionJson(targetVersionDir, sourceVersionName, targetName);

                // Copy inherited vanilla version if present locally and missing in target
                if (!string.IsNullOrWhiteSpace(inheritedId))
                {
                    var srcParent = Path.Combine(versionsRoot, inheritedId);
                    var dstParent = Path.Combine(targetMcDir, "versions", inheritedId);
                    if (Directory.Exists(srcParent) && !Directory.Exists(dstParent))
                        CopyDirectoryRecursive(srcParent, dstParent, overwriteExisting: false);
                }

                // If source .minecraft had shared mods/config/saves/packs and version didn't already have its own, copy into isolated folder
                string[] gameDataFolders = { "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "saves", "kubejs", "scripts" };
                foreach (var gf in gameDataFolders)
                {
                    var srcGf = Path.Combine(mcRoot, gf);
                    var dstGf = Path.Combine(targetVersionDir, gf);
                    if (Directory.Exists(srcGf) && !Directory.Exists(dstGf))
                        CopyDirectoryRecursive(srcGf, dstGf, overwriteExisting: false);
                }
            }
        }, ct);

        if (forceIsolation)
            MarkVersionIsolated(targetVersionDir, $"从本地目录导入: {srcPath}");

        var rawImported = VersionService.ReadVersionJson(Path.Combine(targetVersionDir, $"{targetName}.json"));
        if (!string.IsNullOrWhiteSpace(rawImported?.InheritsFrom))
        {
            try { await _installer.EnsureVanillaVersionJsonAsync(targetMcDir, rawImported.InheritsFrom, ct); } catch { }
        }

        if (autoCompleteFiles)
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"导入本地版本 {targetName}",
                CurrentStage = "正在校验并高速补全缺失的库与资源...",
                Percent = 60
            });
            await _installer.CompleteVersionFilesAsync(targetMcDir, targetName, maxConcurrency, enableChunked, progress, ct);
        }

        progress?.Report(new DownloadProgressSnapshot { TaskName = $"导入本地版本 {targetName}", CurrentStage = $"版本「{targetName}」已导入并就绪！", Percent = 100 });
        return new PackageImportResult { InstalledVersionId = targetName };
    }

    /// <summary>
    /// Bonus: Export any installed version as a clean portable ZIP bundle that can be shared & re-imported in 1 click.
    /// </summary>
    public static async Task ExportVersionAsZipAsync(
        LocalVersionInfo version,
        string destinationZipPath,
        bool includeSaves = false,
        CancellationToken ct = default)
    {
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        await Task.Run(() =>
        {
            using var zip = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);
            string verPrefix = $"versions/{version.Id}/";

            // Include version json + jar (skip natives & logs & crash-reports)
            foreach (var file in Directory.EnumerateFiles(version.VersionDirectory))
            {
                var fn = Path.GetFileName(file);
                if (fn.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || fn.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    zip.CreateEntryFromFile(file, verPrefix + fn, CompressionLevel.Optimal);
            }

            // Include mods, config, resourcepacks, shaderpacks, options.txt, and optionally saves
            var folders = new List<string> { "mods", "config", "defaultconfigs", "resourcepacks", "shaderpacks", "kubejs", "scripts" };
            if (includeSaves) folders.Add("saves");

            foreach (var sub in folders)
            {
                var dir = Path.Combine(version.GameDirectory, sub);
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(version.GameDirectory, f).Replace('\\', '/');
                    zip.CreateEntryFromFile(f, verPrefix + rel, CompressionLevel.Optimal);
                }
            }

            foreach (var opt in new[] { "options.txt", "optionsof.txt", "optionsshaders.txt" })
            {
                var p = Path.Combine(version.GameDirectory, opt);
                if (File.Exists(p))
                    zip.CreateEntryFromFile(p, verPrefix + opt, CompressionLevel.Optimal);
            }
        }, ct);
    }

    #endregion

    #region CurseForge File Resolution (CurseTools + CFWidget + ForgeCDN Fallback)

    private static async Task<(List<DownloadItem> Items, List<string> Failed)> ResolveCurseForgeDownloadsAsync(
        List<(long ProjectId, long FileId)> fileRefs,
        string instanceDir,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var items = new ConcurrentBag<DownloadItem>();
        var failed = new ConcurrentBag<string>();
        if (fileRefs.Count == 0)
            return (new List<DownloadItem>(), new List<string>());

        int resolved = 0;
        int total = fileRefs.Count;

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = "解析 CurseForge 模组清单",
            CurrentStage = $"正在批量极速解析 {total} 个 CurseForge 文件元数据...",
            CompletedFiles = 0,
            TotalFiles = total,
            Percent = 32
        });

        // Fast Path: Batch POST /v1/mods/files in chunks of 100 (resolves 500 mods in ~1.5s instead of 40s!)
        var resolvedFileIds = new ConcurrentDictionary<long, byte>();
        var batches = fileRefs.Select(f => f.FileId).Distinct().Chunk(100).ToList();
        await Parallel.ForEachAsync(batches, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (chunk, token) =>
            {
                try
                {
                    var payload = JsonSerializer.Serialize(new { fileIds = chunk });
                    string? json = null;
                    foreach (var postUrl in MirrorService.BuildCurseForgeApiUrls("/mods/files"))
                    {
                        foreach (var hc in HttpClientFactory.HasActiveSystemProxy
                            ? new[] { HttpClientFactory.Client, HttpClientFactory.DirectApiClient }
                            : new[] { HttpClientFactory.Client })
                        {
                            try
                            {
                                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                                cts.CancelAfter(TimeSpan.FromSeconds(10));
                                using var content = new System.Net.Http.StringContent(payload, Encoding.UTF8, "application/json");
                                using var resp = await hc.PostAsync(postUrl, content, cts.Token);
                                if (resp.IsSuccessStatusCode)
                                {
                                    json = await resp.Content.ReadAsStringAsync(cts.Token);
                                    break;
                                }
                            }
                            catch { }
                        }
                        if (!string.IsNullOrWhiteSpace(json)) break;
                    }
                    if (string.IsNullOrWhiteSpace(json)) return;
                    using var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
                        return;

                    foreach (var data in dataArr.EnumerateArray())
                    {
                        long fId = data.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                        string? fileName = data.TryGetProperty("fileName", out var fn) ? fn.GetString() : null;
                        if (fId <= 0 || string.IsNullOrWhiteSpace(fileName)) continue;

                        string? downloadUrl = data.TryGetProperty("downloadUrl", out var du) && du.ValueKind == JsonValueKind.String ? du.GetString() : null;
                        long fileLength = data.TryGetProperty("fileLength", out var fl) ? fl.GetInt64() : 0;
                        string? sha1 = null;
                        if (data.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var h in hashes.EnumerateArray())
                            {
                                if (h.TryGetProperty("algo", out var algo) && algo.GetInt32() == 1 &&
                                    h.TryGetProperty("value", out var val))
                                {
                                    sha1 = val.GetString();
                                    break;
                                }
                            }
                        }

                        var urls = BuildCurseForgeCdnUrls(fId, fileName, downloadUrl);
                        string subFolder = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            ? (fileName.Contains("shader", StringComparison.OrdinalIgnoreCase) ? "shaderpacks" : "resourcepacks")
                            : "mods";
                        string dest = Path.Combine(instanceDir, subFolder, GameInstallerService.SanitizeFolderName(fileName));

                        if (resolvedFileIds.TryAdd(fId, 0))
                        {
                            items.Add(new DownloadItem
                            {
                                DisplayName = fileName,
                                CandidateUrls = urls,
                                DestinationPath = dest,
                                ExpectedSha1 = sha1,
                                ExpectedSize = fileLength
                            });
                            int done = Interlocked.Increment(ref resolved);
                            if (done % 25 == 0 || done == total)
                            {
                                progress?.Report(new DownloadProgressSnapshot
                                {
                                    TaskName = "解析 CurseForge 模组清单",
                                    CurrentStage = $"已批量解析 CurseForge 模组 ({done}/{total})...",
                                    CompletedFiles = done,
                                    TotalFiles = total,
                                    Percent = 32 + (done * 22.0 / total)
                                });
                            }
                        }
                    }
                }
                catch { }
            });

        // Fallback: individually resolve any IDs missed by the batch endpoint
        var remainingRefs = fileRefs.Where(rf => !resolvedFileIds.ContainsKey(rf.FileId)).ToList();
        if (remainingRefs.Count > 0)
        {
            await Parallel.ForEachAsync(remainingRefs, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct },
                async (rf, token) =>
                {
                    try
                    {
                        var item = await ResolveSingleCurseForgeFileAsync(rf.ProjectId, rf.FileId, instanceDir, token);
                        if (item != null)
                            items.Add(item);
                        else
                            failed.Add($"Project #{rf.ProjectId} / File #{rf.FileId}");
                    }
                    catch
                    {
                        failed.Add($"Project #{rf.ProjectId} / File #{rf.FileId}");
                    }

                    int done = Interlocked.Increment(ref resolved);
                    if (done % 5 == 0 || done == total)
                    {
                        progress?.Report(new DownloadProgressSnapshot
                        {
                            TaskName = "解析 CurseForge 模组清单",
                            CurrentStage = $"已解析 CurseForge 模组 ({done}/{total})...",
                            CompletedFiles = done,
                            TotalFiles = total,
                            Percent = 32 + (done * 22.0 / total)
                        });
                    }
                });
        }

        return (items.ToList(), failed.ToList());
    }

    private static async Task<DownloadItem?> ResolveSingleCurseForgeFileAsync(
        long projectId,
        long fileId,
        string instanceDir,
        CancellationToken ct)
    {
        string? fileName = null;
        string? downloadUrl = null;
        string? sha1 = null;
        long fileLength = 0;

        // Primary: MCIM China mirror -> CurseTools fallback (works natively in China without VPN!)
        try
        {
            var json = await HttpClientFactory.GetStringWithFallbackAsync(
                MirrorService.BuildCurseForgeApiUrls($"/mods/{projectId}/files/{fileId}"), ct, perUrlTimeoutSec: 8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data))
            {
                fileName = data.TryGetProperty("fileName", out var fn) ? fn.GetString() : null;
                downloadUrl = data.TryGetProperty("downloadUrl", out var du) && du.ValueKind == JsonValueKind.String ? du.GetString() : null;
                fileLength = data.TryGetProperty("fileLength", out var fl) ? fl.GetInt64() : 0;
                if (data.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var h in hashes.EnumerateArray())
                    {
                        if (h.TryGetProperty("algo", out var algo) && algo.GetInt32() == 1 &&
                            h.TryGetProperty("value", out var val))
                        {
                            sha1 = val.GetString();
                            break;
                        }
                    }
                }
            }
        }
        catch { }

        // Fallback: api.cfwidget.com
        if (string.IsNullOrWhiteSpace(fileName))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(12));
                var json = await HttpClientFactory.Client.GetStringAsync($"https://api.cfwidget.com/{projectId}", cts.Token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in files.EnumerateArray())
                    {
                        if (f.TryGetProperty("id", out var idEl) && idEl.GetInt64() == fileId)
                        {
                            fileName = f.TryGetProperty("name", out var n) ? n.GetString() : null;
                            fileLength = f.TryGetProperty("filesize", out var fs) ? fs.GetInt64() : 0;
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        var urls = BuildCurseForgeCdnUrls(fileId, fileName, downloadUrl);
        string subFolder = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? (fileName.Contains("shader", StringComparison.OrdinalIgnoreCase) ? "shaderpacks" : "resourcepacks")
            : "mods";

        string dest = Path.Combine(instanceDir, subFolder, GameInstallerService.SanitizeFolderName(fileName));
        return new DownloadItem
        {
            DisplayName = fileName,
            CandidateUrls = urls,
            DestinationPath = dest,
            ExpectedSha1 = sha1,
            ExpectedSize = fileLength
        };
    }

    public static List<string> BuildCurseForgeCdnUrls(long fileId, string fileName, string? explicitUrl = null)
    {
        var list = new List<string>();
        long p1 = fileId / 1000;
        long p2 = fileId % 1000;
        string encodedName = Uri.EscapeDataString(fileName);
        string media = $"https://mediafilez.forgecdn.net/files/{p1}/{p2}/{encodedName}";
        string mcim = $"{MirrorService.McimBase}/files/{p1}/{p2}/{encodedName}";
        string edge = $"https://edge.forgecdn.net/files/{p1}/{p2}/{encodedName}";

        bool isZh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        // Both MCIM and mediafilez.forgecdn.net work directly in China without VPN (edge.forgecdn.net returns 404 for many newer files!)
        if (isZh)
        {
            list.Add(mcim);
            list.Add(media);
        }
        else
        {
            list.Add(media);
            list.Add(mcim);
        }

        if (!string.IsNullOrWhiteSpace(explicitUrl) && !list.Contains(explicitUrl, StringComparer.OrdinalIgnoreCase))
            list.Add(explicitUrl);

        if (!list.Contains(edge, StringComparer.OrdinalIgnoreCase)) list.Add(edge);
        return list;
    }

    #endregion

    #region Parsers & File Helpers

    public static (ModLoaderType Loader, string? Version) ParseCurseForgeModLoaders(JsonElement mcObj)
    {
        if (!mcObj.TryGetProperty("modLoaders", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return (ModLoaderType.Vanilla, null);

        string? loaderId = null;
        foreach (var el in arr.EnumerateArray())
        {
            var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            bool primary = el.TryGetProperty("primary", out var pEl) && pEl.GetBoolean();
            if (primary && !string.IsNullOrWhiteSpace(id)) { loaderId = id; break; }
            loaderId ??= id;
        }

        if (string.IsNullOrWhiteSpace(loaderId)) return (ModLoaderType.Vanilla, null);
        if (loaderId.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase)) return (ModLoaderType.NeoForge, loaderId["neoforge-".Length..]);
        if (loaderId.StartsWith("forge-", StringComparison.OrdinalIgnoreCase)) return (ModLoaderType.Forge, loaderId["forge-".Length..]);
        if (loaderId.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase)) return (ModLoaderType.Fabric, loaderId["fabric-".Length..]);
        if (loaderId.StartsWith("quilt-", StringComparison.OrdinalIgnoreCase)) return (ModLoaderType.Quilt, loaderId["quilt-".Length..]);
        return (ModLoaderType.Vanilla, null);
    }

    public static (string? McVer, ModLoaderType Loader, string? LoaderVer) ParseMcbbsAddons(JsonElement root)
    {
        string? mcVer = null;
        ModLoaderType loader = ModLoaderType.Vanilla;
        string? loaderVer = null;

        if (root.TryGetProperty("addons", out var addons) && addons.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in addons.EnumerateArray())
            {
                var id = a.TryGetProperty("id", out var idEl) ? idEl.GetString() : "";
                var ver = a.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
                if (string.Equals(id, "game", StringComparison.OrdinalIgnoreCase)) mcVer = ver;
                else if (string.Equals(id, "neoforge", StringComparison.OrdinalIgnoreCase)) { loader = ModLoaderType.NeoForge; loaderVer = ver; }
                else if (string.Equals(id, "forge", StringComparison.OrdinalIgnoreCase)) { loader = ModLoaderType.Forge; loaderVer = ver; }
                else if (string.Equals(id, "fabric", StringComparison.OrdinalIgnoreCase)) { loader = ModLoaderType.Fabric; loaderVer = ver; }
                else if (string.Equals(id, "quilt", StringComparison.OrdinalIgnoreCase)) { loader = ModLoaderType.Quilt; loaderVer = ver; }
                else if (string.Equals(id, "optifine", StringComparison.OrdinalIgnoreCase) && loader == ModLoaderType.Vanilla) { loader = ModLoaderType.OptiFine; loaderVer = ver; }
            }
        }
        return (mcVer, loader, loaderVer);
    }

    public static (string? McVer, ModLoaderType Loader, string? LoaderVer) ParseMultiMcComponents(string mmcJson)
    {
        string? mcVer = null;
        ModLoaderType loader = ModLoaderType.Vanilla;
        string? loaderVer = null;
        try
        {
            using var doc = JsonDocument.Parse(mmcJson);
            if (doc.RootElement.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in comps.EnumerateArray())
                {
                    var uid = c.TryGetProperty("uid", out var u) ? u.GetString() ?? "" : "";
                    var ver = c.TryGetProperty("version", out var v) ? v.GetString() : null;
                    if (uid == "net.minecraft") mcVer = ver;
                    else if (uid == "net.fabricmc.fabric-loader") { loader = ModLoaderType.Fabric; loaderVer = ver; }
                    else if (uid == "net.minecraftforge") { loader = ModLoaderType.Forge; loaderVer = ver; }
                    else if (uid == "net.neoforged") { loader = ModLoaderType.NeoForge; loaderVer = ver; }
                    else if (uid == "org.quiltmc.quilt-loader") { loader = ModLoaderType.Quilt; loaderVer = ver; }
                }
            }
        }
        catch { }
        return (mcVer, loader, loaderVer);
    }

    private static PackageInspectionResult? DetectMinecraftBundleInZip(ZipArchive zip, string fallbackName)
    {
        // Search for any <prefix>versions/<verId>/<verId>.json or <prefix><ver>.json
        var versionsMap = new Dictionary<string, (string RootPrefix, ZipArchiveEntry JsonEntry)>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in zip.Entries)
        {
            if (!e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            var norm = e.FullName.Replace('\\', '/');
            var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // Pattern 1: [optional prefix]/versions/<verId>/<name>.json
            int vIdx = Array.FindIndex(parts, p => string.Equals(p, "versions", StringComparison.OrdinalIgnoreCase));
            if (vIdx >= 0 && vIdx + 2 == parts.Length - 1)
            {
                string verId = parts[vIdx + 1];
                string fileName = parts[vIdx + 2];
                if (fileName.Equals("aethermc_version.json", StringComparison.OrdinalIgnoreCase)) continue;

                string rootPrefix = vIdx == 0 ? "" : string.Join('/', parts.Take(vIdx)) + "/";
                if (!versionsMap.ContainsKey(verId) && LooksLikeMinecraftVersionJson(e))
                    versionsMap[verId] = (rootPrefix, e);
            }
        }

        if (versionsMap.Count > 0)
        {
            var firstKey = versionsMap.Keys.First();
            var (rootPrefix, entry) = versionsMap[firstKey];
            var raw = JsonSerializer.Deserialize<VersionJson>(ReadEntryText(entry), CryptoStorageService.JsonOptions);
            var (lt, lv, mv) = raw != null
                ? VersionService.DetectLoaderAndMcVersion(raw, raw, firstKey)
                : (ModLoaderType.Vanilla, null, firstKey);
            int jarCount = zip.Entries.Count(e => e.FullName.Contains("/mods/", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));

            return new PackageInspectionResult
            {
                Kind = ImportPackageKind.MinecraftBundleArchive,
                RootPrefix = rootPrefix,
                SuggestedName = versionsMap.Count == 1 ? fallbackName : firstKey,
                MinecraftVersion = mv,
                LoaderType = lt,
                LoaderVersion = lv,
                EstimatedModCount = jarCount,
                DiscoveredVersions = versionsMap.Keys.ToList()
            };
        }

        // Pattern 2: Flat version JSON at root or 1 folder deep (e.g., 1.20.1-Forge.json + mods/)
        foreach (var e in zip.Entries)
        {
            if (!e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            var norm = e.FullName.Replace('\\', '/');
            var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 2 && LooksLikeMinecraftVersionJson(e))
            {
                var raw = JsonSerializer.Deserialize<VersionJson>(ReadEntryText(e), CryptoStorageService.JsonOptions);
                string verId = raw?.Id ?? Path.GetFileNameWithoutExtension(e.Name);
                var (lt, lv, mv) = raw != null ? VersionService.DetectLoaderAndMcVersion(raw, raw, verId) : (ModLoaderType.Vanilla, null, verId);
                int jarCount = zip.Entries.Count(x => x.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
                return new PackageInspectionResult
                {
                    Kind = ImportPackageKind.MinecraftBundleArchive,
                    RootPrefix = GetPrefixBeforeFile(norm),
                    SuggestedName = GameInstallerService.SanitizeFolderName(fallbackName),
                    MinecraftVersion = mv,
                    LoaderType = lt,
                    LoaderVersion = lv,
                    EstimatedModCount = jarCount,
                    DiscoveredVersions = new List<string> { verId }
                };
            }
        }

        return null;
    }

    private static bool LooksLikeMinecraftVersionJson(ZipArchiveEntry entry)
    {
        if (entry.Length < 40 || entry.Length > 2 * 1024 * 1024) return false;
        try
        {
            using var doc = JsonDocument.Parse(ReadEntryText(entry));
            var r = doc.RootElement;
            return r.ValueKind == JsonValueKind.Object &&
                   r.TryGetProperty("id", out _) &&
                   (r.TryGetProperty("mainClass", out _) || r.TryGetProperty("inheritsFrom", out _) || r.TryGetProperty("libraries", out _));
        }
        catch { return false; }
    }

    private static string? FindVersionJsonInSingleFolder(string dir)
    {
        var folderName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var exact = Path.Combine(dir, $"{folderName}.json");
        if (File.Exists(exact) && LooksLikeMinecraftVersionJsonFile(exact))
            return exact;

        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            if (Path.GetFileName(f).Equals("aethermc_version.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (LooksLikeMinecraftVersionJsonFile(f))
                return f;
        }
        return null;
    }

    private static bool LooksLikeMinecraftVersionJsonFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length < 40 || fi.Length > 2 * 1024 * 1024) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var r = doc.RootElement;
            return r.ValueKind == JsonValueKind.Object &&
                   r.TryGetProperty("id", out _) &&
                   (r.TryGetProperty("mainClass", out _) || r.TryGetProperty("inheritsFrom", out _) || r.TryGetProperty("libraries", out _));
        }
        catch { return false; }
    }

    private static string? ResolveVersionsRootInDirectory(string dir)
    {
        if (Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Equals("versions", StringComparison.OrdinalIgnoreCase))
            return dir;

        var directVersions = Path.Combine(dir, "versions");
        if (Directory.Exists(directVersions)) return directVersions;

        var dotMcVersions = Path.Combine(dir, ".minecraft", "versions");
        if (Directory.Exists(dotMcVersions)) return dotMcVersions;

        // 1 level wrapper folder containing .minecraft/versions
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var nested = Path.Combine(sub, ".minecraft", "versions");
            if (Directory.Exists(nested)) return nested;
            var nested2 = Path.Combine(sub, "versions");
            if (Directory.Exists(nested2)) return nested2;
        }
        return null;
    }

    private static string? RewriteImportedVersionJson(string targetVersionDir, string oldId, string newId)
    {
        var jsonFile = Path.Combine(targetVersionDir, $"{oldId}.json");
        if (!File.Exists(jsonFile))
            jsonFile = FindVersionJsonInSingleFolder(targetVersionDir);
        if (jsonFile == null || !File.Exists(jsonFile))
            return null;

        var node = JsonNode.Parse(File.ReadAllText(jsonFile, Encoding.UTF8))?.AsObject();
        if (node == null) return null;

        string? inheritsFrom = node["inheritsFrom"]?.GetValue<string>();
        var oldJar = Path.Combine(targetVersionDir, $"{oldId}.jar");
        var newJar = Path.Combine(targetVersionDir, $"{newId}.jar");
        if (File.Exists(oldJar) && !string.Equals(oldJar, newJar, StringComparison.OrdinalIgnoreCase))
            File.Move(oldJar, newJar, overwrite: true);

        node["id"] = newId;
        var newJsonPath = Path.Combine(targetVersionDir, $"{newId}.json");
        File.WriteAllText(newJsonPath, node.ToJsonString(CryptoStorageService.JsonOptions), Encoding.UTF8);
        if (!string.Equals(jsonFile, newJsonPath, StringComparison.OrdinalIgnoreCase))
            File.Delete(jsonFile);

        return inheritsFrom;
    }

    private static void MarkVersionIsolated(string versionDir, string note)
    {
        var cfg = VersionService.LoadVersionCustomConfig(versionDir);
        cfg.IsolateOverride = true;
        cfg.Notes = note;
        VersionService.SaveVersionCustomConfig(versionDir, cfg);
    }

    private static ZipArchiveEntry? FindEntryByName(ZipArchive zip, string fileName, int maxDepth)
    {
        return zip.Entries
            .Where(e => string.Equals(e.Name, fileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c == '/'))
            .FirstOrDefault(e => e.FullName.Count(c => c == '/') <= maxDepth);
    }

    private static string GetPrefixBeforeFile(string fullName)
    {
        var norm = fullName.Replace('\\', '/');
        int idx = norm.LastIndexOf('/');
        return idx < 0 ? "" : norm[..(idx + 1)];
    }

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static Task<bool> ExtractZipSubtreeAsync(ZipArchive zip, string prefix, string destRoot, CancellationToken ct)
    {
        return Task.Run(() => ExtractZipSubtreeSync(zip, prefix, destRoot), ct);
    }

    private static bool ExtractZipSubtreeSync(ZipArchive zip, string prefix, string destRoot)
    {
        bool any = false;
        string fullRoot = Path.GetFullPath(destRoot);
        Directory.CreateDirectory(fullRoot);

        foreach (var entry in zip.Entries)
        {
            var norm = entry.FullName.Replace('\\', '/');
            if (norm.EndsWith('/')) continue;
            if (!string.IsNullOrEmpty(prefix) && !norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rel = string.IsNullOrEmpty(prefix) ? norm : norm[prefix.Length..];
            var dest = SafeCombine(fullRoot, rel);
            if (dest == null) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: true);
            any = true;
        }
        return any;
    }

    private static void MergeZipFolderNonDestructive(ZipArchive zip, string prefix, string destRoot)
    {
        string fullRoot = Path.GetFullPath(destRoot);
        foreach (var entry in zip.Entries)
        {
            var norm = entry.FullName.Replace('\\', '/');
            if (norm.EndsWith('/') || !norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = norm[prefix.Length..];
            var dest = SafeCombine(fullRoot, rel);
            if (dest == null || (File.Exists(dest) && new FileInfo(dest).Length > 0))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest, overwrite: false);
        }
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir, bool overwriteExisting)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(srcDir, file);
            var dst = Path.Combine(dstDir, rel);
            if (!overwriteExisting && File.Exists(dst) && new FileInfo(dst).Length > 0)
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: overwriteExisting);
        }
    }

    private static string? SafeCombine(string rootDir, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        var fullDest = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return fullDest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ? fullDest : null;
    }

    #endregion
}
