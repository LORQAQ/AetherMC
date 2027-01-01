using System.Text.Json.Serialization;
using AetherMC.Services;

namespace AetherMC.Models;

public enum MirrorSourceMode
{
    Auto,
    BmclApi,
    Official
}

public enum JvmOptimizationPreset
{
    AutoSmart,
    G1GcTuned,
    ZgcLowLatency,
    LowMemoryCompact,
    VanillaDefault
}

public enum AfterLaunchAction
{
    MinimizeAndTrimMemory,
    KeepVisible,
    ExitLauncher
}

public enum VersionIsolationMode
{
    AllVersions,
    ModdedOnly,
    Disabled
}

public enum VisualThemePreset
{
    ObsidianFrost,
    SakuraDawn,
    EnderTwilight,
    OceanMonument,
    MicaNative
}

public class MinecraftDirectoryProfile
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsActive { get; set; }

    [JsonIgnore]
    public int VersionCount { get; set; }

    [JsonIgnore]
    public bool CanRemove { get; set; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? AppConfig.SuggestDirectoryLabel(Path)
        : Name;

    [JsonIgnore]
    public string VersionCountBadge => VersionCount > 0 ? $"{VersionCount} 个版本" : "空目录";

    [JsonIgnore]
    public string ComboLabel => $"{DisplayName} · {VersionCount}";
}

public class AppConfig
{
    public string MinecraftDirectory { get; set; } = GetDefaultMinecraftDir();
    public List<string> RecentMinecraftDirectories { get; set; } = new();
    public List<MinecraftDirectoryProfile> MinecraftDirectories { get; set; } = new();
    public string? SelectedVersionId { get; set; }
    public string? SelectedAccountId { get; set; }

    // Download settings
    public MirrorSourceMode MirrorMode { get; set; } = MirrorSourceMode.Auto;
    public int MaxDownloadConcurrency { get; set; } = 96;
    public bool EnableChunkedDownload { get; set; } = true;
    public int DownloadTimeoutSeconds { get; set; } = 30;

    // Java & Performance settings
    public bool AutoSelectJava { get; set; } = true;
    public string? CustomJavaPath { get; set; }
    public bool AutoMemoryAllocation { get; set; } = true;
    public int MaxMemoryMb { get; set; } = 4096;
    public int MinMemoryMb { get; set; } = 512;
    public JvmOptimizationPreset JvmPreset { get; set; } = JvmOptimizationPreset.AutoSmart;
    public string ExtraJvmArgs { get; set; } = string.Empty;
    public string ExtraGameArgs { get; set; } = string.Empty;

    // Game window & Isolation
    public VersionIsolationMode IsolationMode { get; set; } = VersionIsolationMode.AllVersions;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 720;
    public bool Fullscreen { get; set; } = false;

    // Launcher UX & Footprint
    public AfterLaunchAction AfterLaunch { get; set; } = AfterLaunchAction.MinimizeAndTrimMemory;
    public VisualThemePreset ThemePreset { get; set; } = VisualThemePreset.ObsidianFrost;
    public string AccentColorHex { get; set; } = "#10B981"; // Emerald
    public bool AutoCheckUpdates { get; set; } = true;
    public string CustomMicrosoftClientId { get; set; } = string.Empty;
    public List<string> RecentLaunchedVersions { get; set; } = new();
    public List<FavoriteServer> FavoriteServers { get; set; } = new();
    public string? QuickPlayServerAddress { get; set; }
    public string? CustomBackgroundImagePath { get; set; }
    public double BackgroundOpacity { get; set; } = 0.22;

