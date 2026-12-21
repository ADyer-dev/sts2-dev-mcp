using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// Patch watch settings from <c>sts2-dev-mcp/patch-watch.json</c> in the workspace (gitignored; see
/// <c>patch-watch.example.json</c>). A missing file means the defaults: watch every 30 minutes, re-decompile
/// automatically, read patch notes, never file issues on its own.
/// </summary>
public sealed record PatchWatchConfig
{
    /// <summary>Run the background watcher at all.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Minutes between checks while a server is running; the first check runs shortly after startup.</summary>
    public int IntervalMinutes { get; init; } = 30;

    /// <summary>Re-decompile automatically when the installed game is newer than the reference.</summary>
    public bool AutoRefreshDecompiled { get; init; } = true;

    /// <summary>
    /// File every new finding as an issue in its mod's GitHub repo without asking. Off by default: turning it on is the
    /// standing approval for the watcher to create issues in every known mod repo the active gh account owns.
    /// </summary>
    public bool AutoFileIssues { get; init; }

    /// <summary>Label put on filed issues.</summary>
    public string IssueLabel { get; init; } = IssueFiler.DefaultLabel;

    /// <summary>References from one namespace in one file that mark a curated list (see <see cref="ImpactAnalyzer"/>).</summary>
    public int SiblingThreshold { get; init; } = AnalysisInput.DefaultSiblingThreshold;

    /// <summary>
    /// Lowest severity (high, medium, low) that alerts the developer, is filed automatically, and is selected by
    /// default in <c>patch_file_issues</c>. Low findings (changed referenced types, patch note mentions) stay in
    /// <c>patch_impact</c> results either way.
    /// </summary>
    public string MinSeverity { get; init; } = "medium";

    /// <summary>The findings of <paramref name="impact"/> at or above <see cref="MinSeverity"/>.</summary>
    public Finding[] Relevant(ModImpact impact) => impact.Findings.Where(f => Severity.AtLeast(f.Severity, MinSeverity)).ToArray();

    /// <summary>Read the game's Steam announcements and attach mentions to findings.</summary>
    public bool PatchNotes { get; init; } = true;

    /// <summary>Mod repos outside the workspace root to check as well (absolute paths).</summary>
    public string[] ExtraModRepos { get; init; } = [];

    /// <summary>Workspace folder names to skip (the boilerplate template is always skipped).</summary>
    public string[] ExcludeModRepos { get; init; } = [];

    /// <summary>Loads the config; a malformed file falls back to defaults and reports why through <paramref name="problem"/>.</summary>
    public static PatchWatchConfig Load(Workspace ws, out string? problem)
    {
        problem = null;
        var path = PatchWatchPaths.ConfigPath(ws);
        if (!File.Exists(path)) return new PatchWatchConfig();
        try { return JsonSerializer.Deserialize<PatchWatchConfig>(File.ReadAllText(path), PatchWatchPaths.Json) ?? new PatchWatchConfig(); }
        catch (JsonException ex)
        {
            problem = $"{path} is not valid JSON ({ex.Message}); using defaults, which never file issues.";
            return new PatchWatchConfig();
        }
    }
}

/// <summary>Where patch watch keeps its config, report, lock and state.</summary>
public static class PatchWatchPaths
{
    /// <summary>camelCase, indented, comments and trailing commas allowed on read.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary><c>&lt;workspace&gt;/sts2-dev-mcp/patch-watch.json</c>.</summary>
    public static string ConfigPath(Workspace ws) => Path.Combine(ws.Root, "sts2-dev-mcp", "patch-watch.json");

    /// <summary><c>&lt;workspace&gt;/sts2-dev-mcp/.cache/patch-watch</c>; hooks/patch-alert.js reads report.json here.</summary>
    public static string Dir(Workspace ws) => Path.Combine(ws.CacheDir, "patch-watch");

    /// <summary>The newest report, read by the alert hook.</summary>
    public static string ReportPath(Workspace ws) => Path.Combine(Dir(ws), "report.json");

    /// <summary>Last run's outcome.</summary>
    public static string StatePath(Workspace ws) => Path.Combine(Dir(ws), "state.json");

    /// <summary>Held exclusively by the one server process running a check; others skip their turn.</summary>
    public static string LockPath(Workspace ws) => Path.Combine(Dir(ws), "watch.lock");

    /// <summary>Writes through a temp file and a rename so a reader never sees half a file.</summary>
    public static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}
