using System.Text.Json;
using ModelContextProtocol;

namespace Sts2DevMcp.Services;

/// <summary>
/// A mod repo laid out like the boilerplate: one <c>&lt;Id&gt;.csproj</c> at the top, the manifest <c>&lt;Id&gt;.json</c>
/// beside it, resources under <c>&lt;Id&gt;/</c>, and the committed Workshop listing under <c>workshop/</c>.
/// </summary>
public sealed class ModRepo
{
    public string Root { get; }
    public string ModId { get; }
    public string ManifestPath => Path.Combine(Root, ModId + ".json");
    public string ImagePath => Path.Combine(Root, ModId, "mod_image.png");
    public string ListingDir => Path.Combine(Root, "workshop");
    public string ListingPath => Path.Combine(ListingDir, "workshop.json");
    public string ItemIdPath => Path.Combine(ListingDir, "mod_id.txt");
    public string DistDir => Path.Combine(Root, "dist");
    public string WorkspacePath => Path.Combine(DistDir, "workshop", ModId);
    public string ZipPath(string version) => Path.Combine(DistDir, $"{ModId}-{version.TrimStart('v', 'V')}.zip");

    /// <summary>Written by <c>workshop_check_prerequisites</c>; the pre-tool hook reads it before allowing a deploy.</summary>
    public string PrerequisiteStampPath => Path.Combine(DistDir, "workshop-prerequisites.json");

    private ModRepo(string root, string modId) { Root = root; ModId = modId; }

    /// <summary>Resolves a repo path; throws an <see cref="McpException"/> the client can show when it is not a mod repo.</summary>
    public static ModRepo Open(string? repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath)) throw new McpException("repoPath is required: the folder holding the mod's .csproj");
        var root = Path.GetFullPath(repoPath);
        if (!Directory.Exists(root)) throw new McpException($"repoPath does not exist: {root}");
        var csproj = Directory.GetFiles(root, "*.csproj").OrderBy(f => f).FirstOrDefault()
            ?? throw new McpException($"no .csproj at the top of {root}; pass the mod repo folder, not a subfolder");
        var modId = Path.GetFileNameWithoutExtension(csproj);
        if (!File.Exists(Path.Combine(root, modId + ".json")))
            throw new McpException($"manifest {modId}.json not found next to {Path.GetFileName(csproj)}; the manifest must be named after the csproj (the id rule)");
        return new ModRepo(root, modId);
    }

    /// <summary>Parsed manifest; the loader's own fields only.</summary>
    public JsonElement ReadManifest()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ManifestPath));
        return doc.RootElement.Clone();
    }

    public string ManifestVersion()
    {
        var m = ReadManifest();
        return m.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }

    /// <summary>The published item id from <c>workshop/mod_id.txt</c>, or null when the mod has never been uploaded.</summary>
    public long? ReadItemId()
    {
        if (!File.Exists(ItemIdPath)) return null;
        var raw = File.ReadAllText(ItemIdPath).Trim();
        return long.TryParse(raw, out var id) && id > 0 ? id : throw new McpException($"workshop/mod_id.txt must hold one numeric workshop item id, got '{raw}'");
    }

    /// <summary>
    /// True when the mod's thumbnail is a byte-for-byte copy of <paramref name="templateImagePath"/>, the boilerplate's own.
    /// A missing file on either side is false; a missing thumbnail has its own check.
    /// </summary>
    public bool HasTemplateImage(string templateImagePath) =>
        File.Exists(ImagePath) && File.Exists(templateImagePath)
        && File.ReadAllBytes(ImagePath).AsSpan().SequenceEqual(File.ReadAllBytes(templateImagePath));

    /// <summary>Records the item id after a first upload so later uploads update instead of creating a duplicate.</summary>
    public void WriteItemId(long itemId)
    {
        Directory.CreateDirectory(ListingDir);
        File.WriteAllText(ItemIdPath, itemId + "\n");
    }
}
