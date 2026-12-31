using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherMC.Models;

public class VersionManifestV2
{
    [JsonPropertyName("latest")]
    public LatestVersions Latest { get; set; } = new();

    [JsonPropertyName("versions")]
    public List<RemoteVersionEntry> Versions { get; set; } = new();
}

public class LatestVersions
{
    [JsonPropertyName("release")]
    public string Release { get; set; } = string.Empty;

    [JsonPropertyName("snapshot")]
    public string Snapshot { get; set; } = string.Empty;
}

public class RemoteVersionEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "release";

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("releaseTime")]
    public DateTimeOffset ReleaseTime { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonIgnore]
    public string TypeLabel => Type switch
    {
        "release" => "正式版",
        "snapshot" => "快照",
        "old_beta" => "Beta",
        "old_alpha" => "Alpha",
        _ => Type
    };

    [JsonIgnore]
    public string NonReleaseTypeLabel => Type == "release" ? string.Empty : TypeLabel;

    [JsonIgnore]
    public string ReleaseDateText => ReleaseTime.LocalDateTime.ToString("yyyy-MM-dd");
}

public class VersionJson
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("inheritsFrom")]
    public string? InheritsFrom { get; set; }

    [JsonPropertyName("jar")]
    public string? Jar { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("mainClass")]
    public string? MainClass { get; set; }

    [JsonPropertyName("minecraftArguments")]
    public string? MinecraftArguments { get; set; }

    [JsonPropertyName("arguments")]
    public VersionArguments? Arguments { get; set; }

    [JsonPropertyName("assetIndex")]
    public AssetIndexInfo? AssetIndex { get; set; }

    [JsonPropertyName("assets")]
    public string? Assets { get; set; }

    [JsonPropertyName("downloads")]
    public VersionDownloads? Downloads { get; set; }

    [JsonPropertyName("javaVersion")]
    public VersionJavaInfo? JavaVersion { get; set; }

    [JsonPropertyName("libraries")]
    public List<LibraryEntry>? Libraries { get; set; }

    [JsonPropertyName("releaseTime")]
    public string? ReleaseTime { get; set; }
}

public class VersionArguments
{
    [JsonPropertyName("game")]
    public List<JsonElement>? Game { get; set; }

    [JsonPropertyName("jvm")]
    public List<JsonElement>? Jvm { get; set; }
}

public class AssetIndexInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("totalSize")]
    public long TotalSize { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

public class VersionDownloads
{
    [JsonPropertyName("client")]
    public DownloadArtifact? Client { get; set; }

    [JsonPropertyName("server")]
    public DownloadArtifact? Server { get; set; }
}

public class VersionJavaInfo
{
    [JsonPropertyName("component")]
    public string? Component { get; set; }

    [JsonPropertyName("majorVersion")]
    public int MajorVersion { get; set; }
}

public class LibraryEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("downloads")]
    public LibraryDownloads? Downloads { get; set; }

    [JsonPropertyName("natives")]
    public Dictionary<string, string>? Natives { get; set; }

    [JsonPropertyName("rules")]
    public List<VersionRule>? Rules { get; set; }

    [JsonPropertyName("extract")]
    public LibraryExtract? Extract { get; set; }
}

public class LibraryDownloads
{
    [JsonPropertyName("artifact")]
    public DownloadArtifact? Artifact { get; set; }

    [JsonPropertyName("classifiers")]
    public Dictionary<string, DownloadArtifact>? Classifiers { get; set; }
}

public class DownloadArtifact
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("sha1")]
    public string? Sha1 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;
}

public class LibraryExtract
{
    [JsonPropertyName("exclude")]
    public List<string>? Exclude { get; set; }
}

public class VersionRule
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = "allow";

    [JsonPropertyName("os")]
    public OsRule? Os { get; set; }

    [JsonPropertyName("features")]
    public Dictionary<string, bool>? Features { get; set; }
}

