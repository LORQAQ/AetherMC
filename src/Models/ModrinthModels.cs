using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace AetherMC.Models;

public class ModrinthSearchResponse
{
    [JsonPropertyName("hits")]
    public List<ModrinthProjectHit> Hits { get; set; } = new();

    [JsonPropertyName("offset")]
    public int Offset { get; set; }

    [JsonPropertyName("limit")]
    public int Limit { get; set; }

    [JsonPropertyName("total_hits")]
    public int TotalHits { get; set; }
}

public class ModrinthProjectHit : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private ImageSource? _loadedIcon;
    private string? _onlineChineseDescription;

    [JsonIgnore]
    public ImageSource? LoadedIcon
    {
        get => _loadedIcon;
        set
        {
            if (!ReferenceEquals(_loadedIcon, value))
            {
                _loadedIcon = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LoadedIcon)));
            }
        }
    }

    [JsonIgnore]
    public string? OnlineChineseDescription
    {
        get => _onlineChineseDescription;
        set
        {
            if (!string.Equals(_onlineChineseDescription, value, StringComparison.Ordinal))
            {
                _onlineChineseDescription = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OnlineChineseDescription)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayDescription)));
            }
        }
    }
    [JsonPropertyName("project_id")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("slug")]
    public string Slug { get; set; } = string.Empty;

    [JsonPropertyName("project_type")]
    public string ProjectType { get; set; } = "mod";

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("icon_url")]
    public string? IconUrl { get; set; }

    [JsonIgnore]
    public string SourcePlatform { get; set; } = "Modrinth";

    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            var zh = AetherMC.Services.ModChineseNameService.GetChineseName(Slug, Title);
            return string.IsNullOrWhiteSpace(zh) ? Title : $"{zh}  ·  {Title}";
        }
    }

    [JsonIgnore]
    public string DisplayDescription =>
        AetherMC.Services.ModChineseNameService.GetChineseDescription(Slug, Title)
        ?? (!string.IsNullOrWhiteSpace(OnlineChineseDescription) ? OnlineChineseDescription : Description);

    [JsonIgnore]
    public string? SafeIconUrl => string.IsNullOrWhiteSpace(IconUrl) ? null : IconUrl;

    [JsonPropertyName("downloads")]
    public long Downloads { get; set; }

    [JsonPropertyName("follows")]
    public int Follows { get; set; }

    [JsonPropertyName("categories")]
    public List<string> Categories { get; set; } = new();

    [JsonPropertyName("versions")]
    public List<string> Versions { get; set; } = new();

    [JsonPropertyName("date_modified")]
    public DateTimeOffset DateModified { get; set; }

    [JsonIgnore]
    public string DownloadsText => Downloads switch
    {
        >= 1_000_000 => $"{Downloads / 1_000_000.0:F1}M 次下载",
        >= 1_000 => $"{Downloads / 1_000.0:F1}K 次下载",
        _ => $"{Downloads} 次下载"
    };

    [JsonIgnore]
    public string CategoriesSummary => string.Join(" · ", Categories.Take(4));

    [JsonIgnore]
    public string ProjectTypeLabel => ProjectType switch
    {
        "mod" => "模组",
        "modpack" => "整合包",
        "resourcepack" => "资源包",
        "shader" => "光影包",
        "datapack" => "数据包",
        "world" => "地图存档",
        _ => ProjectType
    };
}

public class ModrinthProjectVersion
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("project_id")]
    public string ProjectId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version_number")]
    public string VersionNumber { get; set; } = string.Empty;

    [JsonPropertyName("version_type")]
    public string VersionType { get; set; } = "release";

    [JsonPropertyName("game_versions")]
    public List<string> GameVersions { get; set; } = new();

    [JsonPropertyName("loaders")]
    public List<string> Loaders { get; set; } = new();

    [JsonPropertyName("files")]
    public List<ModrinthFile> Files { get; set; } = new();

    [JsonPropertyName("dependencies")]
    public List<ModrinthDependency> Dependencies { get; set; } = new();

    [JsonPropertyName("date_published")]
    public DateTimeOffset DatePublished { get; set; }

    [JsonIgnore]
    public ModrinthFile? PrimaryFile => Files.FirstOrDefault(f => f.Primary) ?? Files.FirstOrDefault();

    [JsonIgnore]
    public string SummaryLine =>
        $"{VersionNumber}  [{string.Join("/", Loaders)}]  MC: {string.Join(", ", GameVersions.Take(3))}{(GameVersions.Count > 3 ? "..." : "")}";
}

public class ModrinthFile
{
    [JsonPropertyName("hashes")]
    public Dictionary<string, string> Hashes { get; set; } = new();

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("filename")]
    public string Filename { get; set; } = string.Empty;

    [JsonPropertyName("primary")]
    public bool Primary { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

public class ModrinthDependency
{
    [JsonPropertyName("version_id")]
    public string? VersionId { get; set; }

    [JsonPropertyName("project_id")]
    public string? ProjectId { get; set; }

    [JsonPropertyName("dependency_type")]
    public string DependencyType { get; set; } = string.Empty;
}

public class MrpackIndex
{
    [JsonPropertyName("formatVersion")]
    public int FormatVersion { get; set; }

    [JsonPropertyName("game")]
    public string Game { get; set; } = "minecraft";

    [JsonPropertyName("versionId")]
    public string VersionId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("files")]
    public List<MrpackFile> Files { get; set; } = new();

    [JsonPropertyName("dependencies")]
    public Dictionary<string, string> Dependencies { get; set; } = new();
}

public class MrpackFile
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("hashes")]
    public Dictionary<string, string> Hashes { get; set; } = new();

    [JsonPropertyName("env")]
    public MrpackEnv? Env { get; set; }

    [JsonPropertyName("downloads")]
    public List<string> Downloads { get; set; } = new();

    [JsonPropertyName("fileSize")]
    public long FileSize { get; set; }
}

public class MrpackEnv
{
    [JsonPropertyName("client")]
    public string? Client { get; set; }

    [JsonPropertyName("server")]
    public string? Server { get; set; }
}
