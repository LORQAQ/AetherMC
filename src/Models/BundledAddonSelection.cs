using AetherMC.Models;

namespace AetherMC.Models;

/// <summary>
/// Represents a Mod, Shader Pack, or Resource Pack queued to be installed
/// directly alongside a brand-new Minecraft version core!
/// </summary>
public class BundledAddonSelection
{
    public string ProjectId { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ProjectType { get; set; } = "mod"; // "mod" | "shader" | "resourcepack"
    public string? IconUrl { get; set; }

    public string TypeBadge => ProjectType switch
    {
        "shader" => "光影",
        "resourcepack" => "资源包",
        _ => "模组"
    };

    public string TypeBadgeColor => ProjectType switch
    {
        "shader" => "#F59E0B",
        "resourcepack" => "#A855F7",
        _ => "#38BDF8"
    };
}
