using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>What the developer dismissed for one mod: finding ids, and full names of new types that do not belong in any list.</summary>
public sealed record Dismissals(string[] Findings, string[] Types)
{
    /// <summary>Nothing dismissed.</summary>
    public static readonly Dismissals None = new([], []);
}

/// <summary>A harmony finding as first seen, with the hash its patch file had then.</summary>
public sealed record SeenFinding(Finding Finding, string FileHash);

/// <summary>
/// Keeps findings a port skipped from disappearing when the mod's <c>min_game_version</c> is raised. A new type for a
/// list needs no memory, since a list still lacks it. A harmony finding does: it stays open until its patch file
/// differs from when it was first seen, or until it is dismissed. <c>seen.json</c> is written only by the watcher
/// (under its lock), <c>dismissed.json</c> only by <c>patch_dismiss</c>; both are keyed by mod id.
/// </summary>
public static class OpenFindings
{
    private static string SeenPath(Workspace ws) => Path.Combine(PatchWatchPaths.Dir(ws), "seen.json");

    private static string DismissedPath(Workspace ws) => Path.Combine(PatchWatchPaths.Dir(ws), "dismissed.json");

    /// <summary>The mod's dismissals.</summary>
    public static Dismissals DismissedFor(Workspace ws, string modId) =>
        Load<Dismissals>(DismissedPath(ws)).GetValueOrDefault(modId, Dismissals.None);

    /// <summary>Replaces the mod's dismissals.</summary>
    public static void SaveDismissed(Workspace ws, string modId, Dismissals dismissals)
    {
        var all = Load<Dismissals>(DismissedPath(ws));
        all[modId] = dismissals;
        PatchWatchPaths.WriteAtomic(DismissedPath(ws), JsonSerializer.Serialize(all, PatchWatchPaths.Json));
    }

    /// <summary>Remembered findings the mod was ported past (at or below <paramref name="ported"/>) whose patch file is unchanged.</summary>
    public static List<Finding> Carried(Workspace ws, string modId, string repoRoot, Version ported) =>
        Load<Dictionary<string, SeenFinding>>(SeenPath(ws)).GetValueOrDefault(modId, []).Values
            .Where(s => VersionTags.Parse(s.Finding.Version) <= ported && HashOf(repoRoot, s.Finding.File) == s.FileHash)
            .Select(s => s.Finding).ToList();

    /// <summary>
    /// Remembers an impact's harmony findings. A known finding keeps its first hash, so a fix made during the port
    /// counts. Findings for versions the mod is not ported to yet are replaced by the current ones, which cover them.
    /// </summary>
    public static void Remember(Workspace ws, ModImpact impact)
    {
        if (impact.FromTag is null || VersionTags.Parse(impact.FromTag) is not { } ported) return;
        var all = Load<Dictionary<string, SeenFinding>>(SeenPath(ws));
        var known = all.GetValueOrDefault(impact.ModId, []);
        var next = known.Where(k => VersionTags.Parse(k.Value.Finding.Version) <= ported).ToDictionary(k => k.Key, k => k.Value);
        foreach (var f in impact.Findings.Where(f => f.Kind == FindingKinds.HarmonyTargetChanged && !next.ContainsKey(f.Id)))
            next[f.Id] = new SeenFinding(f, known.GetValueOrDefault(f.Id)?.FileHash ?? HashOf(impact.RepoPath, f.File));
        all[impact.ModId] = next;
        PatchWatchPaths.WriteAtomic(SeenPath(ws), JsonSerializer.Serialize(all, PatchWatchPaths.Json));
    }

    /// <summary>Content hash that ignores line ending style; empty for a missing file, which never matches a remembered one.</summary>
    private static string HashOf(string repoRoot, string file)
    {
        var path = Path.Combine(repoRoot, file);
        return File.Exists(path) ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(path).Replace("\r", "")))) : "";
    }

    private static Dictionary<string, T> Load<T>(string path)
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, T>>(File.ReadAllText(path), PatchWatchPaths.Json) ?? []; }
        catch (JsonException) { return []; }
    }
}
