using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sts2DevMcp.Tools;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>Outcome of one watch run, written to <c>state.json</c> and returned by <c>patch_watch_status</c>.</summary>
public sealed record WatchRunState(
    DateTimeOffset CheckedAt,
    string ReferenceStatus,
    string? InstalledVersion,
    bool Refreshed,
    int ModsWithFindings,
    string[] IssuesFiled,
    string[] Warnings,
    string? Skipped);

/// <summary>
/// One patch watch pass: re-decompile when the installed live game is newer than the reference (when enabled), read
/// patch notes, analyze every known mod repo, write the report the alert hook reads, and file issues when
/// <see cref="PatchWatchConfig.AutoFileIssues"/> is on. Only one server process runs a pass at a time (exclusive lock
/// file); the others skip theirs, since every open Claude Code session starts its own server.
/// </summary>
public static class PatchWatchRunner
{
    private static readonly HttpClient Http = CreateHttp();

    /// <summary>Runs one pass. Never throws for expected failures; they land in <see cref="WatchRunState.Warnings"/>.</summary>
    public static async Task<WatchRunState> RunOnceAsync(Workspace ws, PatchWatchConfig config, ILogger? log, CancellationToken ct)
    {
        Directory.CreateDirectory(PatchWatchPaths.Dir(ws));
        FileStream? lockFile;
        try { lockFile = new FileStream(PatchWatchPaths.LockPath(ws), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException)
        {
            return new WatchRunState(DateTimeOffset.Now, "unknown", null, false, 0, [], [], "another sts2-dev-mcp process is running a check");
        }

        await using (lockFile)
        {
            var warnings = new List<string>();
            var branch = ReferenceStatusProvider.MainBranch;
            var status = ReferenceStatusProvider.Compute(ws, GamePaths.DetectBranches(ws), branch);
            var refreshed = false;
            if (status.Status is "stale" or "missing" && status.Sts2Path is not null)
            {
                if (config.AutoRefreshDecompiled)
                {
                    log?.LogInformation("patch watch: installed {Installed} is newer than the reference; decompiling", status.InstalledVersion);
                    var refresh = await RefTools.RefreshDecompiled(ws, false, branch, ct);
                    refreshed = refresh.Succeeded;
                    if (!refresh.Succeeded) warnings.Add("re-decompile failed: " + Tail(refresh.Output));
                    status = refresh.ReferenceStatus;
                }
                else warnings.Add($"installed {status.InstalledVersion} is newer than the reference; autoRefreshDecompiled is off, run ref_refresh_decompiled");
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

            var report = await PatchImpactService.BuildReportAsync(ws, config, notes, warnings, branch, status.InstalledVersion, ct);
            PatchWatchPaths.WriteAtomic(PatchWatchPaths.ReportPath(ws), JsonSerializer.Serialize(report, PatchWatchPaths.Json));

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

            var state = new WatchRunState(DateTimeOffset.Now, status.Status, status.InstalledVersion, refreshed,
                report.Mods.Count(m => config.Relevant(m).Length > 0), filed.ToArray(), warnings.ToArray(), null);
            PatchWatchPaths.WriteAtomic(PatchWatchPaths.StatePath(ws), JsonSerializer.Serialize(state, PatchWatchPaths.Json));
            return state;
        }
    }

    /// <summary>The last pass's state, or null before the first pass.</summary>
    public static WatchRunState? ReadState(Workspace ws) => ReadJson<WatchRunState>(PatchWatchPaths.StatePath(ws));

    /// <summary>The newest report, or null before the first pass.</summary>
    public static PatchReport? ReadReport(Workspace ws) => ReadJson<PatchReport>(PatchWatchPaths.ReportPath(ws));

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
                log.LogInformation("patch watch: {Status}, {Mods} mod(s) with findings{Skipped}", state.ReferenceStatus, state.ModsWithFindings,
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
