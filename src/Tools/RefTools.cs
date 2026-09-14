using ModelContextProtocol;
using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

public sealed record TypeSourceResult(string FullTypeName, string Assembly, string File, string Source, bool Truncated, ReferenceStatus ReferenceStatus, string Reminder);

public sealed record PckEntry(string Path, long Size);

public sealed record PckListResult(string PckPath, int TotalMatches, PckEntry[] Entries, bool Truncated, string Reminder);

public sealed record LocalizationFile(string Path, string Content, bool Truncated);

public sealed record LocalizationResult(string PckPath, string[] MatchingPaths, LocalizationFile[] Extracted, string Reminder);

/// <summary>Outcome of the decompile script for one branch.</summary>
public sealed record BranchRefresh(string Branch, string Sts2Path, bool Succeeded, string Output, ReferenceStatus ReferenceStatus);

public sealed record RefreshResult(bool Succeeded, string Output, ReferenceStatus ReferenceStatus, BranchRefresh[] Branches);

public sealed record DiffResult(string TagA, string TagB, string[] AvailableTags, string Stat, string? FullDiff, bool Truncated, string Reminder);

/// <summary>Read-only access to the decompiled game and BaseLib, the game's pck, and version-to-version diffs.</summary>
[McpServerToolType]
public static class RefTools
{
    private const int MaxSourceChars = 120_000;
    private const int MaxDiffChars = 60_000;
    private const int MaxLocChars = 40_000;

    private const string BranchDescription = "Decompiled branch: 'main' (the live Steam branch, default) or a beta branch name as listed by env_game_version";

