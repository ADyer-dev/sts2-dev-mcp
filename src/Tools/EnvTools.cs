using ModelContextProtocol;
using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

public sealed record PathsResult(GamePathInfo Paths, ReleaseInfo? ReleaseInfo, ReferenceStatus ReferenceStatus, string WorkspaceRoot);

public sealed record PrerequisiteItem(string Item, bool Ok, bool Required, string Detail);

public sealed record PrerequisitesResult(bool AllRequiredOk, PrerequisiteItem[] Items, ReferenceStatus ReferenceStatus, string ScriptOutput);

public sealed record GameVersionResult(bool GameFound, string Sts2Path, ReleaseInfo? ReleaseInfo, ReferenceStatus ReferenceStatus);

public sealed record BaseLibResult(BaseLibInfo BaseLib, string? RequiredMinVersion, bool? SatisfiesRequirement, ReferenceStatus ReferenceStatus);

/// <summary>Where things are and whether the machine can build: mirrors check-env.ps1 and Sts2PathDiscovery.props.</summary>
[McpServerToolType]
public static class EnvTools
{
    [McpServerTool(Name = "env_detect_paths"), Description(
        "Locate the Slay the Spire 2 install, its managed data folder (sts2.dll), the mods folder and the Workshop " +
        "content folder, using the same order as the build (override, STS2_PATH, Steam registry, default library). " +
        "Also reports release_info.json and whether the decompiled reference is current.")]
    public static PathsResult DetectPaths(
        Workspace ws,
        [Description("Explicit game folder to use instead of auto-detection")] string? sts2PathOverride = null)
    {
        var paths = GamePaths.Detect(sts2PathOverride);
        var info = paths.GameFound ? GamePaths.ReadReleaseInfo(paths.Sts2Path) : null;
        return new PathsResult(paths, info, ReferenceStatusProvider.Compute(ws, paths), ws.Root);
    }

    [McpServerTool(Name = "env_check_prerequisites"), Description(
        "Run the boilerplate's check-env script and return a pass/fail table: .NET SDK 9, the game and its version, " +
        "the mods folder, BaseLib, MegaDot. Also checks ilspycmd and git, which the reference tools need.")]
    public static async Task<PrerequisitesResult> CheckPrerequisites(Workspace ws, CancellationToken ct)
    {
        var script = Path.Combine(ws.ScriptsDir, "check-env.ps1");
        var result = await ProcessRunner.RunPowerShellAsync(script, [], ws.BoilerplateDir, 120, ct);
        var items = ParseCheckEnv(result.StdOut);

        var ilspy = await ProcessRunner.RunAsync("ilspycmd", ["--version"], null, 30, ct);
        var ilspyVersion = ilspy.Succeeded ? Regex.Match(ilspy.StdOut + ilspy.StdErr, @"\d+(\.\d+)+").Value : null;
        items.Add(new PrerequisiteItem("ilspycmd", ilspy.Succeeded, false,
            ilspy.Succeeded ? ilspyVersion ?? "found" : "install: dotnet tool install -g ilspycmd --version 9.1.0.7988 (needed only by ref_refresh_decompiled)"));

        var git = await ProcessRunner.RunAsync("git", ["--version"], null, 30, ct);
        items.Add(new PrerequisiteItem("git", git.Succeeded, false, git.Succeeded ? git.StdOut.Trim() : "install git (needed by ref_refresh_decompiled and ref_diff_versions)"));

        var paths = GamePaths.Detect();
        var allOk = items.Where(i => i.Required).All(i => i.Ok) && result.ExitCode == 0;
        return new PrerequisitesResult(allOk, items.ToArray(), ReferenceStatusProvider.Compute(ws, paths), (result.StdOut + result.StdErr).Trim());
    }

    [McpServerTool(Name = "env_game_version"), Description(
        "Read the installed game's release_info.json (version, commit, date, branch) and compare it to the decompiled reference.")]
    public static GameVersionResult GameVersion(Workspace ws)
    {
        var paths = GamePaths.Detect();
        var info = paths.GameFound ? GamePaths.ReadReleaseInfo(paths.Sts2Path) : null;
        return new GameVersionResult(paths.GameFound, paths.Sts2Path, info, ReferenceStatusProvider.Compute(ws, paths));
    }

    [McpServerTool(Name = "env_baselib_version"), Description(
        "Find the installed BaseLib (Workshop item 3737335127 first, then the mods folder) and its version. Pass a mod " +
        "manifest path to check whether its BaseLib dependency min_version is satisfied.")]
    public static BaseLibResult BaseLibVersion(
        Workspace ws,
        [Description("Path to a mod's manifest (<ModId>.json) whose dependencies[] should be checked against the installed BaseLib")] string? manifestPath = null)
    {
        var paths = GamePaths.Detect();
        var baseLib = GamePaths.FindBaseLib(paths);

        string? required = null;
        bool? satisfied = null;
        if (!string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var dep in deps.EnumerateArray())
                {
                    if (dep.TryGetProperty("id", out var id) && id.GetString() == "BaseLib" && dep.TryGetProperty("min_version", out var mv))
                        required = mv.GetString();
                }
            }
            if (required is not null && baseLib.Version is not null)
                satisfied = CompareVersions(baseLib.Version, required) >= 0;
        }
        return new BaseLibResult(baseLib, required, satisfied, ReferenceStatusProvider.Compute(ws, paths));
    }

    /// <summary>Parses check-env's Format-Table output back into rows; wrapped detail lines are re-joined.</summary>
    private static List<PrerequisiteItem> ParseCheckEnv(string output)
    {
        var items = new List<PrerequisiteItem>();
        var lines = output.Replace("\r", "").Split('\n');
        var header = Array.FindIndex(lines, l => l.TrimStart().StartsWith("Item") && l.Contains("Status"));
        if (header < 0) return items;
        var statusCol = lines[header].IndexOf("Status", StringComparison.Ordinal);
        var detailCol = lines[header].IndexOf("Detail", StringComparison.Ordinal);

        for (var i = header + 2; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) { if (items.Count > 0) break; continue; }
            if (line.Length <= detailCol) continue;
            var item = line[..statusCol].Trim();
            var status = line[statusCol..detailCol].Trim();
            var detail = line[detailCol..].Trim();
            if (item.Length == 0 && items.Count > 0)
            {
                // continuation of a wrapped detail
                var last = items[^1];
                items[^1] = last with { Detail = (last.Detail + " " + detail).Trim() };
                continue;
            }
            var ok = status.Equals("OK", StringComparison.OrdinalIgnoreCase);
            var required = !status.Equals("OPTIONAL", StringComparison.OrdinalIgnoreCase) && !status.Contains("optional", StringComparison.OrdinalIgnoreCase);
            items.Add(new PrerequisiteItem(item, ok, required, detail));
        }
        return items;
    }

    /// <summary>Compares dotted versions with an optional leading 'v'; non-numeric parts compare as 0.</summary>
    internal static int CompareVersions(string a, string b)
    {
        static int[] Parts(string s) => s.TrimStart('v', 'V').Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var pa = Parts(a); var pb = Parts(b);
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }
}
