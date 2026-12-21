using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// Everything <see cref="ImpactAnalyzer"/> needs for one mod: the type changes between two tags, the mod's references,
/// the <c>*Cmd</c> calls of every relevant type at the newer tag (keyed by decompiled path), patch notes, whitespace-
/// insensitive line counts of modified files, and a unified diff per path (used only for harmony targets).
/// <c>NewTypes</c> are the types lists are checked against, which can reach further back than <c>Changes</c>; null
/// means the types <c>Changes</c> added.
/// </summary>
public sealed record AnalysisInput(
    string ModId,
    string FromTag,
    string ToTag,
    IReadOnlyList<TypeChange> Changes,
    IReadOnlyList<FileReferences> Files,
    IReadOnlyDictionary<string, IReadOnlySet<string>> CommandsByPath,
    IReadOnlyList<PatchNote> Notes,
    IReadOnlyDictionary<string, LineDelta> LineDeltas,
    Func<string, string?> DiffForPath,
    int SiblingThreshold = AnalysisInput.DefaultSiblingThreshold,
    IReadOnlyList<NewType>? NewTypes = null)
{
    /// <summary>
    /// References from one namespace in one file that mark a curated list. Measured on spire-qol: its lists reference
    /// 30 to 120 types of one namespace, ordinary files 1 to 4.
    /// </summary>
    public const int DefaultSiblingThreshold = 10;
}

/// <summary>
/// Turns a version diff into findings for one mod, and only findings that touch something the mod references.
/// Per mod file (the file is where the fix goes):
/// <list type="bullet">
/// <item>a referenced type was removed (high)</item>
/// <item>a harmony-patched method's name is on a changed line of its type (high)</item>
/// <item>a type was added to a namespace from which the file references at least <c>SiblingThreshold</c> types, the
/// mark of a curated list such as spire-qol's tracked relics, and no list of the mod has it yet (medium); one finding
/// per game version that added types, ranked by the game commands they share with the list's existing entries</item>
/// </list>
/// Per mod (one finding each, low): every other referenced type that changed beyond whitespace (harmony targets whose
/// patched method was not touched included), and patch notes naming a referenced type that has no source change.
/// </summary>
public static class ImpactAnalyzer
{
    /// <summary>Patch note snippets kept per finding; keeps results and issue bodies readable.</summary>
    public const int MaxMentionsPerFinding = 10;

    /// <summary>Example names kept per list (existing entries sharing a command, files using a type).</summary>
    public const int MaxExamples = 5;

    private static string FileList(SortedSet<string> files) =>
        string.Join(", ", files.Take(MaxExamples)) + (files.Count > MaxExamples ? $" and {files.Count - MaxExamples} more" : "");

