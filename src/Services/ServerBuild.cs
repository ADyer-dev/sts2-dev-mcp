using System.Text.Json;

namespace Sts2DevMcp.Services;

/// <summary>
/// Which build this server process runs and whether a newer release exists. <c>Stale</c> is true when a newer
/// release is out, so tools merged since the session started are missing until Claude Code is restarted.
/// </summary>
public sealed record ServerBuildInfo(string RunningBuild, string? LatestBuild, bool Stale, string Detail);

/// <summary>
/// Detects a stale server build. The launcher picks a build once per session start and an mcp client cannot swap a
/// running stdio server, so the smallest reliable fix is to say so out loud: env_check_prerequisites reports it and
/// names the remedy (restart Claude Code). Never throws; an unreachable github just yields an unknown latest build.
/// </summary>
public static class ServerBuild
{
    /// <summary>Reads the running build's tag from the build.json the release workflow stamps next to the dll.</summary>
    public static string RunningTag()
    {
        try
        {
            var stamp = Path.Combine(AppContext.BaseDirectory, "build.json");
            if (!File.Exists(stamp)) return "local"; // dist/local publish from a checkout has no stamp
            using var doc = JsonDocument.Parse(File.ReadAllText(stamp));
            return doc.RootElement.TryGetProperty("tag", out var t) && t.GetString() is { Length: > 0 } tag ? tag : "unknown";
        }
        catch { return "unknown"; }
    }

    /// <summary>Pure comparison, split out so tests need neither github nor a build folder.</summary>
    public static ServerBuildInfo Compare(string running, string? latest)
    {
        if (running is "local" or "unknown")
            return new ServerBuildInfo(running, latest, false, $"running a {running} build; release staleness is not tracked for it");
        if (string.IsNullOrWhiteSpace(latest))
            return new ServerBuildInfo(running, null, false, "latest release could not be determined (github unreachable or gh not signed in)");
        if (latest == running)
            return new ServerBuildInfo(running, latest, false, "up to date");
        return new ServerBuildInfo(running, latest, true,
            $"newer build {latest} is released; this session runs {running}. restart Claude Code to load it, tools merged since session start are missing until then");
    }

    /// <summary>Asks github for the newest release tag (short timeout) and compares it to the running build.</summary>
    public static async Task<ServerBuildInfo> CheckAsync(CancellationToken ct)
    {
        var running = RunningTag();
        if (running is "local" or "unknown") return Compare(running, null);
        var repo = Environment.GetEnvironmentVariable("STS2_DEV_MCP_REPO") is { Length: > 0 } r ? r : "ADyer-dev/sts2-dev-mcp";
        var result = await ProcessRunner.RunAsync("gh", ["release", "view", "--repo", repo, "--json", "tagName", "-q", ".tagName"], null, 10, ct);
        var latest = result.Succeeded ? result.StdOut.Trim() : null;
        return Compare(running, latest);
    }
}
