using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherMC.Models;

namespace AetherMC.Services;

public class VersionService
{
    private const string VersionCustomConfigFileName = "aethermc_version.json";

    public List<LocalVersionInfo> ScanLocalVersions(AppConfig config)
    {
        var versionsDir = Path.Combine(config.MinecraftDirectory, "versions");
        var list = new List<LocalVersionInfo>();
        if (!Directory.Exists(versionsDir))
            return list;

        foreach (var dir in Directory.EnumerateDirectories(versionsDir))
        {
            var id = Path.GetFileName(dir);
            var jsonPath = Path.Combine(dir, $"{id}.json");
            if (!File.Exists(jsonPath))
            {
                // Some custom folders have a differently named json
                jsonPath = Directory.EnumerateFiles(dir, "*.json")
                    .FirstOrDefault(f => !Path.GetFileName(f).Equals(VersionCustomConfigFileName, StringComparison.OrdinalIgnoreCase)) ?? "";
                if (string.IsNullOrEmpty(jsonPath))
                    continue;
            }

            try
            {
                var raw = ReadVersionJson(jsonPath);
                if (raw == null) continue;

                var merged = ResolveMergedVersionJson(config.MinecraftDirectory, id);
                var (loaderType, loaderVer, mcVer) = DetectLoaderAndMcVersion(raw, merged, id);

                var customCfg = LoadVersionCustomConfig(dir);
                bool isModded = loaderType != ModLoaderType.Vanilla;
                bool isIsolated = customCfg.IsolateOverride ?? config.IsolationMode switch
                {
                    VersionIsolationMode.AllVersions => true,
                    VersionIsolationMode.ModdedOnly => isModded,
                    _ => false
                };

                string gameDir = isIsolated ? dir : config.MinecraftDirectory;
                string modsDir = Path.Combine(gameDir, "mods");
                int modCount = Directory.Exists(modsDir)
                    ? Directory.EnumerateFiles(modsDir, "*.jar").Count()
                    : 0;

                int reqJava = JavaService.GetRecommendedJavaMajorVersion(mcVer, merged?.JavaVersion?.MajorVersion);

                list.Add(new LocalVersionInfo
                {
                    Id = id,
                    MinecraftVersion = mcVer,
                    LoaderType = loaderType,
                    LoaderVersion = loaderVer,
                    VersionDirectory = dir,
                    JsonPath = jsonPath,
                    GameDirectory = gameDir,
                    IsIsolated = isIsolated,
                    RequiredJavaVersion = reqJava,
                    ModCount = modCount,
                    LastPlayedUtc = customCfg.LastPlayedUtc,
                    TotalPlayMinutes = customCfg.TotalPlayMinutes
                });
            }
            catch { }
        }

        return list
            .OrderByDescending(v => v.LastPlayedUtc ?? DateTime.MinValue)
            .ThenByDescending(v => v.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static VersionJson? ReadVersionJson(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return null;
        var text = File.ReadAllText(jsonPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<VersionJson>(text, CryptoStorageService.JsonOptions);
    }

    public VersionJson? ResolveMergedVersionJson(string mcDir, string versionId, HashSet<string>? visited = null)
    {
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!visited.Add(versionId))
            return null;

        var dir = Path.Combine(mcDir, "versions", versionId);
        var jsonPath = Path.Combine(dir, $"{versionId}.json");
        if (!File.Exists(jsonPath) && Directory.Exists(dir))
        {
            jsonPath = Directory.EnumerateFiles(dir, "*.json")
                .FirstOrDefault(f => !Path.GetFileName(f).Equals(VersionCustomConfigFileName, StringComparison.OrdinalIgnoreCase)) ?? "";
        }

        var child = ReadVersionJson(jsonPath);
        if (child == null) return null;

        if (string.IsNullOrWhiteSpace(child.InheritsFrom))
            return child;

        var parent = ResolveMergedVersionJson(mcDir, child.InheritsFrom, visited);
        if (parent == null)
            return child;

        return MergeVersionJson(parent, child);
    }

    public static VersionJson MergeVersionJson(VersionJson parent, VersionJson child)
    {
        var merged = new VersionJson
        {
            Id = child.Id,
            InheritsFrom = child.InheritsFrom,
            Jar = child.Jar ?? parent.Jar ?? parent.Id,
            Type = child.Type ?? parent.Type,
            MainClass = !string.IsNullOrWhiteSpace(child.MainClass) ? child.MainClass : parent.MainClass,
            MinecraftArguments = !string.IsNullOrWhiteSpace(child.MinecraftArguments) ? child.MinecraftArguments : parent.MinecraftArguments,
            AssetIndex = child.AssetIndex ?? parent.AssetIndex,
            Assets = child.Assets ?? parent.Assets,
            Downloads = new VersionDownloads
            {
                Client = child.Downloads?.Client ?? parent.Downloads?.Client,
                Server = child.Downloads?.Server ?? parent.Downloads?.Server
            },
            JavaVersion = child.JavaVersion ?? parent.JavaVersion,
            ReleaseTime = child.ReleaseTime ?? parent.ReleaseTime,
            Libraries = MergeLibraries(parent.Libraries, child.Libraries),
            Arguments = MergeArguments(parent.Arguments, child.Arguments)
        };
        return merged;
    }

    private static List<LibraryEntry> MergeLibraries(List<LibraryEntry>? parentLibs, List<LibraryEntry>? childLibs)
    {
        var result = new List<LibraryEntry>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Child libraries take precedence on conflict (e.g. Fabric overriding ASM/Log4j)
        if (childLibs != null)
        {
            foreach (var lib in childLibs)
            {
                var key = GetLibraryDedupKey(lib);
                if (!seen.ContainsKey(key))
                {
                    seen[key] = result.Count;
                    result.Add(lib);
                }
            }
        }

        if (parentLibs != null)
        {
            foreach (var lib in parentLibs)
            {
                var key = GetLibraryDedupKey(lib);
                if (!seen.ContainsKey(key))
                {
                    seen[key] = result.Count;
                    result.Add(lib);
                }
            }
        }

        return result;
    }

    private static VersionArguments? MergeArguments(VersionArguments? parentArgs, VersionArguments? childArgs)
    {
        if (parentArgs == null && childArgs == null) return null;

        var game = new List<JsonElement>();
        if (parentArgs?.Game != null) game.AddRange(parentArgs.Game);
        if (childArgs?.Game != null) game.AddRange(childArgs.Game);

        var jvm = new List<JsonElement>();
        if (parentArgs?.Jvm != null) jvm.AddRange(parentArgs.Jvm);
        if (childArgs?.Jvm != null) jvm.AddRange(childArgs.Jvm);

        return new VersionArguments { Game = game, Jvm = jvm };
    }

    public static (ModLoaderType Type, string? LoaderVersion, string McVersion) DetectLoaderAndMcVersion(
        VersionJson raw,
        VersionJson? merged,
        string folderId)
    {
        string mcVer = raw.InheritsFrom ?? raw.Jar ?? folderId;
        var libs = merged?.Libraries ?? raw.Libraries ?? new List<LibraryEntry>();
        var mainClass = merged?.MainClass ?? raw.MainClass ?? "";

        // Fabric
        var fabricLib = libs.FirstOrDefault(l => l.Name.StartsWith("net.fabricmc:fabric-loader:", StringComparison.OrdinalIgnoreCase));
        if (fabricLib != null || mainClass.Contains("fabricmc", StringComparison.OrdinalIgnoreCase))
        {
            var lv = fabricLib?.Name.Split(':').ElementAtOrDefault(2);
            return (ModLoaderType.Fabric, lv, ExtractMcVersionFromString(mcVer));
        }

        // Quilt
        var quiltLib = libs.FirstOrDefault(l => l.Name.StartsWith("org.quiltmc:quilt-loader:", StringComparison.OrdinalIgnoreCase));
        if (quiltLib != null || mainClass.Contains("quiltmc", StringComparison.OrdinalIgnoreCase))
        {
            var lv = quiltLib?.Name.Split(':').ElementAtOrDefault(2);
            return (ModLoaderType.Quilt, lv, ExtractMcVersionFromString(mcVer));
        }

        // NeoForge
        var neoLib = libs.FirstOrDefault(l => l.Name.StartsWith("net.neoforged:neoforge:", StringComparison.OrdinalIgnoreCase)
                                            || l.Name.StartsWith("net.neoforged.fancymodloader:", StringComparison.OrdinalIgnoreCase));
        if (neoLib != null || folderId.Contains("neoforge", StringComparison.OrdinalIgnoreCase))
        {
            var lv = neoLib?.Name.Split(':').ElementAtOrDefault(2);
            return (ModLoaderType.NeoForge, lv, ExtractMcVersionFromString(mcVer));
        }

        // Forge
        var forgeLib = libs.FirstOrDefault(l => l.Name.StartsWith("net.minecraftforge:forge:", StringComparison.OrdinalIgnoreCase)
                                              || l.Name.StartsWith("net.minecraftforge:fmlloader:", StringComparison.OrdinalIgnoreCase));
        if (forgeLib != null || mainClass.Contains("cpw.mods", StringComparison.OrdinalIgnoreCase) || folderId.Contains("forge", StringComparison.OrdinalIgnoreCase))
        {
            var lv = forgeLib?.Name.Split(':').ElementAtOrDefault(2);
            return (ModLoaderType.Forge, lv, ExtractMcVersionFromString(mcVer));
        }

        // OptiFine
        var ofLib = libs.FirstOrDefault(l => l.Name.StartsWith("optifine:OptiFine:", StringComparison.OrdinalIgnoreCase));
        if (ofLib != null || folderId.Contains("OptiFine", StringComparison.OrdinalIgnoreCase))
        {
            var lv = ofLib?.Name.Split(':').ElementAtOrDefault(2);
            return (ModLoaderType.OptiFine, lv, ExtractMcVersionFromString(mcVer));
        }

        return (ModLoaderType.Vanilla, null, ExtractMcVersionFromString(mcVer));
    }

    private static string ExtractMcVersionFromString(string s)
    {
        var m = Regex.Match(s, @"(?:1\.\d+(?:\.\d+)?|2\d\.\d+(?:\.\d+)?)");
        return m.Success ? m.Value : s;
    }

    public static bool EvaluateRules(List<VersionRule>? rules, Dictionary<string, bool>? activeFeatures = null)
    {
        if (rules == null || rules.Count == 0)
            return true;

        bool allowed = false;
        foreach (var rule in rules)
        {
            bool matches = true;

            if (rule.Os != null)
            {
                if (!string.IsNullOrEmpty(rule.Os.Name) && !string.Equals(rule.Os.Name, "windows", StringComparison.OrdinalIgnoreCase))
                    matches = false;

                if (matches && !string.IsNullOrEmpty(rule.Os.Arch))
                {
                    bool is64 = Environment.Is64BitOperatingSystem;
                    var arch = rule.Os.Arch.ToLowerInvariant();
                    if ((arch == "x86" && is64) || ((arch == "x64" || arch == "amd64") && !is64) || arch == "arm64")
                        matches = false;
                }

                if (matches && !string.IsNullOrEmpty(rule.Os.Version))
                {
                    try
                    {
                        var osVer = Environment.OSVersion.Version.ToString();
                        if (!Regex.IsMatch(osVer, rule.Os.Version))
                            matches = false;
                    }
                    catch { }
                }
            }

            if (matches && rule.Features != null)
            {
                foreach (var kv in rule.Features)
                {
                    bool actual = activeFeatures != null && activeFeatures.TryGetValue(kv.Key, out var v) && v;
                    if (actual != kv.Value)
                    {
                        matches = false;
                        break;
                    }
                }
            }

            if (matches)
                allowed = string.Equals(rule.Action, "allow", StringComparison.OrdinalIgnoreCase);
        }

        return allowed;
    }

    /// <summary>
    /// Converts Maven coordinate "group:artifact:version[:classifier][@ext]" to relative path.
    /// </summary>
    public static string MavenCoordinateToRelativePath(string coordinate)
    {
        string ext = "jar";
        string main = coordinate;
        int atIdx = main.IndexOf('@');
        if (atIdx > 0)
        {
            ext = main[(atIdx + 1)..];
            main = main[..atIdx];
        }

        var parts = main.Split(':');
        if (parts.Length < 3)
            throw new ArgumentException($"无效的 Maven 坐标: {coordinate}");

        string groupPath = parts[0].Replace('.', '/');
        string artifact = parts[1];
        string version = parts[2];
        string? classifier = parts.Length >= 4 ? parts[3] : null;

        string fileName = string.IsNullOrEmpty(classifier)
            ? $"{artifact}-{version}.{ext}"
            : $"{artifact}-{version}-{classifier}.{ext}";

        return $"{groupPath}/{artifact}/{version}/{fileName}";
    }

    public static string GetLibraryDedupKey(LibraryEntry lib)
    {
        var main = lib.Name.Split('@')[0];
        var parts = main.Split(':');
        string nativeTag = lib.Natives != null && lib.Natives.ContainsKey("windows") ? ":native-win" : "";
        if (parts.Length >= 4)
            return $"{parts[0]}:{parts[1]}:{parts[3]}{nativeTag}";
        if (parts.Length >= 2)
            return $"{parts[0]}:{parts[1]}{nativeTag}";
        return lib.Name;
    }

    public static string? GetWindowsNativeClassifierKey(LibraryEntry lib)
    {
        if (lib.Natives == null) return null;
        if (!lib.Natives.TryGetValue("windows", out var key) || string.IsNullOrWhiteSpace(key))
            return null;
        return key.Replace("${arch}", Environment.Is64BitOperatingSystem ? "64" : "32");
    }

    public static VersionCustomConfig LoadVersionCustomConfig(string versionDir)
    {
        var path = Path.Combine(versionDir, VersionCustomConfigFileName);
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<VersionCustomConfig>(json, CryptoStorageService.JsonOptions) ?? new VersionCustomConfig();
            }
        }
        catch { }
        return new VersionCustomConfig();
    }

