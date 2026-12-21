using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sts2DevMcp.Tools;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>One installed branch as a watch run left it. <c>Refreshed</c> means this run decompiled a new version.</summary>
public sealed record BranchWatchState(string Branch, string ReferenceStatus, string? InstalledVersion, string? DecompiledVersion, bool Refreshed);

/// <summary>Outcome of one watch run, written to <c>state.json</c> and returned by <c>patch_watch_status</c>.</summary>
public sealed record WatchRunState(
    DateTimeOffset CheckedAt,
    BranchWatchState[] Branches,
    int ModsWithFindings,
    string[] IssuesFiled,
    string[] Warnings,
    string? Skipped);

/// <summary>
/// One patch watch pass: for every installed branch (the Steam install and fetched copies), re-decompile when the
/// install is newer than its reference (when enabled); then read
/// patch notes, analyze every known mod repo, write the report the alert hook reads, and file issues when
/// <see cref="PatchWatchConfig.AutoFileIssues"/> is on. Only one server process runs a pass at a time (exclusive lock
/// file); the others skip theirs, since every open Claude Code session starts its own server.
/// </summary>
public static class PatchWatchRunner
{
    private static readonly HttpClient Http = CreateHttp();

    /// <summary>
    /// True when the install has a newer version than its reference, or has no reference. An older install (Steam
    /// switched branches, a rollback) is not a patch, and decompiling it would put old code over new.
    /// </summary>
    public static bool ShouldRefresh(ReferenceStatus status) => status.Sts2Path is not null && status.Status switch
    {
        "missing" => true,
        "stale" => VersionTags.Parse(status.InstalledVersion ?? "") > VersionTags.Parse(status.DecompiledVersion ?? ""),
        _ => false,
    };