public class OsRule
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("arch")]
    public string? Arch { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

public class AssetIndexFile
{
    [JsonPropertyName("objects")]
    public Dictionary<string, AssetObject> Objects { get; set; } = new();
}

public class AssetObject
{
    [JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

public enum ModLoaderType
{
    Vanilla,
    Fabric,
    Forge,
    NeoForge,
    Quilt,
    OptiFine
}

public class LocalVersionInfo
{
    public string Id { get; set; } = string.Empty;
    public string MinecraftVersion { get; set; } = string.Empty;
    public ModLoaderType LoaderType { get; set; } = ModLoaderType.Vanilla;
    public string? LoaderVersion { get; set; }
    public string VersionDirectory { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public string GameDirectory { get; set; } = string.Empty;
    public bool IsIsolated { get; set; }
    public int RequiredJavaVersion { get; set; } = 17;
    public int ModCount { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
    public double TotalPlayMinutes { get; set; }

    public string PlaytimeText => TotalPlayMinutes switch
    {
        < 1 => string.Empty,
        < 60 => $"已玩 {(int)TotalPlayMinutes} 分钟",
        _ => $"已玩 {TotalPlayMinutes / 60.0:F1} 小时"
    };

    public string LoaderLabel => LoaderType switch
    {
        ModLoaderType.Fabric => string.IsNullOrEmpty(LoaderVersion) ? "Fabric" : $"Fabric {LoaderVersion}",
        ModLoaderType.Forge => string.IsNullOrEmpty(LoaderVersion) ? "Forge" : $"Forge {LoaderVersion}",
        ModLoaderType.NeoForge => string.IsNullOrEmpty(LoaderVersion) ? "NeoForge" : $"NeoForge {LoaderVersion}",
        ModLoaderType.Quilt => string.IsNullOrEmpty(LoaderVersion) ? "Quilt" : $"Quilt {LoaderVersion}",
        ModLoaderType.OptiFine => string.IsNullOrEmpty(LoaderVersion) ? "OptiFine" : $"OptiFine {LoaderVersion}",
        _ => "原版"
    };

    public string ShortLoaderName => LoaderType switch
    {
        ModLoaderType.Fabric => "Fabric",
        ModLoaderType.Forge => "Forge",
        ModLoaderType.NeoForge => "NeoForge",
        ModLoaderType.Quilt => "Quilt",
        ModLoaderType.OptiFine => "OptiFine",
        _ => "原版"
    };

    public string CompactSubtitle
    {
        get
        {
            var parts = new List<string> { ShortLoaderName };
            if (ModCount > 0) parts.Add($"{ModCount} 模组");
            if (!string.IsNullOrEmpty(PlaytimeText)) parts.Add(PlaytimeText);
            return string.Join(" · ", parts);
        }
    }

    public string LoaderBadgeColor => LoaderType switch
    {
        ModLoaderType.Fabric => "#EAB308",
        ModLoaderType.Forge => "#F97316",
        ModLoaderType.NeoForge => "#FB7185",
        ModLoaderType.Quilt => "#A855F7",
        ModLoaderType.OptiFine => "#06B6D4",
        _ => "#10B981"
    };

    public string ModrinthLoaderSlug => LoaderType switch
    {
        ModLoaderType.Fabric => "fabric",
        ModLoaderType.Forge => "forge",
        ModLoaderType.NeoForge => "neoforge",
        ModLoaderType.Quilt => "quilt",
        _ => ""
    };

    public override string ToString() => $"{Id} · {LoaderLabel}";
}

public class LocalModItem
{
    public string FileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? ModVersion { get; set; }
    public string? Description { get; set; }
    public string? LoaderTag { get; set; }
    public long SizeBytes { get; set; }
    public bool IsEnabled { get; set; }
    public string? LatestVersionLabel { get; set; }
    public string? LatestDownloadUrl { get; set; }
    public string? LatestFileName { get; set; }
    public string? LatestSha1 { get; set; }
    public bool HasUpdate => !string.IsNullOrWhiteSpace(LatestDownloadUrl);

    public string SizeText => SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024.0 * 1024.0):F2} MB"
        : $"{SizeBytes / 1024.0:F1} KB";

    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ModVersion)) parts.Add($"v{ModVersion}");
            if (!string.IsNullOrWhiteSpace(LoaderTag)) parts.Add(LoaderTag);
            parts.Add(SizeText);
            parts.Add(FileName);
            return string.Join(" · ", parts);
        }
    }

    public string StatusLabel => IsEnabled ? "已启用" : "已禁用";
    public string StatusColor => IsEnabled ? "#10B981" : "#64748B";
}

public class LocalSaveItem
{
    public string FolderName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public DateTime LastModified { get; set; }
    public long SizeBytes { get; set; }

    public string SizeText => SizeBytes >= 1024 * 1024
        ? $"{SizeBytes / (1024.0 * 1024.0):F2} MB"
        : $"{SizeBytes / 1024.0:F1} KB";
}

public class LoaderVersionOption
{
    public string Version { get; set; } = string.Empty;
    public string DisplayText { get; set; } = string.Empty;
    public bool IsRecommended { get; set; }
    public string? ExtraParam { get; set; } // e.g., OptiFine type/patch or Forge raw build

    public override string ToString() => DisplayText;
}

public class LocalScreenshotItem
{
    public string FileName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public DateTime TakenAt { get; set; }
    public System.Windows.Media.ImageSource? Thumbnail { get; set; }
}

public class ConsoleLogLine
{
    public string Text { get; init; } = string.Empty;
    public string ColorHex { get; init; } = "#CBD5E1";
    public bool IsWarningOrError { get; init; }
}
