using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;
using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tools;

/// <summary>Whether a mod's findings can become GitHub issues, and how.</summary>
public sealed record IssueFilingInfo(bool Available, string? Repo, string Hint);

public sealed record PatchImpactResult(ModImpact Impact, IssueFilingInfo IssueFiling, ReferenceStatus ReferenceStatus, string Reminder);

/// <summary>One mod's line in the watch status.</summary>
public sealed record ModStatusLine(string ModId, string Branch, string? FromTag, string ToTag, int Findings, string? GitHubRepo, string? Note);

public sealed record PatchWatchStatusResult(string ConfigPath, PatchWatchConfig Config, string? ConfigProblem, WatchRunState? LastRun,
    DateTimeOffset? ReportGeneratedAt, ModStatusLine[] Mods, ReferenceStatus ReferenceStatus);

/// <summary>The mod's dismissals after the call, and what is still open.</summary>
public sealed record DismissResult(string ModId, Dismissals Dismissed, int StillOpen);

public sealed record FileIssuesResult(string ModId, string? Repo, bool Created, IssueOutcome[] Issues, string Next);

/// <summary>
/// Game-update impact on the developer's own mods: which decompiled changes and patch notes touch something a mod
/// references, plus GitHub issues for those findings. The background watcher keeps a report current; these tools read
/// or recompute it.
/// </summary>
[McpServerToolType]
public static class PatchTools
{
    [McpServerTool(Name = "patch_impact"), Description(
        "List what a game update changed that matters to one mod: referenced types removed or changed, harmony targets " +
        "changed, new types in a namespace the mod enumerates (e.g. a new relic when the mod keeps a list of relics), and " +
        "patch notes naming referenced types. Compares the decompiled tag of the mod's min_game_version (the version it " +
        "was last ported to, live or beta) with the newest decompiled version unless branch or tags are given. Without fromTag it also " +
        "returns what earlier ports skipped: new types still missing from the mod's lists, and changed harmony targets whose " +
        "patch file was not touched. Findings stay until handled or dismissed with patch_dismiss. Call it at the start of any " +
        "port to a new game version. When the result says issue filing is available, offer the user patch_file_issues.")]
    public static async Task<PatchImpactResult> PatchImpact(
        Workspace ws,
        [Description("Mod repo folder (holds the .csproj and manifest)")] string repoPath,
        [Description("Older tag, e.g. 'main-v0.113.0'; default is the tag of the manifest's min_game_version")] string? fromTag = null,
        [Description("Newer tag; default is the newest tag of the branch")] string? toTag = null,
        [Description("Read the game's Steam announcements and attach mentions")] bool includePatchNotes = true,
        [Description("Target branch: 'main' is live, 'public-beta' the beta; default is the branch with the newest version")] string? branch = null,
        CancellationToken ct = default)
    {
        ws.AssertDecompiledHasNoRemote();
        var config = PatchWatchConfig.Load(ws, out _);
        IReadOnlyList<PatchNote>? notes = null;
        if (includePatchNotes)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("sts2-dev-mcp");
            try { notes = await SteamNews.FetchAsync(http, GamePaths.SteamAppId, 20, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { notes = []; }
        }

        var impact = await PatchImpactService.AnalyzeModAsync(ws, repoPath, new ImpactRequest(branch, fromTag, toTag, notes, config.SiblingThreshold), ct);

        var relevant = config.Relevant(impact).Length;
        var filing = impact.GitHubRepo is null
            ? new IssueFilingInfo(false, null, "No GitHub origin remote; findings stay local.")
            : relevant == 0
                ? new IssueFilingInfo(false, impact.GitHubRepo, $"No findings at or above {config.MinSeverity}; pass findingIds to file a lower one.")
                : new IssueFilingInfo(true, impact.GitHubRepo,
                    $"Offer to file the {relevant} finding(s) at or above {config.MinSeverity} as issues in {impact.GitHubRepo}: patch_file_issues previews them, confirmCreate=true files them after the user agrees.");
        return new PatchImpactResult(impact, filing, ReferenceStatusProvider.Compute(ws, GamePaths.DetectBranches(ws), impact.Branch), Workspace.CopyrightReminder);
    }

    [McpServerTool(Name = "patch_watch_status"), Description(
        "Show the patch watcher's config, its last run (reference status, re-decompile, issues auto-filed, warnings) and " +
        "the newest report's per-mod finding counts. runNow=true runs a pass immediately (re-decompiles when the game is " +
        "newer than the reference, which takes minutes per branch) instead of waiting for the background interval.")]
    public static async Task<PatchWatchStatusResult> PatchWatchStatus(
        Workspace ws,
        [Description("Run a watch pass now")] bool runNow = false,
        CancellationToken ct = default)
    {
        var config = PatchWatchConfig.Load(ws, out var problem);
        var state = runNow ? await PatchWatchRunner.RunOnceAsync(ws, config, null, ct) : PatchWatchRunner.ReadState(ws);
        var report = PatchWatchRunner.ReadReport(ws);
        var mods = report?.Mods.Select(m => new ModStatusLine(m.ModId, m.Branch, m.FromTag, m.ToTag, m.Findings.Length, m.GitHubRepo, m.Note)).ToArray() ?? [];
        return new PatchWatchStatusResult(PatchWatchPaths.ConfigPath(ws), config, problem, state, report?.GeneratedAt, mods,
            ReferenceStatusProvider.Compute(ws, GamePaths.DetectBranches(ws)));
    }

    [McpServerTool(Name = "patch_dismiss"), Description(
        "Stop reporting patch findings the developer decided need no work: findingIds hides whole findings, types hides new " +
        "game types that do not belong in the mod's lists (e.g. 'WhittlingKnife') while the rest of the finding stays. " +
        "restore=true undoes it. Only call it for what the developer said to dismiss; handled findings close on their own.")]
    public static async Task<DismissResult> PatchDismiss(
        Workspace ws,
        [Description("Mod repo folder")] string repoPath,
        [Description("Finding ids from patch_impact")] string[]? findingIds = null,
        [Description("New type names listed in a finding's newTypes")] string[]? types = null,
        [Description("Report these again instead of dismissing them")] bool restore = false,
        CancellationToken ct = default)
    {
        var ids = findingIds ?? [];
        var names = types ?? [];
        if (ids.Length + names.Length == 0) throw new McpException("Pass findingIds or types.");
        var config = PatchWatchConfig.Load(ws, out _);
        var request = new ImpactRequest(SiblingThreshold: config.SiblingThreshold);
        var impact = await PatchImpactService.AnalyzeModAsync(ws, repoPath, request, ct);
        var current = OpenFindings.DismissedFor(ws, impact.ModId);

        // names resolve against what can be dismissed, or against what was dismissed when restoring
        var fullNames = restore ? current.Types
            : impact.Findings.SelectMany(f => f.NewTypes.Select(n => $"{f.Namespace}.{n.TypeName}")).Distinct().ToArray();
        var knownIds = restore ? current.Findings : impact.Findings.Select(f => f.Id).ToArray();
        var matched = fullNames.Where(n => names.Contains(n) || names.Contains(n[(n.LastIndexOf('.') + 1)..])).ToArray();
        var unknown = ids.Except(knownIds)
            .Concat(names.Where(n => !matched.Any(m => m == n || m.EndsWith("." + n, StringComparison.Ordinal)))).ToArray();
        if (unknown.Length > 0)
            throw new McpException($"Not {(restore ? "dismissed" : "an open finding or new type")} for {impact.ModId}: {string.Join(", ", unknown)}. Nothing was changed.");

        var updated = restore
            ? new Dismissals(current.Findings.Except(ids).ToArray(), current.Types.Except(matched).ToArray())
            : new Dismissals(current.Findings.Union(ids).ToArray(), current.Types.Union(matched).ToArray());
        OpenFindings.SaveDismissed(ws, impact.ModId, updated);

        // refresh this mod in the report, so the alert hook does not repeat a dismissed finding until the next pass
        if (PatchWatchRunner.ReadReport(ws) is { } report)
        {
            var mods = new List<ModImpact>();
            foreach (var m in report.Mods)
                mods.Add(m.ModId == impact.ModId && m.FromTag is not null
                    ? await PatchImpactService.AnalyzeModAsync(ws, m.RepoPath, request with { ToTag = m.ToTag }, ct) : m);
            PatchWatchRunner.WriteReport(ws, report with { Mods = mods.ToArray() });
        }
        var after = await PatchImpactService.AnalyzeModAsync(ws, repoPath, request, ct);
        return new DismissResult(impact.ModId, updated, config.Relevant(after).Length);
    }

    [McpServerTool(Name = "patch_file_issues"), Description(
        "File patch_impact findings as GitHub issues in the mod's own repo, one issue per finding, labelled 'game-patch' " +
        "by default. Without confirmCreate it only previews titles and bodies; nothing leaves the machine. With " +
        "confirmCreate=true it files them through the gh account already logged in, only when that account owns the repo, " +
        "and skips findings already filed. Pass confirmCreate=true only after the user approved the preview.")]
    public static async Task<FileIssuesResult> PatchFileIssues(
        Workspace ws,
        [Description("Mod repo folder")] string repoPath,
        [Description("Finding ids from patch_impact; default is every finding at or above the config's minSeverity (medium)")] string[]? findingIds = null,
        [Description("Create the issues; false previews them")] bool confirmCreate = false,
        [Description("Older tag, as passed to patch_impact")] string? fromTag = null,
        [Description("Newer tag, as passed to patch_impact")] string? toTag = null,
        [Description("Target branch, as passed to patch_impact")] string? branch = null,
        CancellationToken ct = default)
    {
        var config = PatchWatchConfig.Load(ws, out _);
        var impact = await PatchImpactService.AnalyzeModAsync(ws, repoPath, new ImpactRequest(branch, fromTag, toTag, SiblingThreshold: config.SiblingThreshold), ct);
        var selected = findingIds is { Length: > 0 }
            ? impact.Findings.Where(f => findingIds.Contains(f.Id)).ToList()
            : config.Relevant(impact).ToList();
        if (findingIds is { Length: > 0 } && selected.Count != findingIds.Length)
            throw new McpException($"Unknown finding id(s): {string.Join(", ", findingIds.Except(selected.Select(f => f.Id)))}. A finding may have been handled since; re-run patch_impact.");
        if (selected.Count == 0)
            return new FileIssuesResult(impact.ModId, impact.GitHubRepo, false, [], "No findings to file.");

        var outcomes = await IssueFiler.FileAsync(ws, impact, selected, config.IssueLabel, confirmCreate, ct);
        return new FileIssuesResult(impact.ModId, impact.GitHubRepo, confirmCreate, outcomes.ToArray(),
            confirmCreate ? "Done; share the created issue urls with the user." : "Show the user these titles; call again with confirmCreate=true once they approve.");
    }
}
