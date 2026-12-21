using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace Sts2DevMcp.Services;

/// <summary>
/// Whether the decompiled reference for one branch matches the game installed for that branch. Attached to every
/// env and ref result so an agent never reasons from an outdated signature without knowing it.
/// <c>Status</c> is one of <c>current</c>, <c>stale</c>, <c>missing</c> (no decompiled folder for the branch) or
/// <c>game-not-found</c> (no install for the branch, so freshness cannot be checked). <c>Sts2Path</c> is the install
/// the branch was checked against, null when there is none.
/// </summary>
public sealed record ReferenceStatus(
    string Status,
    string Branch,
    string? Sts2Path,
    string? InstalledVersion,
    string? InstalledCommit,
    string? DecompiledVersion,
    string? DecompiledCommit,
    string? Tag,
    string Detail);

public static class ReferenceStatusProvider
{
    /// <summary>The Steam default branch's folder name; also the branch every tool defaults to when it exists.</summary>
    public const string MainBranch = "main";

    private static readonly Regex SafeBranch = new("^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

    /// <summary>
    /// Folder name the decompile script uses for a branch: <c>main</c> for live (Steam's <c>public</c>), the sanitized
    /// branch name for anything else. <paramref name="steamBranch"/> decides when known, because live and beta builds
    /// both report their version tag as the branch in release_info.json.
    /// </summary>
    public static string BranchFolder(ReleaseInfo? info, string? steamBranch = null)
    {
        if (!string.IsNullOrEmpty(steamBranch))
            return steamBranch == "public" ? MainBranch : Regex.Replace(steamBranch, "[^A-Za-z0-9_.-]", "_");
        if (info is null || string.IsNullOrEmpty(info.Branch) || info.Branch == info.Version) return MainBranch;
        return Regex.Replace(info.Branch, "[^A-Za-z0-9_.-]", "_");
    }

    /// <summary>Tag the decompile script creates for a version: <c>&lt;branch&gt;-&lt;version&gt;</c>.</summary>
    public static string TagFor(string branch, string version) => $"{branch}-{version}";

    /// <summary>Branch folders under the decompiled repo that hold a reference (a release_info.json copied by the decompile script).</summary>
    public static List<string> DecompiledBranches(Workspace ws)
    {
        if (!Directory.Exists(ws.DecompiledDir)) return [];
        return Directory.EnumerateDirectories(ws.DecompiledDir)
            .Where(d => File.Exists(Path.Combine(d, "release_info.json")))
            .Select(d => Path.GetFileName(d))
            .OrderBy(b => b == MainBranch ? 0 : 1).ThenBy(b => b, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The branch a tool uses when the caller names none: <c>main</c> (the live branch) whenever it is installed or
    /// decompiled, otherwise the first installed branch, otherwise the first decompiled one. Only a machine that has
    /// never seen the live branch ends up defaulting to a beta.
    /// </summary>
    public static string DefaultBranch(Workspace ws, IReadOnlyList<BranchInstall> installs)
    {
        if (installs.Any(i => i.Branch == MainBranch) || Directory.Exists(Path.Combine(ws.DecompiledDir, MainBranch))) return MainBranch;
        return installs.FirstOrDefault()?.Branch ?? DecompiledBranches(ws).FirstOrDefault() ?? MainBranch;
    }

    /// <summary>Validates a caller-supplied branch name so it can only ever name a folder directly under the decompiled repo.</summary>
    public static string Normalize(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) return MainBranch;
        branch = branch.Trim();
        if (!SafeBranch.IsMatch(branch)) throw new McpException($"'{branch}' is not a branch name; use letters, digits, '.', '_' or '-'.");
        return branch;
    }

    /// <summary>Status of the default branch, or of <paramref name="branchOverride"/>, against the installs on this machine.</summary>
    public static ReferenceStatus Compute(Workspace ws, GamePathInfo paths, string? branchOverride = null)
        => Compute(ws, GamePaths.DetectBranches(ws, paths), branchOverride);

    /// <summary>Status of one branch against the given installs (see <see cref="GamePaths.DetectBranches"/>).</summary>
    public static ReferenceStatus Compute(Workspace ws, IReadOnlyList<BranchInstall> installs, string? branchOverride = null)
    {
        var branch = branchOverride is null ? DefaultBranch(ws, installs) : Normalize(branchOverride);
        var install = installs.FirstOrDefault(i => i.Branch.Equals(branch, StringComparison.OrdinalIgnoreCase));
        var live = install?.ReleaseInfo;
        var branchDir = Path.Combine(ws.DecompiledDir, branch);
        var decompiled = GamePaths.ReadReleaseInfo(branchDir);
        var tag = decompiled?.Version is { } v ? TagFor(branch, v) : null;

        if (!Directory.Exists(branchDir) || decompiled is null)
            return new ReferenceStatus("missing", branch, install?.Sts2Path, live?.Version, live?.Commit, null, null, null,
                install is null
                    ? $"No decompiled reference for branch '{branch}' at {branchDir} and no install of that branch on this machine. Installed branches: {Describe(installs)}. Fetch the branch with scripts/fetch-branch.ps1, then run ref_refresh_decompiled branch='{branch}'."
                    : $"No decompiled reference for branch '{branch}' at {branchDir}. Run ref_refresh_decompiled branch='{branch}'.");
        if (live is null)
            return new ReferenceStatus("game-not-found", branch, null, null, null, decompiled.Version, decompiled.Commit, tag,
                $"No install of branch '{branch}' on this machine (installed: {Describe(installs)}), so the reference ({decompiled.Version}, {decompiled.Commit}) cannot be checked for staleness. scripts/fetch-branch.ps1 downloads a branch without switching Steam.");
        if (live.Version == decompiled.Version && live.Commit == decompiled.Commit)
            return new ReferenceStatus("current", branch, install!.Sts2Path, live.Version, live.Commit, decompiled.Version, decompiled.Commit, tag,
                $"Decompiled reference matches the installed game for branch '{branch}'.");
        return new ReferenceStatus("stale", branch, install!.Sts2Path, live.Version, live.Commit, decompiled.Version, decompiled.Commit, tag,
            $"Installed '{branch}' is {live.Version} ({live.Commit}) but the reference is {decompiled.Version} ({decompiled.Commit}). Run ref_refresh_decompiled branch='{branch}'; signatures below may have changed.");
    }

    private static string Describe(IReadOnlyList<BranchInstall> installs) =>
        installs.Count == 0 ? "none" : string.Join(", ", installs.Select(i => $"{i.Branch} {i.ReleaseInfo.Version} ({i.Source})"));
}
