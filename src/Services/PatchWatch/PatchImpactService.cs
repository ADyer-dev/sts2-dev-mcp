using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// Options for one mod's impact analysis. Tags default to the tag of the mod's <c>min_game_version</c> (the version it
/// was last ported to, on any branch) and the newest decompiled tag of <c>Branch</c>. Without a branch the target is the
/// branch of <c>ToTag</c>, else the one with the newest version. An explicit <c>FromTag</c> asks about exactly that range;
/// otherwise findings skipped in earlier ports are included and dismissed ones left out. <c>Notes</c> may hold every recent announcement;
/// only those published since the baseline tag are matched.
/// </summary>
public sealed record ImpactRequest(
    string? Branch = null,
    string? FromTag = null,
    string? ToTag = null,
    IReadOnlyList<PatchNote>? Notes = null,
    int SiblingThreshold = AnalysisInput.DefaultSiblingThreshold);

/// <summary>Reads the decompiled repo with git and the mod repos from disk to compute <see cref="ModImpact"/>s.</summary>
public static class PatchImpactService
{
    // stays well under the windows command line limit when paths are passed to git grep
    private const int GrepChunk = 150;
    private static readonly string[] AlwaysExcluded = ["sts2-mod-boilerplate", "sts2-dev-mcp", "decompiled"];

    /// <summary>All tags of the decompiled repo.</summary>
    public static async Task<string[]> ListTagsAsync(Workspace ws, CancellationToken ct)
    {
        ws.AssertDecompiledHasNoRemote();
        if (!Directory.Exists(ws.DecompiledDir)) return [];
        var r = await ProcessRunner.RunAsync("git", ["-C", ws.DecompiledDir, "tag"], null, 30, ct);
        return r.Succeeded ? r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }

    /// <summary>
    /// Mod repos to check: direct children of the workspace with a csproj and a manifest named after it (the id rule),
    /// plus <see cref="PatchWatchConfig.ExtraModRepos"/>, minus the template, this server and excluded names.
    /// </summary>
    public static List<string> DiscoverModRepos(Workspace ws, PatchWatchConfig config)
    {
        var excluded = AlwaysExcluded.Concat(config.ExcludeModRepos).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var repos = Directory.EnumerateDirectories(ws.Root)
            .Where(d => !excluded.Contains(Path.GetFileName(d)))
            .Where(IsModRepo)
            .Concat(config.ExtraModRepos.Where(Directory.Exists).Where(IsModRepo).Select(Path.GetFullPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return repos;

        static bool IsModRepo(string dir) =>
            Directory.GetFiles(dir, "*.csproj").Any(p => File.Exists(Path.Combine(dir, Path.GetFileNameWithoutExtension(p) + ".json")));
    }

    /// <summary>
    /// Analyzes one mod repo. New types for its lists are looked up from the version the mod started on, so raising
    /// <c>min_game_version</c> does not hide one that was skipped; see <see cref="OpenFindings"/> for harmony findings.
    /// </summary>
    public static async Task<ModImpact> AnalyzeModAsync(Workspace ws, string repoPath, ImpactRequest req, CancellationToken ct)
    {
        var repo = ModRepo.Open(repoPath);
        var manifest = repo.ReadManifest();
        var min = manifest.TryGetProperty("min_game_version", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetString() : null;
        var remote = await RemoteAsync(repo.Root, ct);

        var tags = await ListTagsAsync(ws, ct);
        var branch = ReferenceStatusProvider.Normalize(req.Branch
            ?? (req.ToTag is null ? VersionTags.NewestBranch(tags) : VersionTags.BranchOf(req.ToTag)));
        var toTag = req.ToTag ?? VersionTags.NewestTag(tags, branch)
            ?? throw new McpException($"No decompiled tags for branch '{branch}'; run ref_refresh_decompiled first.");
        var fromTag = req.FromTag ?? (min is null ? null : VersionTags.BaselineTag(tags, branch, min));
        foreach (var t in new[] { fromTag, toTag })
            if (t is not null && !tags.Contains(t)) throw new McpException($"Unknown tag '{t}'. Available: {string.Join(", ", tags.Order())}");

        ModImpact Empty(string note) => new(repo.ModId, repo.Root, min, fromTag, toTag, remote?.Slug, [], note);
        if (fromTag is null)
            return Empty(min is null
                ? $"{repo.ModId}.json has no min_game_version; pass fromTag to choose the version the mod was last ported to."
                : $"No decompiled tag at or before min_game_version {min}; pass fromTag.");
        if (VersionTags.Parse(fromTag) > VersionTags.Parse(toTag))
            return Empty($"{repo.ModId} is ported to {VersionTags.VersionOf(fromTag)} and '{branch}' is at {VersionTags.VersionOf(toTag)}; nothing to port.");

        // tag:folder trees, so versions stored in different branch folders compare by content
        var toFolder = await FolderAtAsync(ws, toTag, ct);
        var fromTree = $"{fromTag}:{await FolderAtAsync(ws, fromTag, ct)}";
        var toTree = $"{toTag}:{toFolder}";
        var changes = ContentChanges.ParseNameStatus(await Git(ws, ct, "diff", "--name-status", "--no-renames", fromTree, toTree));
        var lines = ParseNumstat(await Git(ws, ct, "diff", "--numstat", "--no-renames", "-w", fromTree, toTree));
        var index = VanillaTypeIndex.FromPaths((await Git(ws, ct, "ls-tree", "-r", "--name-only", toTree)).Split('\n'));
        foreach (var removed in changes.Where(c => c.Kind == ChangeKind.Removed))
            index.Add(new VanillaType(removed.Assembly, removed.Namespace, removed.TypeName, removed.Path));

        var open = req.FromTag is null;
        var dismissed = open ? OpenFindings.DismissedFor(ws, repo.ModId) : Dismissals.None;
        var listBase = open ? await FirstPortedTagAsync(repo, tags, branch, fromTag, ct) : fromTag;
        var newTypes = (await NewTypesAsync(ws, tags, listBase, toTag, ct))
            .Where(n => !dismissed.Types.Contains($"{n.Type.Namespace}.{n.Type.TypeName}")).ToList();

        var files = ModReferenceScanner.Scan(repo.Root, index);
        var referencedNamespaces = files.SelectMany(f => f.Types).Select(t => t.Namespace).ToHashSet(StringComparer.Ordinal);
        var commandPaths = files.SelectMany(f => f.Types).Select(t => t.Path)
            .Concat(newTypes.Where(n => referencedNamespaces.Contains(n.Type.Namespace)).Select(n => n.Type.Path))
            .Distinct(StringComparer.Ordinal).ToList();
        var commands = await CommandsAsync(ws, toTag, toFolder, commandPaths, ct);

        var modified = changes.Where(c => c.Kind == ChangeKind.Modified).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var diffs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in files.SelectMany(f => f.HarmonyTargets).Select(h => h.Type.Path).Distinct().Where(modified.Contains))
            diffs[path] = await Git(ws, ct, "diff", "-w", fromTree, toTree, "--", path);

        var notes = req.Notes is { Count: > 0 } ? await NotesSinceAsync(ws, fromTag, req.Notes, ct) : [];
        var input = new AnalysisInput(repo.ModId, fromTag, toTag, changes, files, commands, notes, lines,
            p => diffs.GetValueOrDefault(p), req.SiblingThreshold, newTypes);
        var findings = ImpactAnalyzer.Analyze(input);
        // skipped harmony findings are reported once, with the newest version, not again for every branch
        if (open && IsNewest(tags, toTag))
            findings.AddRange(OpenFindings.Carried(ws, repo.ModId, repo.Root, VersionTags.Parse(fromTag)!).Where(c => findings.All(f => f.Id != c.Id)));
        findings.RemoveAll(f => dismissed.Findings.Contains(f.Id));
        return new ModImpact(repo.ModId, repo.Root, min, fromTag, toTag, remote?.Slug, findings.ToArray(),
            findings.Count > 0 ? null
            : fromTag == toTag ? $"{repo.ModId} is ported to {VersionTags.VersionOf(toTag)} and nothing is left open."
            : $"Nothing {repo.ModId} references changed between {fromTag} and {toTag}.");
    }

    private static bool IsNewest(string[] tags, string tag) => !tags.Any(t => VersionTags.Parse(t) > VersionTags.Parse(tag));

    /// <summary>
    /// The tag of the first <c>min_game_version</c> in the manifest's git history: types the game already had then were
    /// the developer's choice to leave out. A mod older than every tag starts at the oldest one; without history the
    /// answer is <paramref name="fromTag"/>.
    /// </summary>
    private static async Task<string> FirstPortedTagAsync(ModRepo repo, string[] tags, string branch, string fromTag, CancellationToken ct)
    {
        var log = await ProcessRunner.RunAsync("git", ["-C", repo.Root, "log", "--reverse", "--format=", "-p", "-G", "min_game_version",
            "--", repo.ModId + ".json"], null, 60, ct);
        var first = Regex.Match(log.Succeeded ? log.StdOut : "", "^\\+\\s*\"min_game_version\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Multiline);
        if (!first.Success) return fromTag;
        var tag = VersionTags.BaselineTag(tags, branch, first.Groups[1].Value)
            ?? tags.Where(t => VersionTags.Parse(t) is not null).OrderBy(VersionTags.Parse).First();
        return VersionTags.Parse(tag) < VersionTags.Parse(fromTag) ? tag : fromTag;
    }

    /// <summary>Types at <paramref name="toTag"/> that <paramref name="baseTag"/> lacks, each with the first decompiled version that had it.</summary>
    private static async Task<List<NewType>> NewTypesAsync(Workspace ws, string[] tags, string baseTag, string toTag, CancellationToken ct)
    {
        var known = await PathsAtAsync(ws, baseTag, ct);
        var target = await PathsAtAsync(ws, toTag, ct);
        var result = new List<NewType>();
        var between = tags.Where(t => VersionTags.Parse(t) > VersionTags.Parse(baseTag) && VersionTags.Parse(t) < VersionTags.Parse(toTag))
            .OrderBy(VersionTags.Parse).DistinctBy(VersionTags.VersionOf);
        foreach (var tag in between.Append(toTag))
            foreach (var path in (tag == toTag ? target : await PathsAtAsync(ws, tag, ct)).Where(p => target.Contains(p) && known.Add(p)))
                if (ContentChanges.TypeFromPath(path) is { } type) result.Add(new NewType(type, VersionTags.VersionOf(tag)));
        return result;
    }

    private static async Task<HashSet<string>> PathsAtAsync(Workspace ws, string tag, CancellationToken ct) =>
        (await Git(ws, ct, "ls-tree", "-r", "--name-only", $"{tag}:{await FolderAtAsync(ws, tag, ct)}"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The folder that holds a tag's code. Usually the tag's branch name, but a tag renamed after the fact keeps the
    /// folder it was committed with, so the folder is the one whose release_info.json carries the tag's version.
    /// </summary>
    private static async Task<string> FolderAtAsync(Workspace ws, string tag, CancellationToken ct)
    {
        var branch = VersionTags.BranchOf(tag);
        var folders = (await Git(ws, ct, "ls-tree", "-d", "--name-only", tag)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var folder in folders.OrderByDescending(f => f.Equals(branch, StringComparison.OrdinalIgnoreCase)))
        {
            var info = await ProcessRunner.RunAsync("git", ["-C", ws.DecompiledDir, "show", $"{tag}:{folder}/release_info.json"], null, 30, ct);
            if (!info.Succeeded) continue;
            using var doc = JsonDocument.Parse(info.StdOut.TrimStart('\uFEFF'));
            if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String &&
                VersionTags.Parse(v.GetString()!) is { } version && version == VersionTags.Parse(tag)) return folder;
        }
        throw new McpException($"Tag '{tag}' has no folder with that game version; run ref_refresh_decompiled with force=true for its branch.");
    }

    /// <summary>
    /// Analyzes every known mod repo against the newest tag of each branch. A branch with no tag becomes a warning, a
    /// failing repo a note. A branch at the same version as an earlier one is skipped, since its findings would repeat.
    /// </summary>
    public static async Task<PatchReport> BuildReportAsync(Workspace ws, PatchWatchConfig config, IReadOnlyList<PatchNote> notes,
        IEnumerable<string> warnings, IReadOnlyList<string> branches, CancellationToken ct)
    {
        var tags = await ListTagsAsync(ws, ct);
        var problems = warnings.ToList();
        problems.AddRange(branches.Where(b => VersionTags.NewestTag(tags, b) is null).Select(b => $"branch '{b}' has no decompiled version yet"));
        var targets = branches.Select(b => VersionTags.NewestTag(tags, b)).OfType<string>().DistinctBy(VersionTags.VersionOf).ToList();
        var mods = new List<ModImpact>();
        foreach (var toTag in targets)
        foreach (var repo in DiscoverModRepos(ws, config))
        {
            try
            {
                var impact = await AnalyzeModAsync(ws, repo, new ImpactRequest(ToTag: toTag, Notes: notes, SiblingThreshold: config.SiblingThreshold), ct);
                if (IsNewest(tags, toTag)) OpenFindings.Remember(ws, impact);
                mods.Add(impact);
            }
            catch (Exception ex) when (ex is McpException or IOException or JsonException or InvalidOperationException)
            {
                mods.Add(new ModImpact(Path.GetFileName(repo), repo, null, null, toTag, null, [], "analysis failed: " + ex.Message));
            }
        }
        return new PatchReport(DateTimeOffset.Now, targets.Select(VersionTags.BranchOf).ToArray(), problems.ToArray(),
            notes.Select(n => new PatchNoteSummary(n.Title, n.Url, n.Date)).ToArray(), mods.ToArray());
    }

    /// <summary>
    /// Notes published since the baseline tag was made (with a three day margin, since a tag is created when the
    /// version is decompiled, which can trail the release). Older notes describe changes the mod already went through.
    /// </summary>
    public static async Task<IReadOnlyList<PatchNote>> NotesSinceAsync(Workspace ws, string fromTag, IReadOnlyList<PatchNote> notes, CancellationToken ct)
    {
        var date = await Git(ws, ct, "log", "-1", "--format=%cI", fromTag);
        return DateTimeOffset.TryParse(date.Trim(), out var since) ? notes.Where(n => n.Date >= since.AddDays(-3)).ToList() : notes;
    }

    private static async Task<GitHubRepo?> RemoteAsync(string repoRoot, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("git", ["-C", repoRoot, "remote", "get-url", "origin"], null, 30, ct);
        return r.Succeeded ? IssueComposer.ParseRemote(r.StdOut) : null;
    }

    private static async Task<Dictionary<string, IReadOnlySet<string>>> CommandsAsync(Workspace ws, string tag, string folder, List<string> paths, CancellationToken ct)
    {
        var all = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        for (var i = 0; i < paths.Count; i += GrepChunk)
        {
            var args = new List<string> { "-C", ws.DecompiledDir, "grep", "-o", "-E", CommandCalls.GrepPattern, tag, "--" };
            args.AddRange(paths.Skip(i).Take(GrepChunk).Select(p => $"{folder}/{p}"));
            var r = await ProcessRunner.RunAsync("git", args, null, 120, ct);
            // exit 1 is "no match", not a failure
            if (r.ExitCode > 1 || r.TimedOut) throw new McpException($"git grep failed: {r.StdErr.Trim()}");
            foreach (var (k, v) in CommandCalls.ParseGitGrep(r.StdOut, $"{tag}:{folder}/")) all[k] = v;
        }
        return all;
    }

    private static Dictionary<string, LineDelta> ParseNumstat(string output)
    {
        var result = new Dictionary<string, LineDelta>(StringComparer.Ordinal);
        foreach (var line in output.Replace("\r", "").Split('\n'))
        {
            var parts = line.Split('\t');
            if (parts.Length == 3 && int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var d)) result[parts[2]] = new LineDelta(a, d);
        }
        return result;
    }

    private static async Task<string> Git(Workspace ws, CancellationToken ct, params string[] args)
    {
        var r = await ProcessRunner.RunAsync("git", ["-C", ws.DecompiledDir, "-c", "core.quotepath=off", .. args], null, 300, ct);
        if (!r.Succeeded) throw new McpException($"git {args[0]} failed: {r.StdErr.Trim()}");
        return r.StdOut;
    }
}