    public static void SaveVersionCustomConfig(string versionDir, VersionCustomConfig cfg)
    {
        var path = Path.Combine(versionDir, VersionCustomConfigFileName);
        CryptoStorageService.AtomicWriteJson(path, cfg);
    }

    public static List<LocalModItem> GetLocalMods(LocalVersionInfo version)
    {
        var modsDir = Path.Combine(version.GameDirectory, "mods");
        var list = new List<LocalModItem>();
        if (!Directory.Exists(modsDir))
            return list;

        foreach (var file in Directory.EnumerateFiles(modsDir))
        {
            var name = Path.GetFileName(file);
            bool enabled = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
            bool disabled = name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);
            if (!enabled && !disabled) continue;

            var fi = new FileInfo(file);
            var fallbackDisplay = disabled ? name[..^".jar.disabled".Length] : name[..^".jar".Length];
            var meta = ModMetadataReader.ReadMetadata(file);
            list.Add(new LocalModItem
            {
                FileName = name,
                FullPath = file,
                DisplayName = meta.Name ?? fallbackDisplay,
                ModVersion = meta.Version,
                Description = meta.Description,
                LoaderTag = meta.LoaderTag,
                SizeBytes = fi.Length,
                IsEnabled = enabled
            });
        }

        return list.OrderByDescending(m => m.IsEnabled).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void ToggleModEnabled(LocalModItem mod)
    {
        if (!File.Exists(mod.FullPath)) return;
        string newPath = mod.IsEnabled
            ? mod.FullPath + ".disabled"
            : mod.FullPath[..^".disabled".Length];

        File.Move(mod.FullPath, newPath, overwrite: true);
        mod.FullPath = newPath;
        mod.FileName = Path.GetFileName(newPath);
        mod.IsEnabled = !mod.IsEnabled;
    }

