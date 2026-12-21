namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>How a decompiled type changed between two version tags.</summary>
public enum ChangeKind { Added, Removed, Modified }

/// <summary>One decompiled type file that changed between two tags. <c>Path</c> is relative to the branch folder.</summary>
public sealed record TypeChange(string Assembly, string Namespace, string TypeName, ChangeKind Kind, string Path);

/// <summary>A type in the decompiled reference (game or BaseLib). <c>Path</c> is relative to the branch folder.</summary>
public sealed record VanillaType(string Assembly, string Namespace, string TypeName, string Path);

/// <summary>A type added to the game after the mod started, and the version ("v0.113.0") that added it.</summary>
public sealed record NewType(VanillaType Type, string Version);

/// <summary>A harmony patch target: the patched type and, when the attribute names it, the method.</summary>
public sealed record PatchedMember(VanillaType Type, string? Method);

/// <summary>The vanilla types and harmony targets one mod source file references. <c>RelativePath</c> uses '/'.</summary>
public sealed record FileReferences(string RelativePath, IReadOnlyList<VanillaType> Types, IReadOnlyList<PatchedMember> HarmonyTargets);

/// <summary>Lines added and deleted in one file, whitespace ignored (git diff --numstat -w).</summary>
public sealed record LineDelta(int Added, int Deleted);

/// <summary>One announcement from the game's Steam news feed, BBCode stripped.</summary>
public sealed record PatchNote(string Gid, string Title, string Url, DateTimeOffset Date, string Contents);

/// <summary>A patch note that names a type, with the surrounding text.</summary>
public sealed record PatchNoteMention(string Title, string Url, string Snippet);

/// <summary>
/// A new type in an enumerated namespace: the game commands its source awaits that the mod's existing entries from the
/// same namespace also await, and which of those entries they are. Shared commands mean the mod's existing machinery
/// (sinks, patches) likely already measures the new type's effect.
/// </summary>
public sealed record NewTypeEvidence(string TypeName, string Path, string[] SharedCommands, string[] SharedWith);

/// <summary>Finding kind names, stable across versions because they appear in issue bodies.</summary>
public static class FindingKinds
{
    /// <summary>A type was added to a namespace that one mod file references many types from (a curated list).</summary>
    public const string NewInEnumeratedNamespace = "new-in-enumerated-namespace";

    /// <summary>A type the mod references no longer exists.</summary>
    public const string ReferencedTypeRemoved = "referenced-type-removed";

    /// <summary>A type the mod references changed (whitespace ignored).</summary>
    public const string ReferencedTypeChanged = "referenced-type-changed";

    /// <summary>A type the mod patches with harmony changed.</summary>
    public const string HarmonyTargetChanged = "harmony-target-changed";

    /// <summary>The patch notes name a type the mod references, with no source change detected for it.</summary>
    public const string PatchNotesMention = "patch-notes-mention";
}

/// <summary>
/// One relevant change. Per-file kinds (removed, harmony, new-in-enumerated-namespace) name the mod file where the fix
/// goes; per-mod kinds (referenced-type-changed, patch-notes-mention) have an empty <c>File</c> and list one line per
/// type with the files using it in <c>Details</c>. <c>Version</c> is the game version the change belongs to: the one that
/// added a new type, else the target version. <c>Id</c> is stable for the same mod, kind, file, namespace and version, so a finding is filed as an issue at most once per game version, whichever branch ships it. <c>Severity</c> is high, medium or low.
/// </summary>
public sealed record Finding(
    string Id,
    string Kind,
    string Severity,
    string File,
    string Namespace,
    string Summary,
    string Suggestion,
    string[] Types,
    NewTypeEvidence[] NewTypes,
    PatchNoteMention[] PatchNotes,
    string[] Details,
    string Version);

/// <summary>Severity ordering: high &gt; medium &gt; low.</summary>
public static class Severity
{
    /// <summary>Rank of a severity name; unknown names rank lowest.</summary>
    public static int Rank(string severity) => severity.ToLowerInvariant() switch { "high" => 3, "medium" => 2, "low" => 1, _ => 0 };

    /// <summary>True when <paramref name="severity"/> is at or above <paramref name="minimum"/>.</summary>
    public static bool AtLeast(string severity, string minimum) => Rank(severity) >= Math.Max(1, Rank(minimum));
}

/// <summary>
/// The impact of a game update on one mod: findings between the tag of the mod's <c>min_game_version</c> (or an
/// explicit tag) and the newest decompiled tag. <c>GitHubRepo</c> is the origin remote as owner/name when it is a
/// GitHub repo, which is what makes issue filing available. <c>Note</c> explains an empty or partial result.
/// The two tags may belong to different branches: a mod ported to live is compared with a newer beta directly.
/// </summary>
public sealed record ModImpact(
    string ModId,
    string RepoPath,
    string? MinGameVersion,
    string? FromTag,
    string ToTag,
    string? GitHubRepo,
    Finding[] Findings,
    string? Note)
{
    /// <summary>Branch of the target tag: <c>main</c> is live, anything else a beta.</summary>
    public string Branch => VersionTags.BranchOf(ToTag);
}

/// <summary>Title, link and date of a patch note used in a report.</summary>
public sealed record PatchNoteSummary(string Title, string Url, DateTimeOffset Date);

/// <summary>
/// The patch watcher's output for every known mod repo on every watched branch (one <see cref="ModImpact"/> per
/// mod and branch), written to <c>.cache/patch-watch/report.json</c> and read by
/// <c>hooks/patch-alert.js</c>. Mods with no findings are kept so the hook can tell "checked, nothing relevant" from
/// "not checked".
/// </summary>
public sealed record PatchReport(
    DateTimeOffset GeneratedAt,
    string[] Branches,
    string[] Warnings,
    PatchNoteSummary[] PatchNotes,
    ModImpact[] Mods);
