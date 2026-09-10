using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services;

/// <summary>
/// Whether the decompiled reference matches the installed game. Attached to every env and ref result so an agent
/// never reasons from an outdated signature without knowing it.
/// </summary>
public sealed record ReferenceStatus(
    string Status,
    string Branch,
    string? InstalledVersion,
    string? InstalledCommit,
    string? DecompiledVersion,
    string? DecompiledCommit,
    string? Tag,
    string Detail);

public static class ReferenceStatusProvider
{
    /// <summary>
    /// Folder name the decompile script uses for a branch: Steam's default branch reports its own version as the
    /// branch name and is stored as <c>main</c>; anything else is a beta branch, sanitized to a folder name.
    /// </summary>
    public static string BranchFolder(ReleaseInfo? info)
    {
        if (info is null || string.IsNullOrEmpty(info.Branch) || info.Branch == info.Version) return "main";
        return Regex.Replace(info.Branch, "[^A-Za-z0-9_.-]", "_");
    }

    /// <summary>Tag the decompile script creates for a version: <c>&lt;branch&gt;-&lt;version&gt;</c>.</summary>
    public static string TagFor(string branch, string version) => $"{branch}-{version}";

    public static ReferenceStatus Compute(Workspace ws, GamePathInfo paths, string? branchOverride = null)
    {
        var live = paths.GameFound ? GamePaths.ReadReleaseInfo(paths.Sts2Path) : null;
        var branch = branchOverride ?? BranchFolder(live);
        var branchDir = Path.Combine(ws.DecompiledDir, branch);
        var decompiled = GamePaths.ReadReleaseInfo(branchDir);
        var tag = decompiled?.Version is { } v ? TagFor(branch, v) : null;

        if (!Directory.Exists(branchDir) || decompiled is null)
            return new ReferenceStatus("missing", branch, live?.Version, live?.Commit, null, null, null,
                $"No decompiled reference for branch '{branch}' at {branchDir}. Run ref_refresh_decompiled.");
        if (live is null)
            return new ReferenceStatus("game-not-found", branch, null, null, decompiled.Version, decompiled.Commit, tag,
                "Installed game not found, so the reference cannot be checked against it.");
        if (live.Version == decompiled.Version && live.Commit == decompiled.Commit)
            return new ReferenceStatus("current", branch, live.Version, live.Commit, decompiled.Version, decompiled.Commit, tag,
                "Decompiled reference matches the installed game.");
        return new ReferenceStatus("stale", branch, live.Version, live.Commit, decompiled.Version, decompiled.Commit, tag,
            $"Installed game is {live.Version} ({live.Commit}) but the reference is {decompiled.Version} ({decompiled.Commit}). Run ref_refresh_decompiled; signatures below may have changed.");
    }
}
