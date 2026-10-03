using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services;

/// <summary>
/// Which build this server process runs and how it relates to the newest release. <c>Relation</c> is one of
/// <c>local</c>, <c>unknown</c>, <c>up-to-date</c>, <c>behind</c>, <c>ahead</c> or <c>differs</c>. <c>Stale</c> is true
/// only for <c>behind</c>: the latest release contains this build's commit plus newer ones, so tools merged since the
/// session started are missing until Claude Code is restarted.
/// </summary>
public sealed record ServerBuildInfo(string RunningBuild, string? LatestBuild, bool Stale, string Relation, string Detail);

/// <summary>The build.json stamp the release workflow writes next to the dll: release tag and full commit sha.</summary>
public sealed record BuildStamp(string Tag, string? Sha);

/// <summary>
/// Detects a stale server build. The launcher picks a build once per session start and an mcp client cannot swap a
/// running stdio server, so the smallest reliable fix is to say so out loud: env_check_prerequisites reports it and
/// names the remedy (restart Claude Code). A tag mismatch alone is not staleness: a re-run of an older commit's
/// workflow can make that older build the latest release, so commit order decides, through github's compare api.
/// Never throws; an unreachable github just yields an unknown latest build.
/// </summary>
public static partial class ServerBuild
{
    /// <summary>Default owner/repo the releases come from; <c>STS2_DEV_MCP_REPO</c> overrides it, as in the launcher.</summary>
    public const string DefaultRepo = "ADyer-dev/sts2-dev-mcp";

    // owner/repo only; the value is spliced into an api path, so anything else is rejected
    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoPattern();

    // full or short hex sha, as the workflow stamps it
    [GeneratedRegex(@"^[0-9a-fA-F]{7,40}$")]
    private static partial Regex ShaPattern();

    /// <summary>
    /// Reads build.json from <paramref name="directory"/> (default: the running dll's folder). A missing file means a
    /// <c>dist/local</c> or <c>bin/</c> build and yields tag <c>local</c>; an unreadable or malformed one yields <c>unknown</c>.
    /// </summary>
    public static BuildStamp ReadStamp(string? directory = null)
    {
        try
        {
            var stamp = Path.Combine(directory ?? AppContext.BaseDirectory, "build.json");
            if (!File.Exists(stamp)) return new BuildStamp("local", null);
            using var doc = JsonDocument.Parse(File.ReadAllText(stamp));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new BuildStamp("unknown", null);
            var tag = root.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var sha = root.TryGetProperty("sha", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            return new BuildStamp(string.IsNullOrWhiteSpace(tag) ? "unknown" : tag, sha is not null && ShaPattern().IsMatch(sha) ? sha : null);
        }
        catch { return new BuildStamp("unknown", null); }
    }

    /// <summary>The running build's tag: <c>local</c> without a stamp, <c>unknown</c> when the stamp is unreadable.</summary>
    public static string RunningTag(string? directory = null) => ReadStamp(directory).Tag;

    /// <summary>
    /// Pure comparison, split out so tests need neither github nor a build folder. <paramref name="compareStatus"/> is
    /// github's compare status for running...latest (<c>ahead</c> means latest has newer commits, <c>behind</c> means
    /// the running build is newer, <c>identical</c>, <c>diverged</c>), or null when it could not be fetched.
    /// </summary>
    public static ServerBuildInfo Compare(string running, string? latest, string? compareStatus = null)
    {
        if (running is "local" or "unknown")
            return new ServerBuildInfo(running, latest, false, running, $"running a {running} build; release staleness is not tracked for it");
        if (string.IsNullOrWhiteSpace(latest))
            return new ServerBuildInfo(running, null, false, "unknown", "latest release could not be determined (github unreachable or gh not signed in)");
        latest = latest.Trim();
        if (latest == running)
            return new ServerBuildInfo(running, latest, false, "up-to-date", "up to date");
        return compareStatus?.Trim() switch
        {
            "ahead" => new ServerBuildInfo(running, latest, true, "behind",
                $"newer build {latest} is released; this session runs {running}. restart Claude Code to load it, tools merged since session start are missing until then"),
            "behind" => new ServerBuildInfo(running, latest, false, "ahead",
                $"this session runs {running}, which is newer than the latest release {latest}; do not restart to update"),
            "identical" => new ServerBuildInfo(running, latest, false, "up-to-date",
                $"latest release {latest} is the same commit as {running}"),
            _ => new ServerBuildInfo(running, latest, false, "differs",
                $"this session runs {running}, which differs from the latest release {latest}; commit order could not be determined, so no restart is advised"),
        };
    }

    /// <summary>
    /// Asks github for the newest release tag (short timeout) and, when it differs from the running build, for the
    /// commit order between the two, then compares.
    /// </summary>
    public static async Task<ServerBuildInfo> CheckAsync(CancellationToken ct)
    {
        var stamp = ReadStamp();
        if (stamp.Tag is "local" or "unknown") return Compare(stamp.Tag, null);
        var repo = Environment.GetEnvironmentVariable("STS2_DEV_MCP_REPO") is { Length: > 0 } r ? r : DefaultRepo;
        if (!RepoPattern().IsMatch(repo))
            return new ServerBuildInfo(stamp.Tag, null, false, "unknown", $"STS2_DEV_MCP_REPO '{repo}' is not owner/repo; release check skipped");

        var view = await ProcessRunner.RunAsync("gh", ["release", "view", "--repo", repo, "--json", "tagName", "-q", ".tagName"], null, 10, ct);
        var latest = view.Succeeded ? view.StdOut.Trim() : null;
        if (string.IsNullOrWhiteSpace(latest) || latest == stamp.Tag || stamp.Sha is null) return Compare(stamp.Tag, latest);

        // the running sha, not its tag: the workflow prunes old release tags, but the commit stays reachable
        var cmp = await ProcessRunner.RunAsync("gh",
            ["api", $"repos/{repo}/compare/{stamp.Sha}...{Uri.EscapeDataString(latest)}", "--jq", ".status"], null, 10, ct);
        return Compare(stamp.Tag, latest, cmp.Succeeded ? cmp.StdOut : null);
    }
}
