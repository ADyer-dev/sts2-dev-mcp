using System.Text.Json;
using ModelContextProtocol;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// Options for one mod's impact analysis. Tags default to the tag of the mod's <c>min_game_version</c> (the version it
/// was last ported to) and the newest decompiled tag of <c>Branch</c>. <c>Notes</c> may hold every recent announcement;
/// only those published since the baseline tag are matched.
/// </summary>
public sealed record ImpactRequest(
    string Branch = ReferenceStatusProvider.MainBranch,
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

    /// <summary>Analyzes one mod repo. A mod already on the newest tag gets an empty finding list and a note.</summary>
    public static async Task<ModImpact> AnalyzeModAsync(Workspace ws, string repoPath, ImpactRequest req, CancellationToken ct)
    {
        var repo = ModRepo.Open(repoPath);
        var manifest = repo.ReadManifest();
        var min = manifest.TryGetProperty("min_game_version", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetString() : null;
        var remote = await RemoteAsync(repo.Root, ct);

        var branch = ReferenceStatusProvider.Normalize(req.Branch);
        var tags = await ListTagsAsync(ws, ct);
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
        if (VersionTags.Parse(fromTag) >= VersionTags.Parse(toTag))
            return Empty($"{repo.ModId} targets {VersionTags.VersionOf(fromTag)}, the newest decompiled version of '{branch}'; nothing to port.");

        var scope = branch + "/";
        var changes = ContentChanges.ParseNameStatus(await Git(ws, ct, "diff", "--name-status", "-M", fromTag, toTag, "--", scope), branch);
        var lines = ParseNumstat(await Git(ws, ct, "diff", "--numstat", "-w", fromTag, toTag, "--", scope));
        var index = VanillaTypeIndex.FromPaths((await Git(ws, ct, "ls-tree", "-r", "--name-only", toTag, "--", scope)).Split('\n'), branch);
        foreach (var removed in changes.Where(c => c.Kind == ChangeKind.Removed))
            index.Add(new VanillaType(removed.Assembly, removed.Namespace, removed.TypeName, removed.Path));

        var files = ModReferenceScanner.Scan(repo.Root, index);
        var referencedNamespaces = files.SelectMany(f => f.Types).Select(t => t.Namespace).ToHashSet(StringComparer.Ordinal);
        var commandPaths = files.SelectMany(f => f.Types).Select(t => t.Path)
            .Concat(changes.Where(c => c.Kind == ChangeKind.Added && referencedNamespaces.Contains(c.Namespace)).Select(c => c.Path))
            .Distinct(StringComparer.Ordinal).ToList();
        var commands = await CommandsAsync(ws, toTag, commandPaths, ct);

        var modified = changes.Where(c => c.Kind == ChangeKind.Modified).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var diffs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in files.SelectMany(f => f.HarmonyTargets).Select(h => h.Type.Path).Distinct().Where(modified.Contains))
            diffs[path] = await Git(ws, ct, "diff", "-w", fromTag, toTag, "--", path);

        var notes = req.Notes is { Count: > 0 } ? await NotesSinceAsync(ws, fromTag, req.Notes, ct) : [];
        var input = new AnalysisInput(repo.ModId, fromTag, toTag, changes, files, commands, notes, lines,
            p => diffs.GetValueOrDefault(p), req.SiblingThreshold);
        var findings = ImpactAnalyzer.Analyze(input);
        return new ModImpact(repo.ModId, repo.Root, min, fromTag, toTag, remote?.Slug, findings.ToArray(),
            findings.Count == 0 ? $"Nothing {repo.ModId} references changed between {fromTag} and {toTag}." : null);
    }

    /// <summary>Analyzes every known mod repo against the newest tag of <paramref name="branch"/>; a failing repo becomes a note, not an exception.</summary>
    public static async Task<PatchReport> BuildReportAsync(Workspace ws, PatchWatchConfig config, IReadOnlyList<PatchNote> notes,
        IEnumerable<string> warnings, string branch, string? installedVersion, CancellationToken ct)
    {
        var tags = await ListTagsAsync(ws, ct);
        var toTag = VersionTags.NewestTag(tags, branch) ?? "";
        var mods = new List<ModImpact>();
        foreach (var repo in DiscoverModRepos(ws, config))
        {
            try
            {
                mods.Add(await AnalyzeModAsync(ws, repo, new ImpactRequest(branch, Notes: notes, SiblingThreshold: config.SiblingThreshold), ct));
            }
            catch (Exception ex) when (ex is McpException or IOException or JsonException or InvalidOperationException)
            {
                mods.Add(new ModImpact(Path.GetFileName(repo), repo, null, null, toTag, null, [], "analysis failed: " + ex.Message));
            }
        }
        return new PatchReport(DateTimeOffset.Now, branch, toTag, installedVersion, warnings.ToArray(),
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

    private static async Task<Dictionary<string, IReadOnlySet<string>>> CommandsAsync(Workspace ws, string tag, List<string> paths, CancellationToken ct)
    {
        var all = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        for (var i = 0; i < paths.Count; i += GrepChunk)
        {
            var args = new List<string> { "-C", ws.DecompiledDir, "grep", "-o", "-E", CommandCalls.GrepPattern, tag, "--" };
            args.AddRange(paths.Skip(i).Take(GrepChunk));
            var r = await ProcessRunner.RunAsync("git", args, null, 120, ct);
            // exit 1 is "no match", not a failure
            if (r.ExitCode > 1 || r.TimedOut) throw new McpException($"git grep failed: {r.StdErr.Trim()}");
            foreach (var (k, v) in CommandCalls.ParseGitGrep(r.StdOut, tag)) all[k] = v;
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