    public static List<LocalModItem> GetLocalPacks(LocalVersionInfo version, string subFolder)
    {
        var dir = Path.Combine(version.GameDirectory, subFolder);
        var list = new List<LocalModItem>();
        if (!Directory.Exists(dir)) return list;

        foreach (var file in Directory.EnumerateFiles(dir, "*.zip"))
        {
            var fi = new FileInfo(file);
            list.Add(new LocalModItem
            {
                FileName = fi.Name,
                FullPath = fi.FullName,
                DisplayName = Path.GetFileNameWithoutExtension(fi.Name),
                SizeBytes = fi.Length,
                IsEnabled = true
            });
        }
        return list.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<LocalSaveItem> GetLocalSaves(LocalVersionInfo version)
    {
        var savesDir = Path.Combine(version.GameDirectory, "saves");
        var list = new List<LocalSaveItem>();
        if (!Directory.Exists(savesDir)) return list;

        foreach (var dir in Directory.EnumerateDirectories(savesDir))
        {
            var di = new DirectoryInfo(dir);
            long size = 0;
            try
            {
                foreach (var f in di.EnumerateFiles("*", SearchOption.AllDirectories))
                    size += f.Length;
            }
            catch { }

            list.Add(new LocalSaveItem
            {
                FolderName = di.Name,
                FullPath = di.FullName,
                LastModified = di.LastWriteTime,
                SizeBytes = size
            });
        }
        return list.OrderByDescending(s => s.LastModified).ToList();
    }

    public static List<LocalScreenshotItem> GetLocalScreenshots(LocalVersionInfo version, int maxCount = 36)
    {
        var dir = Path.Combine(version.GameDirectory, "screenshots");
        var list = new List<LocalScreenshotItem>();
        if (!Directory.Exists(dir)) return list;

        var files = Directory.EnumerateFiles(dir, "*.png")
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.LastWriteTime)
            .Take(maxCount);

        foreach (var fi in files)
        {
            System.Windows.Media.Imaging.BitmapImage? thumb = null;
            try
            {
                thumb = new System.Windows.Media.Imaging.BitmapImage();
                thumb.BeginInit();
                thumb.UriSource = new Uri(fi.FullName);
                thumb.DecodePixelWidth = 200; // Ultra-low memory bounded decode
                thumb.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                thumb.EndInit();
                thumb.Freeze();
            }
            catch { thumb = null; }

            list.Add(new LocalScreenshotItem
            {
                FileName = fi.Name,
                FullPath = fi.FullName,
                TakenAt = fi.LastWriteTime,
                Thumbnail = thumb
            });
        }
        return list;
    }