    public static string GetDefaultMinecraftDir()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return System.IO.Path.Combine(appData, ".minecraft");
    }

    public static string NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return GetDefaultMinecraftDir();
        var trimmed = path.Trim().Trim('"');
        try
        {
            trimmed = System.IO.Path.GetFullPath(trimmed);
        }
        catch { }
        var root = System.IO.Path.GetPathRoot(trimmed);
        if (!string.IsNullOrEmpty(root) && string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return trimmed.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// If the user selected a parent directory that contains a ".minecraft" folder (and no direct "versions" folder),
    /// automatically resolves into that inner ".minecraft" directory.
    /// </summary>
    public static string ResolveMinecraftDirectorySelection(string selectedFolder)
    {
        var norm = NormalizeDirectoryPath(selectedFolder);
        try
        {
            var directVersions = System.IO.Path.Combine(norm, "versions");
            var innerMc = System.IO.Path.Combine(norm, ".minecraft");
            if (!System.IO.Directory.Exists(directVersions) && System.IO.Directory.Exists(innerMc))
                return NormalizeDirectoryPath(innerMc);
        }
        catch { }
        return norm;
    }

    public static string SuggestDirectoryLabel(string? path)
    {
        var norm = NormalizeDirectoryPath(path);
        if (string.Equals(norm, NormalizeDirectoryPath(GetDefaultMinecraftDir()), StringComparison.OrdinalIgnoreCase))
            return "官方默认目录";

        var leaf = System.IO.Path.GetFileName(norm);
        if (string.Equals(leaf, ".minecraft", StringComparison.OrdinalIgnoreCase))
        {
            var parentPath = System.IO.Path.GetDirectoryName(norm) ?? "";
            var parentName = System.IO.Path.GetFileName(parentPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(parentName))
                return parentName;
            if (parentPath.Length >= 2 && parentPath[1] == ':')
                return $"{char.ToUpperInvariant(parentPath[0])} 盘目录";
            return ".minecraft";
        }

        if (!string.IsNullOrWhiteSpace(leaf))
            return leaf;

        return norm.Length >= 2 && norm[1] == ':' ? $"{char.ToUpperInvariant(norm[0])} 盘目录" : "游戏目录";
    }

    public static int CountVersionsInDirectory(string? mcDir)
    {
        if (string.IsNullOrWhiteSpace(mcDir)) return 0;
        try
        {
            var versionsRoot = System.IO.Path.Combine(mcDir, "versions");
            if (!System.IO.Directory.Exists(versionsRoot)) return 0;
            int count = 0;
            foreach (var dir in System.IO.Directory.EnumerateDirectories(versionsRoot))
            {
                var id = System.IO.Path.GetFileName(dir);
                if (System.IO.File.Exists(System.IO.Path.Combine(dir, $"{id}.json")))
                    count++;
            }
            return count;
        }
        catch
        {
            return 0;
        }
    }

    public void EnsureDirectoryListInitialized()
    {
        MinecraftDirectory = NormalizeDirectoryPath(MinecraftDirectory);
        var defaultDir = NormalizeDirectoryPath(GetDefaultMinecraftDir());

        var dedup = new List<MinecraftDirectoryProfile>();
        void MergeEntry(string rawPath, string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            var norm = NormalizeDirectoryPath(rawPath);
            var existing = dedup.FirstOrDefault(x => string.Equals(x.Path, norm, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(rawName))
                    existing.Name = rawName.Trim();
                return;
            }
            dedup.Add(new MinecraftDirectoryProfile
            {
                Path = norm,
                Name = string.IsNullOrWhiteSpace(rawName) ? SuggestDirectoryLabel(norm) : rawName.Trim()
            });
        }

        foreach (var entry in MinecraftDirectories)
            MergeEntry(entry.Path, entry.Name);

        foreach (var legacy in RecentMinecraftDirectories)
            MergeEntry(legacy, null);

        MergeEntry(MinecraftDirectory, null);
        if (dedup.Count == 0 || !dedup.Any(x => string.Equals(x.Path, defaultDir, StringComparison.OrdinalIgnoreCase)))
        {
            // Keep default directory available in list when list was brand new or empty
            if (MinecraftDirectories.Count == 0)
                MergeEntry(defaultDir, "官方默认目录");
        }

        MinecraftDirectories = dedup;
        RecentMinecraftDirectories = dedup.Select(x => x.Path).ToList();

        bool canRemove = MinecraftDirectories.Count > 1;
        foreach (var item in MinecraftDirectories)
        {
            item.IsActive = string.Equals(item.Path, MinecraftDirectory, StringComparison.OrdinalIgnoreCase);
            item.VersionCount = CountVersionsInDirectory(item.Path);
            item.CanRemove = canRemove;
        }
    }

    public MinecraftDirectoryProfile AddOrActivateDirectory(string folderPath, string? customName = null, bool activate = true)
    {
        EnsureDirectoryListInitialized();
        var norm = NormalizeDirectoryPath(folderPath);
        var existing = MinecraftDirectories.FirstOrDefault(x => string.Equals(x.Path, norm, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            existing = new MinecraftDirectoryProfile
            {
                Path = norm,
                Name = string.IsNullOrWhiteSpace(customName) ? SuggestDirectoryLabel(norm) : customName.Trim()
            };
            MinecraftDirectories.Add(existing);
        }
        else if (!string.IsNullOrWhiteSpace(customName))
        {
            existing.Name = customName.Trim();
        }

        if (activate)
            MinecraftDirectory = norm;

        EnsureDirectoryListInitialized();
        return MinecraftDirectories.First(x => string.Equals(x.Path, norm, StringComparison.OrdinalIgnoreCase));
    }

    public bool RenameDirectory(string folderPath, string newName)
    {
        EnsureDirectoryListInitialized();
        var norm = NormalizeDirectoryPath(folderPath);
        var existing = MinecraftDirectories.FirstOrDefault(x => string.Equals(x.Path, norm, StringComparison.OrdinalIgnoreCase));
        if (existing == null || string.IsNullOrWhiteSpace(newName))
            return false;
        existing.Name = newName.Trim();
        return true;
    }

    public bool RemoveDirectory(string folderPath)
    {
        EnsureDirectoryListInitialized();
        if (MinecraftDirectories.Count <= 1)
            return false;

        var norm = NormalizeDirectoryPath(folderPath);
        var idx = MinecraftDirectories.FindIndex(x => string.Equals(x.Path, norm, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;

        MinecraftDirectories.RemoveAt(idx);
        RecentMinecraftDirectories.RemoveAll(p => string.Equals(NormalizeDirectoryPath(p), norm, StringComparison.OrdinalIgnoreCase));

        if (string.Equals(MinecraftDirectory, norm, StringComparison.OrdinalIgnoreCase))
            MinecraftDirectory = MinecraftDirectories[0].Path;

        EnsureDirectoryListInitialized();
        return true;
    }
}

public class VersionCustomConfig
{
    public bool? IsolateOverride { get; set; }
    public int? MaxMemoryMbOverride { get; set; }
    public string? CustomJavaPathOverride { get; set; }
    public string? ExtraJvmArgsOverride { get; set; }
    public int? WindowWidthOverride { get; set; }
    public int? WindowHeightOverride { get; set; }
    public bool? FullscreenOverride { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
    public double TotalPlayMinutes { get; set; }
    public string? Notes { get; set; }
}
