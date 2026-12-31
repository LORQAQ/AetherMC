using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AetherMC.Services;

public record ModJarMetadata(string? Name, string? Version, string? Description, string? LoaderTag);

/// <summary>
/// Fast, allocation-light Mod JAR inspector: reads fabric.mod.json, quilt.mod.json,
/// META-INF/neoforge.mods.toml, META-INF/mods.toml, or mcmod.info without extracting to disk.
/// </summary>
public static class ModMetadataReader
{
    public static ModJarMetadata ReadMetadata(string jarPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);

            // 1. Fabric (fabric.mod.json)
            var fabricEntry = zip.GetEntry("fabric.mod.json");
            if (fabricEntry != null)
            {
                using var sr = new StreamReader(fabricEntry.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                var root = doc.RootElement;
                string? name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? ver = root.TryGetProperty("version", out var v) ? v.GetString() : null;
                string? desc = root.TryGetProperty("description", out var d) ? d.GetString() : null;
                return new ModJarMetadata(Clean(name), Clean(ver), Truncate(desc, 120), "Fabric");
            }

            // 2. Quilt (quilt.mod.json)
            var quiltEntry = zip.GetEntry("quilt.mod.json");
            if (quiltEntry != null)
            {
                using var sr = new StreamReader(quiltEntry.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                if (doc.RootElement.TryGetProperty("quilt_loader", out var ql))
                {
                    string? ver = ql.TryGetProperty("version", out var v) ? v.GetString() : null;
                    string? name = null;
                    string? desc = null;
                    if (ql.TryGetProperty("metadata", out var meta))
                    {
                        name = meta.TryGetProperty("name", out var n) ? n.GetString() : null;
                        desc = meta.TryGetProperty("description", out var d) ? d.GetString() : null;
                    }
                    return new ModJarMetadata(Clean(name), Clean(ver), Truncate(desc, 120), "Quilt");
                }
            }

            // 3. NeoForge / Modern Forge (TOML)
            var neoEntry = zip.GetEntry("META-INF/neoforge.mods.toml");
            var forgeEntry = neoEntry ?? zip.GetEntry("META-INF/mods.toml");
            if (forgeEntry != null)
            {
                using var sr = new StreamReader(forgeEntry.Open(), Encoding.UTF8);
                var toml = sr.ReadToEnd();
                var name = MatchTomlString(toml, "displayName");
                var ver = MatchTomlString(toml, "version");
                if (ver != null && ver.Contains("${file.jarVersion}", StringComparison.OrdinalIgnoreCase))
                    ver = ReadManifestImplVersion(zip);
                var desc = MatchTomlString(toml, "description");
                return new ModJarMetadata(Clean(name), Clean(ver), Truncate(desc, 120), neoEntry != null ? "NeoForge" : "Forge");
            }

            // 4. Legacy Forge (mcmod.info)
            var legacyEntry = zip.GetEntry("mcmod.info");
            if (legacyEntry != null)
            {
                using var sr = new StreamReader(legacyEntry.Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                JsonElement? first = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement.EnumerateArray().FirstOrDefault()
                    : doc.RootElement.TryGetProperty("modList", out var ml) && ml.ValueKind == JsonValueKind.Array
                        ? ml.EnumerateArray().FirstOrDefault()
                        : null;
                if (first.HasValue && first.Value.ValueKind == JsonValueKind.Object)
                {
                    var obj = first.Value;
                    string? name = obj.TryGetProperty("name", out var n) ? n.GetString() : null;
                    string? ver = obj.TryGetProperty("version", out var v) ? v.GetString() : null;
                    string? desc = obj.TryGetProperty("description", out var d) ? d.GetString() : null;
                    return new ModJarMetadata(Clean(name), Clean(ver), Truncate(desc, 120), "Forge");
                }
            }
        }
        catch { }

        return new ModJarMetadata(null, null, null, null);
    }

    private static string? MatchTomlString(string toml, string key)
    {
        var mTriple = Regex.Match(toml, $@"(?m)^\s*{key}\s*=\s*'''([\s\S]*?)'''");
        if (mTriple.Success) return mTriple.Groups[1].Value.Trim();
        var mDoubleTriple = Regex.Match(toml, $@"(?m)^\s*{key}\s*=\s*""""""([\s\S]*?)""""""");
        if (mDoubleTriple.Success) return mDoubleTriple.Groups[1].Value.Trim();
        var mSingle = Regex.Match(toml, $@"(?m)^\s*{key}\s*=\s*""([^""\r\n]+)""");
        if (mSingle.Success) return mSingle.Groups[1].Value.Trim();
        return null;
    }

    private static string? ReadManifestImplVersion(ZipArchive zip)
    {
        var mf = zip.GetEntry("META-INF/MANIFEST.MF");
        if (mf == null) return null;
        using var sr = new StreamReader(mf.Open(), Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
                return line["Implementation-Version:".Length..].Trim();
        }
        return null;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Truncate(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var oneLine = Regex.Replace(s.Trim(), @"\s+", " ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
