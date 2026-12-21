using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Sts2DevMcp.Services;

/// <summary>Where the game, its managed runtime folder, the mods folder and the Workshop content live.</summary>
public sealed record GamePathInfo(
    string Os,
    string Sts2Path,
    string Sts2DataDir,
    string ModsPath,
    string? WorkshopContentPath,
    bool GameFound,
    string Source);

/// <summary>Contents of the game's release_info.json.</summary>
public sealed record ReleaseInfo(
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("commit")] string? Commit,
    [property: JsonPropertyName("date")] string? Date,
    [property: JsonPropertyName("branch")] string? Branch);

/// <summary>Installed BaseLib, whether from the Workshop item or a manual copy in the mods folder.</summary>
public sealed record BaseLibInfo(bool Found, string? Version, string? ManifestPath, string Source);

/// <summary>
/// One installed copy of the game, named by the Steam branch it came from (<c>main</c> for the live branch). The Steam install is one; folders fetched by scripts/fetch-branch.ps1 under
/// <c>&lt;root&gt;/game-branches/</c> or listed in <c>STS2_BRANCH_PATHS</c> are the others.
/// </summary>
public sealed record BranchInstall(string Branch, string Sts2Path, string Sts2DataDir, ReleaseInfo ReleaseInfo, string Source);

/// <summary>
/// Mirrors Sts2PathDiscovery.props so the server and the build agree on where the game is. Every step is only
/// used when the previous one found nothing; an explicit override or <c>STS2_PATH</c> always wins.
/// </summary>
public static class GamePaths
{
    public const int SteamAppId = 2868840;
    public const long BaseLibWorkshopId = 3737335127;

    /// <summary>Folder under the workspace root where scripts/fetch-branch.ps1 puts extra branch installs, one subfolder per branch.</summary>
    public const string BranchesFolder = "game-branches";

    /// <summary>Semicolon-separated game folders of extra branch installs kept somewhere else; each needs a release_info.json.</summary>
    public const string BranchPathsEnvVar = "STS2_BRANCH_PATHS";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static GamePathInfo Detect(string? overridePath = null)
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        string? sts2Path = null;
        var source = "default";

        if (!string.IsNullOrWhiteSpace(overridePath)) { sts2Path = overridePath; source = "override"; }
        else if (Environment.GetEnvironmentVariable("STS2_PATH") is { Length: > 0 } env) { sts2Path = env; source = "STS2_PATH"; }
        else if (OperatingSystem.IsWindows())
        {
            var uninstall = ReadUninstallLocation();
            if (uninstall is not null && Directory.Exists(Path.Combine(uninstall, "data_sts2_windows_x86_64")))
            { sts2Path = uninstall; source = "registry: Steam App uninstall key"; }
            else
            {
                foreach (var library in EnumerateSteamLibraries())
                {
                    var candidate = Path.Combine(library, "common", "Slay the Spire 2");
                    if (Directory.Exists(candidate)) { sts2Path = candidate; source = "registry: Steam library"; break; }
                }
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var library in new[] { Path.Combine(home, ".local/share/Steam/steamapps"), Path.Combine(home, ".steam/steam/steamapps") })
            {
                var candidate = Path.Combine(library, "common", "Slay the Spire 2");
                if (Directory.Exists(candidate)) { sts2Path = candidate; source = "steam library"; break; }
            }
        }