    [McpServerTool(Name = "ref_get_type"), Description(
        "Return the decompiled C# source of one game or BaseLib type from the local reference repo, e.g. " +
        "'MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapDrawings'. A bare type name is searched across namespaces. " +
        "Includes whether the reference is stale relative to the installed game for that branch.")]
    public static TypeSourceResult GetType(
        Workspace ws,
        [Description("Namespace-qualified or bare type name")] string fullTypeName,
        [Description("'sts2' (default) or 'baselib'")] string assembly = "sts2",
        [Description(BranchDescription)] string? branch = null)
    {
        ws.AssertDecompiledHasNoRemote();
        assembly = assembly.Trim().ToLowerInvariant() is "baselib" ? "baselib" : "sts2";
        var status = ReferenceStatusProvider.Compute(ws, GamePaths.Detect(), branch);
        var root = Path.Combine(ws.DecompiledDir, status.Branch, assembly);
        if (!Directory.Exists(root)) throw new McpException($"{root} does not exist. {status.Detail}");

        fullTypeName = fullTypeName.Trim();
        var lastDot = fullTypeName.LastIndexOf('.');
        var typeName = lastDot < 0 ? fullTypeName : fullTypeName[(lastDot + 1)..];
        var ns = lastDot < 0 ? null : fullTypeName[..lastDot];
        var fileName = typeName;

        string? file = null;
        if (ns is not null)
        {
            var direct = Path.Combine(root, ns, fileName + ".cs");
            if (File.Exists(direct)) file = direct;
        }
        if (file is null)
        {
            // ilspy names generic types Foo`1.cs; nested types live inside the outer file
            var matches = Directory.EnumerateFiles(root, fileName + ".cs", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(root, fileName + "`*.cs", SearchOption.AllDirectories))
                .Where(f => ns is null || Path.GetFileName(Path.GetDirectoryName(f)!).Equals(ns, StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(f)!.EndsWith(ns.Replace('.', Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Length)
                .ToList();
            if (matches.Count == 0)
            {
                var hint = Directory.EnumerateFiles(root, "*" + typeName + "*.cs", SearchOption.AllDirectories)
                    .Take(10).Select(f => Path.GetRelativePath(root, f)).ToArray();
                throw new McpException(
                    $"Type '{fullTypeName}' not found in {assembly} ({status.Branch}). " +
                    (hint.Length > 0 ? "Similar files: " + string.Join(", ", hint) : "No similar file names."));
            }
            file = matches[0];
        }

        var source = File.ReadAllText(file);
        var truncated = source.Length > MaxSourceChars;
        if (truncated) source = source[..MaxSourceChars] + "\n// [truncated]";
        var resolvedNs = Path.GetFileName(Path.GetDirectoryName(file)!);
        var resolvedName = Path.GetFileNameWithoutExtension(file);
        return new TypeSourceResult($"{resolvedNs}.{resolvedName}", assembly, Path.GetRelativePath(ws.DecompiledDir, file), source, truncated, status, Workspace.CopyrightReminder);
    }

    [McpServerTool(Name = "ref_inspect_pck"), Description(
        "List the files inside a Godot .pck (the installed game's SlayTheSpire2.pck by default, or a mod's own pack) with sizes, " +
        "optionally filtered by regex. Use it to check exact res:// paths or to verify what a built mod pack contains.")]
    public static async Task<PckListResult> InspectPck(
        Workspace ws,
        [Description("Regex applied to the path inside the pack, e.g. '^localization/eng/'")] string? filter = null,
        [Description("Path to a .pck; default is the SlayTheSpire2.pck of the branch's install")] string? pckPath = null,
        [Description("Maximum entries returned")] int limit = 500,
        [Description(BranchDescription + "; picks which install's pck is read when pckPath is not given")] string? branch = null,
        CancellationToken ct = default)
    {
        var (pck, _) = ResolvePck(ws, pckPath, branch);
        var args = new List<string> { Path.Combine(ws.ScriptsDir, "pck-extract.py"), pck, "--list" };
        if (!string.IsNullOrWhiteSpace(filter)) { args.Add("--filter"); args.Add(filter); }
        var result = await ProcessRunner.RunAsync("python", args, ws.ScriptsDir, 180, ct);
        if (!result.Succeeded) throw new McpException($"pck-extract.py failed: {result.StdErr.Trim()}");

        var entries = ParsePckList(result.StdOut);
        var truncated = entries.Count > limit;
        return new PckListResult(pck, entries.Count, entries.Take(limit).ToArray(), truncated, Workspace.CopyrightReminder);
    }

    [McpServerTool(Name = "ref_search_localization"), Description(
        "Find vanilla localization tables inside the game's pck by regex and optionally extract their contents, e.g. " +
        "filter '^localization/eng/cards\\.json$' with extract=true to see the exact description syntax the game uses.")]
    public static async Task<LocalizationResult> SearchLocalization(
        Workspace ws,
        [Description("Regex on the res:// path, default matches every localization file")] string filter = "^localization/",
        [Description("Return the matching files' contents (capped per file)")] bool extract = false,
        [Description("Path to a .pck; default is the SlayTheSpire2.pck of the branch's install")] string? pckPath = null,
        [Description("Maximum files to extract")] int maxFiles = 5,
        [Description(BranchDescription + "; picks which install's pck is read when pckPath is not given")] string? branch = null,
        CancellationToken ct = default)
    {
        var (pck, cacheBranch) = ResolvePck(ws, pckPath, branch);
        var script = Path.Combine(ws.ScriptsDir, "pck-extract.py");
        var list = await ProcessRunner.RunAsync("python", [script, pck, "--list", "--filter", filter], ws.ScriptsDir, 180, ct);
        if (!list.Succeeded) throw new McpException($"pck-extract.py failed: {list.StdErr.Trim()}");
        var matching = ParsePckList(list.StdOut).Select(e => e.Path).ToArray();
        if (!extract || matching.Length == 0)
            return new LocalizationResult(pck, matching, [], Workspace.CopyrightReminder);

        // one extraction folder per branch (or per foreign pck), shared with the compendium's localization loader
        var outDir = ws.PckCacheDir(pck, cacheBranch);
        Directory.CreateDirectory(outDir);
        var extracted = await ProcessRunner.RunAsync("python", [script, pck, "--extract", outDir, "--filter", filter], ws.ScriptsDir, 300, ct);
        if (!extracted.Succeeded) throw new McpException($"pck-extract.py --extract failed: {extracted.StdErr.Trim()}");

        var files = new List<LocalizationFile>();
        foreach (var rel in matching.Take(Math.Max(1, maxFiles)))
        {
            var file = Path.Combine(outDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(file)) continue;
            var content = File.ReadAllText(file);
            var truncated = content.Length > MaxLocChars;
            files.Add(new LocalizationFile(rel, truncated ? content[..MaxLocChars] + "\n[truncated]" : content, truncated));
        }
        return new LocalizationResult(pck, matching, files.ToArray(), Workspace.CopyrightReminder);
    }

    [McpServerTool(Name = "ref_refresh_decompiled"), Description(
        "Re-decompile an installed game (and BaseLib) into the local reference repo and tag the version " +
        "(runs scripts/update-decompiled.ps1 with -GamePath for that branch's install). Needs ilspycmd and git. Takes one " +
        "to three minutes per branch. Use when referenceStatus is 'stale' or 'missing'. branch is the default branch, a " +
        "branch name, or 'all' for every installed branch; a branch with no install on this machine cannot be refreshed " +
        "(fetch it with scripts/fetch-branch.ps1 first).")]
    public static async Task<RefreshResult> RefreshDecompiled(
        Workspace ws,
        [Description("Re-decompile even when the tag for the installed version already exists")] bool force = false,
        [Description(BranchDescription + ", or 'all'")] string? branch = null,
        CancellationToken ct = default)
    {
        ws.AssertDecompiledHasNoRemote();
        var installs = GamePaths.DetectBranches(ws);
        List<BranchInstall> targets;
        if (string.Equals(branch?.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            targets = installs;
            if (targets.Count == 0) throw new McpException("No game install found on this machine; nothing to decompile.");
        }
        else
        {
            var name = branch is null ? ReferenceStatusProvider.DefaultBranch(ws, installs) : ReferenceStatusProvider.Normalize(branch);
            var install = installs.FirstOrDefault(i => i.Branch.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"No install of branch '{name}' on this machine (installed: {Installed(installs)}). " +
                                          "Fetch it with scripts/fetch-branch.ps1 or point STS2_BRANCH_PATHS at it.");
            targets = [install];
        }

        var script = Path.Combine(ws.ScriptsDir, "update-decompiled.ps1");
        var results = new List<BranchRefresh>();
        foreach (var target in targets)
        {
            var args = new List<string> { "-OutputRoot", ws.DecompiledDir, "-GamePath", target.Sts2Path };
            if (force) args.Add("-Force");
            var result = await ProcessRunner.RunPowerShellAsync(script, args, ws.BoilerplateDir, 900, ct);
            var status = ReferenceStatusProvider.Compute(ws, installs, target.Branch);
            results.Add(new BranchRefresh(target.Branch, target.Sts2Path, result.Succeeded, (result.StdOut + result.StdErr).Trim(), status));
        }
        var first = results[0];
        return new RefreshResult(results.All(r => r.Succeeded), string.Join("\n\n", results.Select(r => $"[{r.Branch}] {r.Output}")), first.ReferenceStatus, results.ToArray());
    }

    [McpServerTool(Name = "ref_diff_versions"), Description(
        "Diff two decompiled game versions from the local reference repo. Tags look like 'main-v0.111.0' or 'beta-v0.112.0' " +
        "and every branch's tags live in the same repo, so a diff across branches ('what changed between live and beta') is " +
        "the same call as a diff across versions. Defaults are the previous and the newest tag overall; branchA/branchB pick " +
        "the newest tag of a branch instead. Returns --stat always and the full diff (capped) when fullDiff=true. " +
        "pathFilter narrows to a folder or type, e.g. 'main/sts2/MegaCrit.Sts2.Core.Nodes.Screens.Map'; across branches the " +
        "folder names differ ('main/sts2/...' vs 'beta/sts2/...'), so filter on both or diff without a filter.")]
    public static async Task<DiffResult> DiffVersions(
        Workspace ws,
        [Description("Older tag; default is the second-newest tag, or the newest tag of branchA")] string? tagA = null,
        [Description("Newer tag; default is the newest tag, or the newest tag of branchB")] string? tagB = null,
        [Description("Path prefix inside the reference repo to restrict the diff")] string? pathFilter = null,
        [Description("Include the full unified diff, capped in size")] bool fullDiff = false,
        [Description("Branch whose newest tag is tagA when tagA is not given")] string? branchA = null,
        [Description("Branch whose newest tag is tagB when tagB is not given")] string? branchB = null,
        CancellationToken ct = default)
    {
        ws.AssertDecompiledHasNoRemote();
        var tagList = await ProcessRunner.RunAsync("git", ["-C", ws.DecompiledDir, "tag", "--sort=creatordate"], null, 30, ct);
        if (!tagList.Succeeded) throw new McpException($"git tag failed: {tagList.StdErr.Trim()}");
        var tags = tagList.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tags.Length == 0) throw new McpException("The reference repo has no version tags yet; run ref_refresh_decompiled.");

        string NewestOf(string branch)
        {
            var name = ReferenceStatusProvider.Normalize(branch);
            return tags.LastOrDefault(t => t.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase))
                   ?? throw new McpException($"No tags for branch '{name}'. Available: {string.Join(", ", tags)}");
        }
        tagB ??= branchB is null ? tags[^1] : NewestOf(branchB);
        tagA ??= branchA is null ? (tags.Length >= 2 ? tags[^2] : tags[^1]) : NewestOf(branchA);
        if (!tags.Contains(tagA) || !tags.Contains(tagB))
            throw new McpException($"Unknown tag. Available: {string.Join(", ", tags)}");
        if (tagA == tagB)
            return new DiffResult(tagA, tagB, tags, "(only one version is decompiled; nothing to diff)", null, false, Workspace.CopyrightReminder);

        var statArgs = new List<string> { "-C", ws.DecompiledDir, "diff", "--stat=200", tagA, tagB };
        if (!string.IsNullOrWhiteSpace(pathFilter)) { statArgs.Add("--"); statArgs.Add(pathFilter); }
        var stat = await ProcessRunner.RunAsync("git", statArgs, null, 120, ct);
        if (!stat.Succeeded) throw new McpException($"git diff failed: {stat.StdErr.Trim()}");

        string? full = null;
        var truncated = false;
        if (fullDiff)
        {
            var diffArgs = new List<string> { "-C", ws.DecompiledDir, "diff", tagA, tagB };
            if (!string.IsNullOrWhiteSpace(pathFilter)) { diffArgs.Add("--"); diffArgs.Add(pathFilter); }
            var diff = await ProcessRunner.RunAsync("git", diffArgs, null, 300, ct);
            full = diff.StdOut;
            truncated = full.Length > MaxDiffChars;
            if (truncated) full = full[..MaxDiffChars] + "\n[truncated; narrow with pathFilter]";
        }
        return new DiffResult(tagA, tagB, tags, stat.StdOut.Trim(), full, truncated, Workspace.CopyrightReminder);
    }

    /// <summary>
    /// The pck to read and the branch that names its extraction cache: an explicit path is a foreign pack (null
    /// branch, hashed cache folder); otherwise the SlayTheSpire2.pck of the requested branch's install.
    /// </summary>
    private static (string Pck, string? CacheBranch) ResolvePck(Workspace ws, string? pckPath, string? branch)
    {
        if (!string.IsNullOrWhiteSpace(pckPath))
        {
            if (!File.Exists(pckPath)) throw new McpException($"pck not found: {pckPath}");
            return (Path.GetFullPath(pckPath), null);
        }
        var installs = GamePaths.DetectBranches(ws);
        var name = branch is null ? ReferenceStatusProvider.DefaultBranch(ws, installs) : ReferenceStatusProvider.Normalize(branch);
        var install = installs.FirstOrDefault(i => i.Branch.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"No install of branch '{name}' on this machine (installed: {Installed(installs)}); pass pckPath or fetch the branch with scripts/fetch-branch.ps1.");
        var vanilla = Path.Combine(install.Sts2Path, "SlayTheSpire2.pck");
        if (!File.Exists(vanilla)) throw new McpException($"Game pck not found at {vanilla}; pass pckPath.");
        return (vanilla, install.Branch);
    }

    private static string Installed(IReadOnlyList<BranchInstall> installs) =>
        installs.Count == 0 ? "none" : string.Join(", ", installs.Select(i => i.Branch));

    /// <summary>pck-extract.py --list prints one entry per line as "&lt;size&gt; &lt;path&gt;" or just the path.</summary>
    private static List<PckEntry> ParsePckList(string output)
    {
        var entries = new List<PckEntry>();
        foreach (var raw in output.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            // the first line is a summary ("<pck>: godot 4.5.1 (format v3), N files, M matched"); entries follow
            var m = Regex.Match(line, @"^(\d+)\s+(.+)$");
            if (m.Success) entries.Add(new PckEntry(m.Groups[2].Value, long.Parse(m.Groups[1].Value)));
        }
        return entries;
    }
}