    /// <summary>Runs one pass. Never throws for expected failures; they land in <see cref="WatchRunState.Warnings"/>.</summary>
    public static async Task<WatchRunState> RunOnceAsync(Workspace ws, PatchWatchConfig config, ILogger? log, CancellationToken ct)
    {
        Directory.CreateDirectory(PatchWatchPaths.Dir(ws));
        FileStream? lockFile;
        try { lockFile = new FileStream(PatchWatchPaths.LockPath(ws), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException)
        {
            return new WatchRunState(DateTimeOffset.Now, [], 0, [], [], "another sts2-dev-mcp process is running a check");
        }

        await using (lockFile)
        {
            var warnings = new List<string>();
            var installs = GamePaths.DetectBranches(ws);
            if (installs.Count == 0) warnings.Add("no game install found, so new patches cannot be detected");
            var branches = new List<BranchWatchState>();
            foreach (var branch in installs.Select(i => i.Branch))
            {
                var status = ReferenceStatusProvider.Compute(ws, installs, branch);
                var refreshed = false;
                if (ShouldRefresh(status) && config.AutoRefreshDecompiled)
                {
                    log?.LogInformation("patch watch: {Branch} {Installed} is newer than the reference; decompiling", branch, status.InstalledVersion);
                    var refresh = await RefTools.RefreshDecompiled(ws, false, branch, ct);
                    refreshed = refresh.Succeeded;
                    if (!refresh.Succeeded) warnings.Add($"re-decompile of '{branch}' failed: " + Tail(refresh.Output));
                    status = refresh.ReferenceStatus;
                }
                else if (ShouldRefresh(status))
                    warnings.Add($"'{branch}' {status.InstalledVersion} is newer than the reference; autoRefreshDecompiled is off, run ref_refresh_decompiled branch='{branch}'");
                else if (status.Status == "stale")
                    warnings.Add($"'{branch}' {status.InstalledVersion} differs from the reference {status.DecompiledVersion} but is not newer, so it was not decompiled; ref_refresh_decompiled branch='{branch}' force=true does it");
                branches.Add(new BranchWatchState(branch, status.Status, status.InstalledVersion, status.DecompiledVersion, refreshed));
            }

            IReadOnlyList<PatchNote> notes = [];
            if (config.PatchNotes)
            {
                try { notes = await SteamNews.FetchAsync(Http, GamePaths.SteamAppId, 20, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    warnings.Add("patch notes unavailable: " + ex.Message);
                }
            }

            var report = await PatchImpactService.BuildReportAsync(ws, config, notes, warnings, branches.Select(b => b.Branch).ToList(), ct);
            WriteReport(ws, report);

            var filed = new List<string>();
            if (config.AutoFileIssues)
            {
                foreach (var mod in report.Mods.Where(m => config.Relevant(m).Length > 0 && m.GitHubRepo is not null))
                {
                    try
                    {
                        var outcomes = await IssueFiler.FileAsync(ws, mod, config.Relevant(mod), config.IssueLabel, create: true, ct);
                        filed.AddRange(outcomes.Where(o => o.Status == "created").Select(o => o.Url!));
                        warnings.AddRange(outcomes.Where(o => o.Status.StartsWith("failed")).Select(o => $"{mod.ModId}: {o.Status}"));
                    }
                    catch (ModelContextProtocol.McpException ex) { warnings.Add($"{mod.ModId}: {ex.Message}"); }
                }
            }

            var state = new WatchRunState(DateTimeOffset.Now, branches.ToArray(),
                report.Mods.Where(m => config.Relevant(m).Length > 0).DistinctBy(m => m.RepoPath).Count(), filed.ToArray(),
                report.Warnings.Concat(warnings).Distinct().ToArray(), null);
            PatchWatchPaths.WriteAtomic(PatchWatchPaths.StatePath(ws), JsonSerializer.Serialize(state, PatchWatchPaths.Json));
            return state;
        }
    }

    /// <summary>The last pass's state, or null before the first pass.</summary>
    public static WatchRunState? ReadState(Workspace ws) => ReadJson<WatchRunState>(PatchWatchPaths.StatePath(ws));

    /// <summary>The newest report, or null before the first pass.</summary>
    public static PatchReport? ReadReport(Workspace ws) => ReadJson<PatchReport>(PatchWatchPaths.ReportPath(ws));

    /// <summary>Replaces the report the alert hook reads.</summary>
    public static void WriteReport(Workspace ws, PatchReport report) =>
        PatchWatchPaths.WriteAtomic(PatchWatchPaths.ReportPath(ws), JsonSerializer.Serialize(report, PatchWatchPaths.Json));

    private static T? ReadJson<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), PatchWatchPaths.Json); }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    private static string Tail(string s) => s.Length <= 400 ? s : "..." + s[^400..];

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("sts2-dev-mcp");
        return http;
    }
}

/// <summary>
/// Runs <see cref="PatchWatchRunner"/> in the background of every server process: once shortly after startup, then
/// every <see cref="PatchWatchConfig.IntervalMinutes"/>. Set <c>STS2_PATCH_WATCH=0</c> or <c>enabled: false</c> in the
/// config to turn it off. The startup delay keeps the decompile off the handshake path.
/// </summary>
public sealed class PatchWatcher(Workspace ws, ILogger<PatchWatcher> log) : BackgroundService
{
    /// <summary>Environment switch; "0" disables the watcher in this process.</summary>
    public const string EnvSwitch = "STS2_PATCH_WATCH";

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Environment.GetEnvironmentVariable(EnvSwitch) == "0") return;
        try { await Task.Delay(StartupDelay, stoppingToken); } catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var config = PatchWatchConfig.Load(ws, out var problem);
            if (problem is not null) log.LogWarning("patch watch: {Problem}", problem);
            if (!config.Enabled) return;
            try
            {
                var state = await PatchWatchRunner.RunOnceAsync(ws, config, log, stoppingToken);
                log.LogInformation("patch watch: {Branches}; {Mods} mod(s) with findings{Skipped}",
                    string.Join(", ", state.Branches.Select(b => $"{b.Branch} {b.InstalledVersion}")), state.ModsWithFindings,
                    state.Skipped is null ? "" : $" ({state.Skipped})");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                // a background failure must never take the server down
                log.LogError(ex, "patch watch pass failed");
            }
            try { await Task.Delay(TimeSpan.FromMinutes(Math.Max(5, config.IntervalMinutes)), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