        sts2Path ??= os switch
        {
            "windows" => @"C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2",
            "macos" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Application Support/Steam/steamapps/common/Slay the Spire 2"),
            _ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".steam/steam/steamapps/common/Slay the Spire 2"),
        };
        sts2Path = Path.GetFullPath(sts2Path);

        var dataDir = DataDirFor(sts2Path, os);
        var modsPath = os == "macos" ? Path.Combine(sts2Path, "SlayTheSpire2.app/Contents/MacOS/mods") : Path.Combine(sts2Path, "mods");

        // the workshop folder sits beside common/ in the same steam library
        string? workshop = null;
        var steamApps = Directory.GetParent(sts2Path)?.Parent?.FullName;
        if (steamApps is not null)
        {
            var candidate = Path.Combine(steamApps, "workshop", "content", SteamAppId.ToString());
            if (Directory.Exists(candidate)) workshop = candidate;
        }

        var found = File.Exists(Path.Combine(sts2Path, "release_info.json"));
        return new GamePathInfo(os, sts2Path, dataDir, modsPath, workshop, found, source);
    }

    /// <summary>The managed data folder (sts2.dll) inside a game folder for the given os.</summary>
    private static string DataDirFor(string sts2Path, string os)
    {
        if (os != "macos") return Path.Combine(sts2Path, os == "windows" ? "data_sts2_windows_x86_64" : "data_sts2_linuxbsd_x86_64");
        var resources = Path.Combine(sts2Path, "SlayTheSpire2.app/Contents/Resources");
        var arm = Path.Combine(resources, "data_sts2_macos_arm64");
        return Directory.Exists(arm) ? arm : Path.Combine(resources, "data_sts2_macos_x86_64");
    }

    /// <summary>
    /// Every installed copy of the game, one per branch: the Steam install first (whatever branch Steam is switched
    /// to), then <c>STS2_BRANCH_PATHS</c>, then <c>&lt;root&gt;/game-branches/*</c>. A folder without a readable
    /// release_info.json is skipped, and the first install found for a branch wins, so Steam always represents the
    /// branch it is on. Ordered with <c>main</c> first, then by branch name.
    /// </summary>
    public static List<BranchInstall> DetectBranches(Workspace ws, GamePathInfo? steam = null)
    {
        steam ??= Detect();
        var installs = new List<BranchInstall>();

        void Add(string folder, string source)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            folder = Path.GetFullPath(folder.Trim().Trim('"'));
            var info = ReadReleaseInfo(folder);
            if (info is null) return;
            var branch = ReferenceStatusProvider.BranchFolder(info, SteamBranchOf(folder));
            if (installs.Any(i => i.Branch.Equals(branch, StringComparison.OrdinalIgnoreCase))) return;
            installs.Add(new BranchInstall(branch, folder, DataDirFor(folder, steam.Os), info, source));
        }

        if (steam.GameFound) Add(steam.Sts2Path, "steam: " + steam.Source);
        foreach (var folder in (Environment.GetEnvironmentVariable(BranchPathsEnvVar) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            Add(folder, BranchPathsEnvVar);
        var branchesRoot = Path.Combine(ws.Root, BranchesFolder);
        if (Directory.Exists(branchesRoot))
            foreach (var dir in Directory.EnumerateDirectories(branchesRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                Add(dir, BranchesFolder);

        return installs.OrderBy(i => i.Branch == "main" ? 0 : 1).ThenBy(i => i.Branch, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Steam's name for the branch in a game folder (<c>public</c> is live), or null when steam has no record of it.
    /// Read from the branch.json that scripts/fetch-branch.ps1 writes, else from the app manifest beside a Steam install.
    /// Mirrors the boilerplate's scripts/lib/steam-branch.ps1.
    /// </summary>
    public static string? SteamBranchOf(string folder)
    {
        try
        {
            var record = Path.Combine(folder, "branch.json");
            if (File.Exists(record))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(record));
                return doc.RootElement.GetProperty("beta").GetString();
            }
            var manifest = Path.GetFullPath(Path.Combine(folder, "..", "..", $"appmanifest_{SteamAppId}.acf"));
            if (!File.Exists(manifest)) return null;
            // MountedConfig is the branch on disk; UserConfig is the one steam will switch to
            var mounted = Regex.Match(File.ReadAllText(manifest), "\"MountedConfig\"\\s*\\{([^{}]*)\\}");
            if (!mounted.Success) return null;
            var key = Regex.Match(mounted.Groups[1].Value, "\"BetaKey\"\\s+\"([^\"]+)\"");
            return key.Success ? key.Groups[1].Value : "public";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Reads release_info.json from a game folder or a decompiled branch folder; null when absent.</summary>
    public static ReleaseInfo? ReadReleaseInfo(string folder)
    {
        var file = Path.Combine(folder, "release_info.json");
        if (!File.Exists(file)) return null;
        try { return JsonSerializer.Deserialize<ReleaseInfo>(File.ReadAllText(file), Json); }
        catch { return null; }
    }

    /// <summary>Finds BaseLib in the Workshop item first, then in the game's mods folder.</summary>
    public static BaseLibInfo FindBaseLib(GamePathInfo paths)
    {
        var candidates = new List<(string path, string source)>();
        if (paths.WorkshopContentPath is not null)
            candidates.Add((Path.Combine(paths.WorkshopContentPath, BaseLibWorkshopId.ToString(), "BaseLib", "BaseLib.json"), $"workshop item {BaseLibWorkshopId}"));
        candidates.Add((Path.Combine(paths.ModsPath, "BaseLib", "BaseLib.json"), "mods folder"));

        foreach (var (manifest, source) in candidates)
        {
            if (!File.Exists(manifest)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                var version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
                return new BaseLibInfo(true, version, manifest, source);
            }
            catch { return new BaseLibInfo(true, null, manifest, source + " (manifest unreadable)"); }
        }
        return new BaseLibInfo(false, null, null, "not installed");
    }

    private static string? ReadUninstallLocation()
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App {SteamAppId}");
                if (key?.GetValue("InstallLocation") is string s && s.Length > 0) return s;
            }
            catch { /* view missing */ }
        }
        return null;
    }

    /// <summary>Steam's main steamapps folder plus every extra library listed in libraryfolders.vdf.</summary>
    private static IEnumerable<string> EnumerateSteamLibraries()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        string? steamPath = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            steamPath = key?.GetValue("SteamPath") as string;
        }
        catch { /* no steam */ }
        if (string.IsNullOrEmpty(steamPath)) yield break;

        var main = Path.Combine(steamPath.Replace('/', '\\'), "steamapps");
        yield return main;

        var vdf = Path.Combine(main, "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;
        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
        {
            var library = Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps");
            if (!string.Equals(library, main, StringComparison.OrdinalIgnoreCase)) yield return library;
        }
    }
}