    public static async Task BackupSaveToZipAsync(LocalSaveItem save, string destinationZipPath)
    {
        var dir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        await Task.Run(() => ZipFile.CreateFromDirectory(save.FullPath, destinationZipPath, CompressionLevel.Optimal, includeBaseDirectory: true));
    }

    public static void DeleteVersion(LocalVersionInfo version)
    {
        if (Directory.Exists(version.VersionDirectory))
            Directory.Delete(version.VersionDirectory, recursive: true);
    }

    public static string RenameVersion(string mcDir, LocalVersionInfo version, string newRawName)
    {
        var newId = GameInstallerService.SanitizeFolderName(newRawName);
        if (string.IsNullOrWhiteSpace(newId))
            throw new ArgumentException("新版本名称不能为空");

        var versionsRoot = Path.Combine(mcDir, "versions");
        var newDir = Path.Combine(versionsRoot, newId);
        if (Directory.Exists(newDir))
            throw new InvalidOperationException($"已存在名为「{newId}」的版本目录");

        Directory.Move(version.VersionDirectory, newDir);

        var oldJson = Path.Combine(newDir, $"{version.Id}.json");
        var newJson = Path.Combine(newDir, $"{newId}.json");
        if (File.Exists(oldJson))
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(oldJson, Encoding.UTF8))?.AsObject();
            if (node != null)
            {
                if (node["jar"] == null && node["inheritsFrom"] == null && File.Exists(Path.Combine(newDir, $"{version.Id}.jar")))
                {
                    File.Move(Path.Combine(newDir, $"{version.Id}.jar"), Path.Combine(newDir, $"{newId}.jar"));
                }
                node["id"] = newId;
                File.WriteAllText(newJson, node.ToJsonString(CryptoStorageService.JsonOptions), Encoding.UTF8);
                if (!string.Equals(oldJson, newJson, StringComparison.OrdinalIgnoreCase))
                    File.Delete(oldJson);
            }
        }
        return newId;
    }

    public static string DuplicateVersion(string mcDir, LocalVersionInfo version, string newRawName)
    {
        var baseNewId = GameInstallerService.SanitizeFolderName(newRawName);
        if (string.IsNullOrWhiteSpace(baseNewId))
            throw new ArgumentException("副本名称不能为空");

        var versionsRoot = Path.Combine(mcDir, "versions");
        var newId = baseNewId;
        int suffix = 2;
        while (Directory.Exists(Path.Combine(versionsRoot, newId)))
            newId = $"{baseNewId}_{suffix++}";

        var srcDir = version.VersionDirectory;
        var dstDir = Path.Combine(versionsRoot, newId);
        Directory.CreateDirectory(dstDir);

        static void CopyDirFiltered(string src, string dst, string rootSrc)
        {
            Directory.CreateDirectory(dst);
            foreach (var file in Directory.EnumerateFiles(src))
            {
                var name = Path.GetFileName(file);
                if (src == rootSrc && name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    continue; // Avoid duplicating standalone vanilla jar; rewritten JSON will point to original jar
                File.Copy(file, Path.Combine(dst, name), overwrite: true);
            }
            foreach (var sub in Directory.EnumerateDirectories(src))
            {
                var dirName = Path.GetFileName(sub);
                if (src == rootSrc &&
                    (dirName.Equals("logs", StringComparison.OrdinalIgnoreCase) ||
                     dirName.Equals("crash-reports", StringComparison.OrdinalIgnoreCase) ||
                     dirName.EndsWith("-natives", StringComparison.OrdinalIgnoreCase)))
                    continue;
                CopyDirFiltered(sub, Path.Combine(dst, dirName), rootSrc);
            }
        }

        CopyDirFiltered(srcDir, dstDir, srcDir);

        var oldJson = Path.Combine(dstDir, $"{version.Id}.json");
        var newJson = Path.Combine(dstDir, $"{newId}.json");
        if (File.Exists(oldJson))
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(oldJson, Encoding.UTF8))?.AsObject();
            if (node != null)
            {
                if (node["jar"] == null && node["inheritsFrom"] == null && File.Exists(Path.Combine(srcDir, $"{version.Id}.jar")))
                    node["jar"] = version.Id;
                node["id"] = newId;
                File.WriteAllText(newJson, node.ToJsonString(CryptoStorageService.JsonOptions), Encoding.UTF8);
                if (!string.Equals(oldJson, newJson, StringComparison.OrdinalIgnoreCase))
                    File.Delete(oldJson);
            }
        }

        // Preserve user overrides on the clone while resetting playtime stats
        var customCfg = LoadVersionCustomConfig(dstDir);
        customCfg.LastPlayedUtc = null;
        customCfg.TotalPlayMinutes = 0;
        SaveVersionCustomConfig(dstDir, customCfg);

        return newId;
    }

    public static string? GetLatestCrashReportPath(LocalVersionInfo version)
    {
        var crashDir = Path.Combine(version.GameDirectory, "crash-reports");
        if (!Directory.Exists(crashDir)) return null;
        return Directory.EnumerateFiles(crashDir, "*.txt")
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }
}