    /// <summary>Applies the rules above; the result is empty when nothing the mod references changed.</summary>
    public static List<Finding> Analyze(AnalysisInput input)
    {
        var changes = input.Changes.GroupBy(c => c.Path).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var toVersion = VersionTags.VersionOf(input.ToTag);
        var newTypes = input.NewTypes ?? input.Changes.Where(c => c.Kind == ChangeKind.Added)
            .Select(c => new NewType(new VanillaType(c.Assembly, c.Namespace, c.TypeName, c.Path), toVersion)).ToList();
        // a type in any of the mod's lists is handled: a second list (relics by effect, say) need not repeat it
        var listed = input.Files.SelectMany(f => f.Types.GroupBy(t => t.Namespace).Where(g => g.Count() >= input.SiblingThreshold))
            .SelectMany(g => g).Select(t => t.Path).ToHashSet(StringComparer.Ordinal);
        var findings = new List<Finding>();
        // type path -> files that reference it, for the per-mod findings
        var changedUses = new SortedDictionary<string, (VanillaType Type, SortedSet<string> Files)>(StringComparer.Ordinal);
        var mentionUses = new SortedDictionary<string, (VanillaType Type, SortedSet<string> Files, PatchNoteMention[] Mentions)>(StringComparer.Ordinal);

        foreach (var file in input.Files)
        {
            var removed = file.Types.Where(t => KindOf(changes, t.Path) == ChangeKind.Removed).ToList();
            if (removed.Count > 0)
                findings.Add(Make(input, FindingKinds.ReferencedTypeRemoved, "high", file.RelativePath, removed,
                    $"{removed.Count} type(s) {file.RelativePath} references no longer exist in {toVersion}: {Names(removed)}",
                    "Replace or drop these references; the mod will fail to load or compile against the new game version.",
                    [], NotesFor(input, removed), []));

            var hits = file.HarmonyTargets
                .Where(h => h.Method is not null && Modified(input, changes, h.Type.Path) && MethodOnChangedLine(input.DiffForPath(h.Type.Path), h.Method))
                .ToList();
            if (hits.Count > 0)
                findings.Add(Make(input, FindingKinds.HarmonyTargetChanged, "high", file.RelativePath,
                    hits.Select(h => h.Type).DistinctBy(t => t.Path).ToList(),
                    $"Harmony-patched methods in {file.RelativePath} are on changed lines in {toVersion}: {string.Join(", ", hits.Select(h => $"{h.Type.TypeName}.{h.Method}"))}",
                    $"Re-read the patched methods with ref_get_type (branch '{VersionTags.BranchOf(input.ToTag)}') and check each patch still matches their signature and behavior.",
                    [], [], hits.Select(h => $"{h.Type.TypeName}.{h.Method}").ToArray()));
            var hitPaths = hits.Select(h => h.Type.Path).ToHashSet(StringComparer.Ordinal);

            foreach (var t in file.Types.Where(t => !hitPaths.Contains(t.Path) && Modified(input, changes, t.Path)))
            {
                if (!changedUses.TryGetValue(t.Path, out var use)) changedUses[t.Path] = use = (t, new SortedSet<string>(StringComparer.Ordinal));
                use.Files.Add(file.RelativePath);
            }

            foreach (var group in file.Types.GroupBy(t => t.Namespace).Where(g => g.Count() >= input.SiblingThreshold))
            {
                var shortNs = group.Key[(group.Key.LastIndexOf('.') + 1)..];
                foreach (var added in newTypes
                    .Where(n => n.Type.Namespace == group.Key && n.Type.Assembly == group.First().Assembly && !listed.Contains(n.Type.Path))
                    .GroupBy(n => n.Version).OrderBy(g => VersionTags.Parse(g.Key)))
                {
                    var evidence = added.Select(a => Evidence(input, a.Type, group)).OrderByDescending(e => e.SharedCommands.Length)
                        .ThenBy(e => e.TypeName, StringComparer.Ordinal).ToArray();
                    findings.Add(Make(input, FindingKinds.NewInEnumeratedNamespace, "medium", file.RelativePath, [],
                        $"{evidence.Length} {shortNs} type(s) added in {added.Key} are in none of the mod's lists, and {file.RelativePath} lists {group.Count()} {shortNs} types: " +
                        string.Join(", ", evidence.Select(e => e.TypeName)),
                        $"Review each new type and add the ones that fit to {file.RelativePath}; types that await the same game commands as existing entries come first and likely need only a list entry. Dismiss the rest with patch_dismiss.",
                        evidence, added.SelectMany(a => PatchNotesMatcher.Mentions(a.Type.TypeName, input.Notes)).ToArray(), [], group.Key, added.Key));
                }
            }

            foreach (var t in file.Types.Where(t => !changes.ContainsKey(t.Path)))
            {
                if (!mentionUses.TryGetValue(t.Path, out var use))
                {
                    var mentions = PatchNotesMatcher.Mentions(t.TypeName, input.Notes);
                    if (mentions.Length == 0) continue;
                    mentionUses[t.Path] = use = (t, new SortedSet<string>(StringComparer.Ordinal), mentions);
                }
                use.Files.Add(file.RelativePath);
            }
        }

        if (changedUses.Count > 0)
        {
            var types = changedUses.Values.Select(u => u.Type).OrderBy(t => t.TypeName, StringComparer.Ordinal).ToList();
            findings.Add(Make(input, FindingKinds.ReferencedTypeChanged, "low", "", types,
                $"{types.Count} type(s) {input.ModId} references changed in {toVersion} (whitespace ignored)",
                "Check that the mod's assumptions about these types (hook names, values, behavior) still hold; ref_diff_versions with pathFilter shows each change.",
                [], [],
                changedUses.Values.OrderBy(u => u.Type.TypeName, StringComparer.Ordinal)
                    .Select(u => $"{u.Type.TypeName}{Delta(input, u.Type.Path)}: {FileList(u.Files)}").ToArray(), ""));
        }
        if (mentionUses.Count > 0)
        {
            var types = mentionUses.Values.Select(u => u.Type).OrderBy(t => t.TypeName, StringComparer.Ordinal).ToList();
            findings.Add(Make(input, FindingKinds.PatchNotesMention, "low", "", types,
                $"Patch notes mention {string.Join(", ", types.Select(t => PatchNotesMatcher.DisplayName(t.TypeName)))}, referenced by {input.ModId}, with no source change detected",
                "Read the patch note; the change may live in data, localization or a shared type the mod does not reference directly.",
                [], mentionUses.Values.SelectMany(u => u.Mentions).DistinctBy(m => m.Snippet).ToArray(),
                mentionUses.Values.OrderBy(u => u.Type.TypeName, StringComparer.Ordinal)
                    .Select(u => $"{u.Type.TypeName}: {FileList(u.Files)}").ToArray(), ""));
        }
        return findings;
    }

