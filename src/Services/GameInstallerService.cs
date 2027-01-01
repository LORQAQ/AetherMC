using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherMC.Models;

namespace AetherMC.Services;

public class GameInstallerService
{
    private readonly MirrorService _mirror;
    private readonly DownloadEngine _downloader;
    private readonly VersionService _versionService;
    private readonly CryptoStorageService _storage;

    private VersionManifestV2? _cachedManifest;
    private DateTimeOffset _manifestCachedAt = DateTimeOffset.MinValue;

    public GameInstallerService(
        MirrorService mirror,
        DownloadEngine downloader,
        VersionService versionService,
        CryptoStorageService storage)
    {
        _mirror = mirror;
        _downloader = downloader;
        _versionService = versionService;
        _storage = storage;
    }

    public async Task<VersionManifestV2> FetchVersionManifestAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cachedManifest != null && DateTimeOffset.UtcNow - _manifestCachedAt < TimeSpan.FromMinutes(10))
            return _cachedManifest;

        var json = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetVersionManifestUrls(), ct);
        var manifest = JsonSerializer.Deserialize<VersionManifestV2>(json, CryptoStorageService.JsonOptions)
                       ?? throw new InvalidOperationException("无法解析 Minecraft 版本清单");
        _cachedManifest = manifest;
        _manifestCachedAt = DateTimeOffset.UtcNow;
        return manifest;
    }

    public async Task<List<LoaderVersionOption>> GetLoaderVersionsAsync(ModLoaderType loader, string mcVersion, CancellationToken ct = default)
    {
        var list = new List<LoaderVersionOption>();
        if (loader == ModLoaderType.Vanilla) return list;

        try
        {
            switch (loader)
            {
                case ModLoaderType.Fabric:
                {
                    var json = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetFabricLoaderListUrls(mcVersion), ct);
                    using var doc = JsonDocument.Parse(json);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var l = el.GetProperty("loader");
                        var ver = l.GetProperty("version").GetString()!;
                        bool stable = l.TryGetProperty("stable", out var st) && st.GetBoolean();
                        list.Add(new LoaderVersionOption
                        {
                            Version = ver,
                            DisplayText = stable ? $"{ver} (稳定版)" : $"{ver} (测试版)",
                            IsRecommended = stable
                        });
                    }
                    break;
                }
                case ModLoaderType.Quilt:
                {
                    var json = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetQuiltLoaderListUrls(mcVersion), ct);
                    using var doc = JsonDocument.Parse(json);
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var l = el.GetProperty("loader");
                        var ver = l.GetProperty("version").GetString()!;
                        bool isBeta = ver.Contains("beta", StringComparison.OrdinalIgnoreCase);
                        list.Add(new LoaderVersionOption
                        {
                            Version = ver,
                            DisplayText = isBeta ? $"{ver} (Beta)" : $"{ver} (稳定版)",
                            IsRecommended = !isBeta
                        });
                    }
                    break;
                }
                case ModLoaderType.Forge:
                {
                    var rawItems = new List<(int Build, string Ver, string? Branch)>();
                    try
                    {
                        var json = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetForgeListUrls(mcVersion), ct);
                        using var doc = JsonDocument.Parse(json);
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            var ver = el.GetProperty("version").GetString()!;
                            int build = el.TryGetProperty("build", out var b) ? b.GetInt32() : 0;
                            string? branch = el.TryGetProperty("branch", out var br) && br.ValueKind == JsonValueKind.String ? br.GetString() : null;
                            rawItems.Add((build, ver, branch));
                        }
                    }
                    catch { }

                    // Official Forge Maven metadata fallback if BMCLAPI is temporarily unavailable
                    if (rawItems.Count == 0)
                    {
                        try
                        {
                            var xml = await HttpClientFactory.GetStringWithFallbackAsync(
                                [
                                    $"{MirrorService.BmclBase}/maven/net/minecraftforge/forge/maven-metadata.xml",
                                    "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml"
                                ], ct, perUrlTimeoutSec: 8);
                            var prefix = mcVersion + "-";
                            int idx = 0;
                            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(xml, @"<version>([^<]+)</version>"))
                            {
                                var v = m.Groups[1].Value;
                                if (v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                {
                                    var forgePart = v[prefix.Length..];
                                    if (!forgePart.Contains('-'))
                                        rawItems.Add((++idx, forgePart, null));
                                }
                            }
                        }
                        catch { }
                    }

                    foreach (var item in rawItems.OrderByDescending(x => x.Build).Take(40))
                    {
                        list.Add(new LoaderVersionOption
                        {
                            Version = item.Ver,
                            DisplayText = item.Build > 0 ? $"Forge {item.Ver} (Build #{item.Build})" : $"Forge {item.Ver}",
                            ExtraParam = item.Branch,
                            IsRecommended = list.Count == 0
                        });
                    }
                    break;
                }
                case ModLoaderType.NeoForge:
                {
                    var rawVers = new List<string>();
                    try
                    {
                        var json = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetNeoForgeListUrls(mcVersion), ct);
                        using var doc = JsonDocument.Parse(json);
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            if (el.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                                rawVers.Add(v.GetString()!);
                        }
                    }
                    catch { }

                    // Official NeoForged Maven API fallback if BMCLAPI is temporarily unavailable
                    if (rawVers.Count == 0)
                    {
                        try
                        {
                            var prefix = GetNeoForgeVersionPrefix(mcVersion);
                            var json = await HttpClientFactory.GetStringWithFallbackAsync(
                                ["https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge"],
                                ct, perUrlTimeoutSec: 8);
                            using var doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("versions", out var versEl) && versEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var v in versEl.EnumerateArray())
                                {
                                    var s = v.GetString();
                                    if (!string.IsNullOrEmpty(s) && (string.IsNullOrEmpty(prefix) || s.StartsWith(prefix, StringComparison.Ordinal)))
                                        rawVers.Add(s);
                                }
                            }
                        }
                        catch { }
                    }

                    rawVers.Reverse();
                    foreach (var ver in rawVers.Take(40))
                    {
                        bool isBeta = ver.Contains("beta", StringComparison.OrdinalIgnoreCase);
                        list.Add(new LoaderVersionOption
                        {
                            Version = ver,
                            DisplayText = isBeta ? $"NeoForge {ver} (Beta)" : $"NeoForge {ver}",
                            IsRecommended = !isBeta && list.Count == 0
                        });
                    }
                    break;
                }
                case ModLoaderType.OptiFine:
                {
                    var json = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetOptiFineListUrls(mcVersion), ct);
                    using var doc = JsonDocument.Parse(json);
                    var raw = new List<(string Type, string Patch, string Filename)>();
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var type = el.GetProperty("type").GetString()!;
                        var patch = el.GetProperty("patch").GetString()!;
                        var fn = el.TryGetProperty("filename", out var f) ? f.GetString() ?? "" : "";
                        raw.Add((type, patch, fn));
                    }
                    raw.Reverse();
                    foreach (var r in raw.Take(25))
                    {
                        list.Add(new LoaderVersionOption
                        {
                            Version = $"{r.Type}_{r.Patch}",
                            DisplayText = $"OptiFine {r.Type} {r.Patch}",
                            ExtraParam = $"{r.Type}|{r.Patch}",
                            IsRecommended = list.Count == 0
                        });
                    }
                    break;
                }
            }
        }
        catch { }

        return list;
    }

    public async Task<string> InstallGameAsync(
        string mcDir,
        string mcVersion,
        ModLoaderType loader,
        LoaderVersionOption? loaderOption,
        string? customVersionName,
        int maxConcurrency,
        bool enableChunked,
        string? javaExePathForProcessors,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(mcDir);

        string targetId = !string.IsNullOrWhiteSpace(customVersionName)
            ? SanitizeFolderName(customVersionName)
            : loader == ModLoaderType.Vanilla
                ? mcVersion
                : SanitizeFolderName($"{mcVersion}-{loader}-{loaderOption?.Version ?? "latest"}");

        var targetVerDir = Path.Combine(mcDir, "versions", targetId);
        var vanillaVerDir = Path.Combine(mcDir, "versions", mcVersion);
        bool targetDirExistedBefore = Directory.Exists(targetVerDir);
        bool vanillaDirExistedBefore = Directory.Exists(vanillaVerDir);

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"安装 {targetId}",
            CurrentStage = $"正在获取原版 {mcVersion} 元数据...",
            Percent = 2
        });

        try
        {
            // 1. Always ensure vanilla base version json exists
            await EnsureVanillaVersionJsonAsync(mcDir, mcVersion, ct);

            // 2. Install loader overlay if requested
            if (loader == ModLoaderType.Vanilla)
            {
                if (!string.Equals(targetId, mcVersion, StringComparison.OrdinalIgnoreCase))
                {
                    var srcJson = Path.Combine(mcDir, "versions", mcVersion, $"{mcVersion}.json");
                    var dstDir = Path.Combine(mcDir, "versions", targetId);
                    Directory.CreateDirectory(dstDir);
                    var node = JsonNode.Parse(await File.ReadAllTextAsync(srcJson, ct))!.AsObject();
                    node["id"] = targetId;
                    node["jar"] = mcVersion;
                    await File.WriteAllTextAsync(Path.Combine(dstDir, $"{targetId}.json"), node.ToJsonString(CryptoStorageService.JsonOptions), ct);
                }
            }
            else if (loader == ModLoaderType.Fabric)
            {
                if (loaderOption == null) throw new InvalidOperationException("请先选择一个 Fabric Loader 版本");
                progress?.Report(new DownloadProgressSnapshot { TaskName = $"安装 {targetId}", CurrentStage = $"正在拉取 Fabric {loaderOption.Version} 配置...", Percent = 8 });
                var profileJson = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetFabricProfileUrls(mcVersion, loaderOption.Version), ct);
                SaveLoaderProfileJson(mcDir, targetId, mcVersion, profileJson);
            }
            else if (loader == ModLoaderType.Quilt)
            {
                if (loaderOption == null) throw new InvalidOperationException("请先选择一个 Quilt Loader 版本");
                progress?.Report(new DownloadProgressSnapshot { TaskName = $"安装 {targetId}", CurrentStage = $"正在拉取 Quilt {loaderOption.Version} 配置...", Percent = 8 });
                var profileJson = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.GetQuiltProfileUrls(mcVersion, loaderOption.Version), ct);
                SaveLoaderProfileJson(mcDir, targetId, mcVersion, profileJson);
            }
            else if (loader == ModLoaderType.Forge || loader == ModLoaderType.NeoForge)
            {
                if (loaderOption == null) throw new InvalidOperationException($"请先选择一个 {loader} 版本");
                // Ensure vanilla client jar exists first because Forge/NeoForge processors patch it
                await EnsureVanillaClientJarOnlyAsync(mcDir, mcVersion, enableChunked, progress, ct);
                await InstallForgeOrNeoForgeAsync(
                    mcDir,
                    mcVersion,
                    targetId,
                    loader,
                    loaderOption,
                    maxConcurrency,
                    enableChunked,
                    javaExePathForProcessors,
                    progress,
                    ct);
            }
            else if (loader == ModLoaderType.OptiFine)
            {
                if (loaderOption == null) throw new InvalidOperationException("请先选择一个 OptiFine 版本");
                await InstallOptiFineStandaloneAsync(mcDir, mcVersion, targetId, loaderOption, progress, ct);
            }

            // 3. Complete all libraries, client jar, and assets via multi-threaded DownloadEngine
            await CompleteVersionFilesAsync(mcDir, targetId, maxConcurrency, enableChunked, progress, ct);
            return targetId;
        }
        catch (OperationCanceledException)
        {
            if (!targetDirExistedBefore)
                DownloadEngine.TryDeleteDirectoryQuietly(targetVerDir);
            if (!vanillaDirExistedBefore && !string.Equals(vanillaVerDir, targetVerDir, StringComparison.OrdinalIgnoreCase))
                DownloadEngine.TryDeleteDirectoryQuietly(vanillaVerDir);
            throw;
        }
    }

    public async Task EnsureVanillaVersionJsonAsync(string mcDir, string mcVersion, CancellationToken ct = default)
    {
        var verDir = Path.Combine(mcDir, "versions", mcVersion);
        var jsonPath = Path.Combine(verDir, $"{mcVersion}.json");
        if (File.Exists(jsonPath) && new FileInfo(jsonPath).Length > 200)
            return;

        var manifest = await FetchVersionManifestAsync(false, ct);
        var entry = manifest.Versions.FirstOrDefault(v => string.Equals(v.Id, mcVersion, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"版本清单中未找到 Minecraft {mcVersion}");

        Directory.CreateDirectory(verDir);
        var jsonText = await HttpClientFactory.GetStringWithFallbackAsync(_mirror.BuildCandidateUrls(entry.Url), ct);
        await File.WriteAllTextAsync(jsonPath, jsonText, Encoding.UTF8, ct);
    }

    private async Task EnsureVanillaClientJarOnlyAsync(
        string mcDir,
        string mcVersion,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var vJson = _versionService.ResolveMergedVersionJson(mcDir, mcVersion)
                    ?? throw new InvalidOperationException($"无法读取 {mcVersion}.json");
        var client = vJson.Downloads?.Client;
        if (client == null || string.IsNullOrWhiteSpace(client.Url))
            return;

        var jarPath = Path.Combine(mcDir, "versions", mcVersion, $"{mcVersion}.jar");
        if (await DownloadEngine.VerifyFileAsync(jarPath, client.Sha1, null, client.Size, ct))
            return;

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"准备原版核心 {mcVersion}",
            CurrentStage = $"正在下载 Minecraft {mcVersion}.jar...",
            Percent = 12
        });

        await _downloader.DownloadSingleAsync(new DownloadItem
        {
            DisplayName = $"{mcVersion}.jar",
            CandidateUrls = _mirror.BuildCandidateUrls(client.Url),
            DestinationPath = jarPath,
            ExpectedSha1 = client.Sha1,
            ExpectedSize = client.Size
        }, enableChunked, null, ct);
    }

    private static void SaveLoaderProfileJson(string mcDir, string targetId, string mcVersion, string rawProfileJson)
    {
        var dstDir = Path.Combine(mcDir, "versions", targetId);
        Directory.CreateDirectory(dstDir);
        var node = JsonNode.Parse(rawProfileJson)!.AsObject();
        node["id"] = targetId;
        if (node["inheritsFrom"] == null)
            node["inheritsFrom"] = mcVersion;
        File.WriteAllText(Path.Combine(dstDir, $"{targetId}.json"), node.ToJsonString(CryptoStorageService.JsonOptions), Encoding.UTF8);
    }

    private async Task InstallForgeOrNeoForgeAsync(
        string mcDir,
        string mcVersion,
        string targetId,
        ModLoaderType loader,
        LoaderVersionOption loaderOption,
        int maxConcurrency,
        bool enableChunked,
        string? javaExePath,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var installerUrls = loader == ModLoaderType.Forge
            ? _mirror.GetForgeInstallerUrls(mcVersion, loaderOption.Version, loaderOption.ExtraParam)
            : _mirror.GetNeoForgeInstallerUrls(loaderOption.Version);

        var installerPath = Path.Combine(_storage.CacheDirectory, $"{loader}-{mcVersion}-{loaderOption.Version}-installer.jar");
        bool installerExistedBefore = File.Exists(installerPath);
        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"安装 {targetId}",
            CurrentStage = $"正在高速下载 {loader} {loaderOption.Version} 安装器...",
            Percent = 18
        });

        try
        {
            await _downloader.DownloadSingleAsync(new DownloadItem
            {
                DisplayName = $"{loader} installer",
                CandidateUrls = installerUrls,
                DestinationPath = installerPath
            }, enableChunked, null, ct);
        }
        catch (OperationCanceledException)
        {
            if (!installerExistedBefore) DownloadEngine.TryDeleteQuietly(installerPath);
            throw;
        }

        using var zip = ZipFile.OpenRead(installerPath);
        var profileEntry = zip.GetEntry("install_profile.json")
                           ?? throw new InvalidOperationException($"{loader} 安装器缺少 install_profile.json");

        string profileText;
        using (var sr = new StreamReader(profileEntry.Open(), Encoding.UTF8))
            profileText = await sr.ReadToEndAsync(ct);

        using var profileDoc = JsonDocument.Parse(profileText);
        var profileRoot = profileDoc.RootElement;

        // Legacy Forge (<= 1.12.2): versionInfo embedded inside install_profile.json
        if (profileRoot.TryGetProperty("versionInfo", out var legacyVerInfo))
        {
            var dstDir = Path.Combine(mcDir, "versions", targetId);
            Directory.CreateDirectory(dstDir);
            var node = JsonNode.Parse(legacyVerInfo.GetRawText())!.AsObject();
            node["id"] = targetId;
            await File.WriteAllTextAsync(Path.Combine(dstDir, $"{targetId}.json"), node.ToJsonString(CryptoStorageService.JsonOptions), ct);

            if (profileRoot.TryGetProperty("install", out var installObj) &&
                installObj.TryGetProperty("filePath", out var fp) &&
                installObj.TryGetProperty("path", out var mavenCoord))
            {
                var embeddedJar = zip.GetEntry(fp.GetString()!);
                if (embeddedJar != null)
                {
                    var rel = VersionService.MavenCoordinateToRelativePath(mavenCoord.GetString()!);
                    var destLib = Path.Combine(mcDir, "libraries", rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destLib)!);
                    embeddedJar.ExtractToFile(destLib, overwrite: true);
                }
            }
            return;
        }

        // Modern Forge / NeoForge (1.13+): version.json + installer libraries + processors
        var versionJsonEntry = zip.GetEntry("version.json")
                               ?? throw new InvalidOperationException($"{loader} 安装器缺少 version.json");
        string versionJsonText;
        using (var sr = new StreamReader(versionJsonEntry.Open(), Encoding.UTF8))
            versionJsonText = await sr.ReadToEndAsync(ct);

        SaveLoaderProfileJson(mcDir, targetId, mcVersion, versionJsonText);

        // Extract any embedded maven/ files from installer jar directly into libraries/
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.StartsWith("maven/", StringComparison.OrdinalIgnoreCase) && !entry.FullName.EndsWith('/'))
            {
                var rel = entry.FullName["maven/".Length..];
                var dest = Path.Combine(mcDir, "libraries", rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }

        // Download install_profile.json libraries needed for processors
        var procDownloads = new List<DownloadItem>();
        if (profileRoot.TryGetProperty("libraries", out var profLibs))
        {
            var parsedLibs = JsonSerializer.Deserialize<List<LibraryEntry>>(profLibs.GetRawText(), CryptoStorageService.JsonOptions) ?? new();
            foreach (var lib in parsedLibs)
            {
                var dl = BuildLibraryDownloadItem(mcDir, lib);
                if (dl != null) procDownloads.Add(dl);
            }
        }

        if (procDownloads.Count > 0)
        {
            await _downloader.DownloadBatchAsync($"下载 {loader} 安装器依赖", procDownloads, maxConcurrency, enableChunked, progress, ct);
        }

        // Run Forge/NeoForge processors if present
        if (profileRoot.TryGetProperty("processors", out var processorsEl) && processorsEl.ValueKind == JsonValueKind.Array)
        {
            if (string.IsNullOrWhiteSpace(javaExePath) || !File.Exists(javaExePath))
                throw new InvalidOperationException($"安装现代 {loader} 需要本地 Java 运行安装处理器，请先在「设置」中一键安装 Java（推荐 Java 17 或 21）。");

            var tempExtractDir = Path.Combine(_storage.CacheDirectory, $"proc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempExtractDir);

            try
            {
                var dataMap = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["SIDE"] = "client",
                    ["MINECRAFT_JAR"] = Path.Combine(mcDir, "versions", mcVersion, $"{mcVersion}.jar"),
                    ["MINECRAFT_VERSION"] = mcVersion,
                    ["ROOT"] = mcDir,
                    ["INSTALLER"] = installerPath,
                    ["LIBRARY_DIR"] = Path.Combine(mcDir, "libraries")
                };

                if (profileRoot.TryGetProperty("data", out var dataObj) && dataObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in dataObj.EnumerateObject())
                    {
                        if (!prop.Value.TryGetProperty("client", out var clientVal)) continue;
                        var rawVal = clientVal.GetString() ?? "";
                        dataMap[prop.Name] = ResolveProcessorToken(rawVal, mcDir, zip, tempExtractDir);
                    }
                }

                var procList = processorsEl.EnumerateArray().ToList();
                int idx = 0;
                foreach (var proc in procList)
                {
                    idx++;
                    if (proc.TryGetProperty("sides", out var sidesEl) && sidesEl.ValueKind == JsonValueKind.Array)
                    {
                        bool isClient = sidesEl.EnumerateArray().Any(s => string.Equals(s.GetString(), "client", StringComparison.OrdinalIgnoreCase));
                        if (!isClient) continue;
                    }

                    var jarCoord = proc.GetProperty("jar").GetString()!;
                    var jarPath = Path.Combine(mcDir, "libraries", VersionService.MavenCoordinateToRelativePath(jarCoord).Replace('/', Path.DirectorySeparatorChar));
                    var mainClass = ReadJarMainClass(jarPath)
                                    ?? throw new InvalidOperationException($"无法读取处理器 Main-Class: {jarCoord}");

                    var cpList = new List<string> { jarPath };
                    if (proc.TryGetProperty("classpath", out var cpEl) && cpEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in cpEl.EnumerateArray())
                        {
                            var rel = VersionService.MavenCoordinateToRelativePath(c.GetString()!);
                            cpList.Add(Path.Combine(mcDir, "libraries", rel.Replace('/', Path.DirectorySeparatorChar)));
                        }
                    }

                    var argList = new List<string>();
                    if (proc.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in argsEl.EnumerateArray())
                        {
                            var token = a.GetString() ?? "";
                            argList.Add(ExpandProcessorArgument(token, dataMap, mcDir));
                        }
                    }

                    progress?.Report(new DownloadProgressSnapshot
                    {
                        TaskName = $"安装 {targetId}",
                        CurrentStage = $"正在执行 {loader} 安装处理器 ({idx}/{procList.Count})...",
                        Percent = 45 + (idx * 25.0 / Math.Max(1, procList.Count))
                    });

                    var psi = new ProcessStartInfo
                    {
                        FileName = javaExePath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("-cp");
                    psi.ArgumentList.Add(string.Join(Path.PathSeparator, cpList));
                    psi.ArgumentList.Add(mainClass);
                    foreach (var arg in argList)
                        psi.ArgumentList.Add(arg);

                    using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Java 执行处理器");
                    var stderrTask = p.StandardError.ReadToEndAsync(ct);
                    var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
                    await p.WaitForExitAsync(ct);

                    if (p.ExitCode != 0)
                    {
                        var err = await stderrTask;
                        var std = await stdoutTask;
                        throw new InvalidOperationException($"{loader} 处理器执行失败 (Exit={p.ExitCode}): {(err.Length > 0 ? err : std)}");
                    }
                }
            }
            finally
            {
                try { Directory.Delete(tempExtractDir, recursive: true); } catch { }
            }
        }
    }

    private async Task InstallOptiFineStandaloneAsync(
        string mcDir,
        string mcVersion,
        string targetId,
        LoaderVersionOption option,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var parts = (option.ExtraParam ?? "").Split('|');
        if (parts.Length < 2)
            throw new InvalidOperationException("无效的 OptiFine 版本参数");

        string type = parts[0];
        string patch = parts[1];
        string ofVersion = $"{mcVersion}_{type}_{patch}";
        string libDest = Path.Combine(mcDir, "libraries", "optifine", "OptiFine", ofVersion, $"OptiFine-{ofVersion}.jar");

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = $"安装 {targetId}",
            CurrentStage = $"正在下载 OptiFine {type} {patch}...",
            Percent = 20
        });

        await _downloader.DownloadSingleAsync(new DownloadItem
        {
            DisplayName = $"OptiFine-{ofVersion}.jar",
            CandidateUrls = _mirror.GetOptiFineDownloadUrls(mcVersion, type, patch),
            DestinationPath = libDest
        }, enableChunked: false, null, ct);

        // Extract launchwrapper from OptiFine jar if bundled, or rely on standard launchwrapper
        string lwVer = "1.12";
        using (var zip = ZipFile.OpenRead(libDest))
        {
            var lwEntry = zip.Entries.FirstOrDefault(e => e.Name.StartsWith("launchwrapper-of-", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".jar"));
            if (lwEntry != null)
            {
                lwVer = lwEntry.Name["launchwrapper-of-".Length..^".jar".Length];
                var lwDest = Path.Combine(mcDir, "libraries", "optifine", "launchwrapper-of", lwVer, $"launchwrapper-of-{lwVer}.jar");
                Directory.CreateDirectory(Path.GetDirectoryName(lwDest)!);
                lwEntry.ExtractToFile(lwDest, overwrite: true);
            }
        }

        var profileObj = new JsonObject
        {
            ["id"] = targetId,
            ["inheritsFrom"] = mcVersion,
            ["type"] = "release",
            ["mainClass"] = "net.minecraft.launchwrapper.Launch",
            ["arguments"] = new JsonObject
            {
                ["game"] = new JsonArray("--tweakClass", "optifine.OptiFineTweaker")
            },
            ["libraries"] = new JsonArray(
                new JsonObject { ["name"] = $"optifine:OptiFine:{ofVersion}" },
                new JsonObject
                {
                    ["name"] = lwVer == "1.12"
                        ? "net.minecraft:launchwrapper:1.12"
                        : $"optifine:launchwrapper-of:{lwVer}"
                }
            )
        };

        var dstDir = Path.Combine(mcDir, "versions", targetId);
        Directory.CreateDirectory(dstDir);
        await File.WriteAllTextAsync(Path.Combine(dstDir, $"{targetId}.json"), profileObj.ToJsonString(CryptoStorageService.JsonOptions), ct);
    }

    public async Task CompleteVersionFilesAsync(
        string mcDir,
        string versionId,
        int maxConcurrency,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var merged = _versionService.ResolveMergedVersionJson(mcDir, versionId)
                     ?? throw new InvalidOperationException($"无法加载版本配置: {versionId}");

        var queue = new List<DownloadItem>();

        // 1. Client JAR
        var jarId = merged.Jar ?? merged.InheritsFrom ?? versionId;
        var jarPath = Path.Combine(mcDir, "versions", jarId, $"{jarId}.jar");
        if (merged.Downloads?.Client != null && !string.IsNullOrWhiteSpace(merged.Downloads.Client.Url))
        {
            queue.Add(new DownloadItem
            {
                DisplayName = $"{jarId}.jar",
                CandidateUrls = _mirror.BuildCandidateUrls(merged.Downloads.Client.Url),
                DestinationPath = jarPath,
                ExpectedSha1 = merged.Downloads.Client.Sha1,
                ExpectedSize = merged.Downloads.Client.Size
            });
        }

        // 2. Libraries + Windows Natives
        if (merged.Libraries != null)
        {
            foreach (var lib in merged.Libraries)
            {
                if (!VersionService.EvaluateRules(lib.Rules))
                    continue;

                var mainItem = BuildLibraryDownloadItem(mcDir, lib);
                if (mainItem != null)
                    queue.Add(mainItem);

                var nativeKey = VersionService.GetWindowsNativeClassifierKey(lib);
                if (nativeKey != null &&
                    lib.Downloads?.Classifiers != null &&
                    lib.Downloads.Classifiers.TryGetValue(nativeKey, out var nativeArt) &&
                    !string.IsNullOrWhiteSpace(nativeArt.Url))
                {
                    var nativeRel = !string.IsNullOrWhiteSpace(nativeArt.Path)
                        ? nativeArt.Path
                        : VersionService.MavenCoordinateToRelativePath($"{lib.Name}:{nativeKey}");
                    var nativeDest = Path.Combine(mcDir, "libraries", nativeRel.Replace('/', Path.DirectorySeparatorChar));
                    queue.Add(new DownloadItem
                    {
                        DisplayName = Path.GetFileName(nativeDest),
                        CandidateUrls = _mirror.BuildCandidateUrls(nativeArt.Url),
                        DestinationPath = nativeDest,
                        ExpectedSha1 = nativeArt.Sha1,
                        ExpectedSize = nativeArt.Size
                    });
                }
            }
        }

        // 3. Asset Index & All Assets
        if (merged.AssetIndex != null && !string.IsNullOrWhiteSpace(merged.AssetIndex.Url))
        {
            var indexPath = Path.Combine(mcDir, "assets", "indexes", $"{merged.AssetIndex.Id}.json");
            if (!await DownloadEngine.VerifyFileAsync(indexPath, merged.AssetIndex.Sha1, null, merged.AssetIndex.Size, ct))
            {
                progress?.Report(new DownloadProgressSnapshot
                {
                    TaskName = $"补全 {versionId}",
                    CurrentStage = $"正在获取资源索引 {merged.AssetIndex.Id}...",
                    Percent = 5
                });
                await _downloader.DownloadSingleAsync(new DownloadItem
                {
                    DisplayName = $"{merged.AssetIndex.Id}.json",
                    CandidateUrls = _mirror.BuildCandidateUrls(merged.AssetIndex.Url),
                    DestinationPath = indexPath,
                    ExpectedSha1 = merged.AssetIndex.Sha1,
                    ExpectedSize = merged.AssetIndex.Size
                }, enableChunked: false, null, ct);
            }

            if (File.Exists(indexPath))
            {
                var assetIndexText = await File.ReadAllTextAsync(indexPath, ct);
                var assetIndex = JsonSerializer.Deserialize<AssetIndexFile>(assetIndexText, CryptoStorageService.JsonOptions);
                if (assetIndex?.Objects != null)
                {
                    var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in assetIndex.Objects)
                    {
                        var hash = kv.Value.Hash;
                        if (string.IsNullOrWhiteSpace(hash) || hash.Length < 4 || !seenHashes.Add(hash))
                            continue;

                        var objPath = Path.Combine(mcDir, "assets", "objects", hash[..2], hash);
                        queue.Add(new DownloadItem
                        {
                            DisplayName = Path.GetFileName(kv.Key),
                            CandidateUrls = _mirror.GetAssetObjectUrls(hash),
                            DestinationPath = objPath,
                            ExpectedSha1 = hash,
                            ExpectedSize = kv.Value.Size
                        });
                    }
                }
            }
        }

        // Deduplicate by DestinationPath and pre-filter already-valid files for speed!
        var uniqueItems = queue
            .GroupBy(i => i.DestinationPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var missingItems = new List<DownloadItem>();
        foreach (var item in uniqueItems)
        {
            if (File.Exists(item.DestinationPath))
            {
                var fi = new FileInfo(item.DestinationPath);
                if (fi.Length > 0 && (item.ExpectedSize <= 0 || fi.Length == item.ExpectedSize))
                {
                    // Fast path: assets & libraries with exact expected size skip re-download;
                    // For tiny/critical jars (< 512KB) verify SHA1 if present
                    if (string.IsNullOrWhiteSpace(item.ExpectedSha1) || fi.Length >= 512_000 ||
                        await DownloadEngine.VerifyFileAsync(item.DestinationPath, item.ExpectedSha1, null, item.ExpectedSize, ct))
                    {
                        continue;
                    }
                }
            }
            missingItems.Add(item);
        }

        if (missingItems.Count > 0)
        {
            await _downloader.DownloadBatchAsync(
                $"下载核心与资源 ({versionId})",
                missingItems,
                maxConcurrency,
                enableChunked,
                progress,
                ct);
        }
        else
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"校验 {versionId}",
                CurrentStage = "所有游戏文件、依赖库与资源已完整！",
                Percent = 100
            });
        }
    }

    private DownloadItem? BuildLibraryDownloadItem(string mcDir, LibraryEntry lib)
    {
        if (lib.Downloads?.Artifact != null && !string.IsNullOrWhiteSpace(lib.Downloads.Artifact.Url))
        {
            var art = lib.Downloads.Artifact;
            var rel = !string.IsNullOrWhiteSpace(art.Path)
                ? art.Path
                : VersionService.MavenCoordinateToRelativePath(lib.Name);
            var dest = Path.Combine(mcDir, "libraries", rel.Replace('/', Path.DirectorySeparatorChar));
            return new DownloadItem
            {
                DisplayName = Path.GetFileName(dest),
                CandidateUrls = _mirror.BuildCandidateUrls(art.Url),
                DestinationPath = dest,
                ExpectedSha1 = art.Sha1,
                ExpectedSize = art.Size
            };
        }

        // Fabric / Quilt / OptiFine / Legacy Forge libraries often only have "name" + optional "url"
        if (string.IsNullOrWhiteSpace(lib.Name))
            return null;

        // Skip libraries explicitly provided locally (e.g. optifine:OptiFine:...) if already present
        var relPath = VersionService.MavenCoordinateToRelativePath(lib.Name);
        var localDest = Path.Combine(mcDir, "libraries", relPath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(localDest) && new FileInfo(localDest).Length > 0)
            return null;

        // Skip if this is solely a legacy native stub with no main artifact
        if (lib.Downloads != null && lib.Downloads.Artifact == null && lib.Downloads.Classifiers != null)
            return null;

        string baseUrl = !string.IsNullOrWhiteSpace(lib.Url) ? lib.Url : "https://libraries.minecraft.net/";
        if (!baseUrl.EndsWith('/')) baseUrl += "/";
        var fullUrl = baseUrl + relPath;

        var urls = _mirror.BuildCandidateUrls(fullUrl);
        // Always include domestic BMCLAPI Maven + Aliyun Maven Central (47ms in China!) before overseas fallbacks
        var bmclMaven = $"{MirrorService.BmclBase}/maven/{relPath}";
        if (!urls.Any(u => u.Contains("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase)))
            urls.Insert(0, bmclMaven);
        var aliyunMaven = $"https://maven.aliyun.com/repository/public/{relPath}";
        if (!urls.Any(u => u.Contains("maven.aliyun.com", StringComparison.OrdinalIgnoreCase)))
            urls.Add(aliyunMaven);

        // Add extra fallback repos for common mod loader libs
        if (!urls.Any(u => u.Contains("maven.fabricmc.net", StringComparison.OrdinalIgnoreCase)) && lib.Name.StartsWith("net.fabricmc", StringComparison.OrdinalIgnoreCase))
            urls.Add("https://maven.fabricmc.net/" + relPath);
        if (!urls.Any(u => u.Contains("maven.minecraftforge.net", StringComparison.OrdinalIgnoreCase)) && lib.Name.StartsWith("net.minecraftforge", StringComparison.OrdinalIgnoreCase))
            urls.Add("https://maven.minecraftforge.net/" + relPath);
        if (!urls.Any(u => u.Contains("maven.neoforged.net", StringComparison.OrdinalIgnoreCase)) && lib.Name.StartsWith("net.neoforged", StringComparison.OrdinalIgnoreCase))
            urls.Add("https://maven.neoforged.net/releases/" + relPath);
        if (!urls.Any(u => u.Contains("repo1.maven.org", StringComparison.OrdinalIgnoreCase)))
            urls.Add("https://repo1.maven.org/maven2/" + relPath);

        return new DownloadItem
        {
            DisplayName = Path.GetFileName(localDest),
            CandidateUrls = urls,
            DestinationPath = localDest
        };
    }

    private static string ResolveProcessorToken(string rawVal, string mcDir, ZipArchive installerZip, string tempDir)
    {
        if (rawVal.StartsWith('[') && rawVal.EndsWith(']'))
        {
            var coord = rawVal[1..^1];
            return Path.Combine(mcDir, "libraries", VersionService.MavenCoordinateToRelativePath(coord).Replace('/', Path.DirectorySeparatorChar));
        }
        if (rawVal.StartsWith('\'') && rawVal.EndsWith('\''))
            return rawVal[1..^1];

        if (rawVal.StartsWith('/'))
        {
            var entryName = rawVal.TrimStart('/');
            var entry = installerZip.GetEntry(entryName);
            if (entry != null)
            {
                var outPath = Path.Combine(tempDir, entryName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                entry.ExtractToFile(outPath, overwrite: true);
                return outPath;
            }
        }
        return rawVal;
    }

    private static string ExpandProcessorArgument(string token, Dictionary<string, string> dataMap, string mcDir)
    {
        if (token.StartsWith('[') && token.EndsWith(']'))
        {
            var coord = token[1..^1];
            return Path.Combine(mcDir, "libraries", VersionService.MavenCoordinateToRelativePath(coord).Replace('/', Path.DirectorySeparatorChar));
        }

        var result = token;
        foreach (var kv in dataMap)
        {
            result = result.Replace("{" + kv.Key + "}", kv.Value, StringComparison.Ordinal);
        }
        return result;
    }

    private static string? ReadJarMainClass(string jarPath)
    {
        using var zip = ZipFile.OpenRead(jarPath);
        var manifest = zip.GetEntry("META-INF/MANIFEST.MF");
        if (manifest == null) return null;
        using var sr = new StreamReader(manifest.Open(), Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (line.StartsWith("Main-Class:", StringComparison.OrdinalIgnoreCase))
                return line["Main-Class:".Length..].Trim();
        }
        return null;
    }

    private static string GetNeoForgeVersionPrefix(string mcVersion)
    {
        // NeoForge versioning: MC 1.21.1 -> 21.1., MC 1.21 -> 21.0., MC 26.1 -> 26.1.
        if (mcVersion.StartsWith("1.", StringComparison.Ordinal))
        {
            var rest = mcVersion[2..];
            var parts = rest.Split('.');
            if (parts.Length == 1) return $"{parts[0]}.0.";
            if (parts.Length >= 2) return $"{parts[0]}.{parts[1]}.";
        }
        return mcVersion + ".";
    }

    public static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.ToString().Trim();
    }
}