    private static ChangeKind? KindOf(Dictionary<string, TypeChange> changes, string path) =>
        changes.TryGetValue(path, out var c) ? c.Kind : null;

    /// <summary>Modified, and not a whitespace-only change when line counts are known.</summary>
    private static bool Modified(AnalysisInput input, Dictionary<string, TypeChange> changes, string path) =>
        KindOf(changes, path) == ChangeKind.Modified &&
        (!input.LineDeltas.TryGetValue(path, out var d) || d.Added + d.Deleted > 0);

    private static string Delta(AnalysisInput input, string path) =>
        input.LineDeltas.TryGetValue(path, out var d) ? $" (+{d.Added} -{d.Deleted})" : "";

    private static bool MethodOnChangedLine(string? diff, string method) =>
        diff is not null && diff.Replace("\r", "").Split('\n')
            .Any(l => l.Length > 0 && l[0] is '+' or '-' && !l.StartsWith("+++") && !l.StartsWith("---") &&
                      Regex.IsMatch(l, $@"\b{Regex.Escape(method)}\b"));

    private static NewTypeEvidence Evidence(AnalysisInput input, VanillaType added, IEnumerable<VanillaType> members)
    {
        var mine = input.CommandsByPath.TryGetValue(added.Path, out var c) ? c : new HashSet<string>();
        var shared = new SortedSet<string>(StringComparer.Ordinal);
        var with = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var m in members)
        {
            if (!input.CommandsByPath.TryGetValue(m.Path, out var theirs)) continue;
            var overlap = theirs.Where(mine.Contains).ToList();
            if (overlap.Count == 0) continue;
            shared.UnionWith(overlap);
            with.Add(m.TypeName);
        }
        // a few examples are enough to see the similarity; a 120-entry list repeated per new type is not
        return new NewTypeEvidence(added.TypeName, added.Path, shared.ToArray(), with.Take(MaxExamples).ToArray());
    }

    private static PatchNoteMention[] NotesFor(AnalysisInput input, IEnumerable<VanillaType> types) =>
        types.SelectMany(t => PatchNotesMatcher.Mentions(t.TypeName, input.Notes)).DistinctBy(m => m.Snippet).ToArray();

    private static string Names(IEnumerable<VanillaType> types) => string.Join(", ", types.Select(t => t.TypeName));

    private static Finding Make(AnalysisInput input, string kind, string severity, string file, IReadOnlyList<VanillaType> types,
        string summary, string suggestion, NewTypeEvidence[] newTypes, PatchNoteMention[] notes, string[] details, string? ns = null, string? version = null)
    {
        version ??= VersionTags.VersionOf(input.ToTag);
        ns ??= types.Select(t => t.Namespace).Distinct().Count() == 1 ? types[0].Namespace : "";
        var id = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{input.ModId}|{kind}|{file}|{ns}|{version}")))[..12].ToLowerInvariant();
        return new Finding(id, kind, severity, file, ns, summary, suggestion, types.Select(t => t.TypeName).ToArray(), newTypes,
            notes.DistinctBy(n => n.Snippet).Take(MaxMentionsPerFinding).ToArray(), details, version);
    }
}
