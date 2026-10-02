using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

/// <summary>One game copy of a local co-op test and whether its save already accepted the mod warning.</summary>
public sealed record MpTestCopy(string Name, int PlayerId, string LogPath, string SavePath, bool SaveExists);

/// <summary>State and commands for a local co-op test; nothing here was executed.</summary>
public sealed record MpTestPlan(
    bool Supported,
    string? UnsupportedReason,
    string Mode,
    string GameDir,
    bool GameFound,
    string MirrorDir,
    bool MirrorExists,
    string MirrorModsDir,
    string LogDir,
    string UserDataDir,
    string ScriptPath,
    bool ScriptFound,
    string ScriptCommand,
    string PrepareCommand,
    string DeployToMirrorHint,
    int[] RunningMirrorPids,
    bool PortInUse,
    bool SafeToLaunch,
    string[] FirstRunCopies,
    MpTestCopy[] Copies,
    string[] Steps,
    string[] Limits);

/// <summary>
/// Local co-op test of Slay the Spire 2 mods with no second player: one host plus 1-3 clients on this PC over the game's
/// <c>--fastmp</c> developer switch. This tool only reports state and the command; the launch arguments live in
/// <c>scripts/mp-test.ps1</c> in the boilerplate (single source of truth), which the user runs. The server never starts
/// or ends a game process.
/// </summary>
[McpServerToolType]
public static class MpTestTools
{
    private const string ExeName = "SlayTheSpire2.exe";
    private const int ListenPort = 33771;

    [McpServerTool(Name = "env_mp_test_plan", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Plan a local co-op test with no second player: one host plus 1-3 client windows of Slay the Spire 2 on this PC, " +
        "linked over ENet on 127.0.0.1:33771 through the game's --fastmp switch, with Steam skipped so saves go to " +
        "%APPDATA%\\SlayTheSpire2\\default\\<playerId>\\ and never touch the play profiles. Returns the boilerplate " +
        "mp-test.ps1 command, the hardlinked mirror, log and save paths, whether a mirror copy is running or the port is " +
        "taken (then launching is unsafe), and which copies still need the one-time mod-warning acceptance. Read-only: " +
        "it starts nothing, ends nothing and writes nothing. The user runs the script and closes test windows by hand.")]
    public static MpTestPlan Plan(
        Workspace ws,
        [Description("Client windows to join the host, 1-3 (player ids 1000, 2000, 3000; the host is player id 1)")] int clients = 1,
        [Description("fastmp host value: host_standard (character select), host_custom, host_daily, or load (resume the host's saved co-op run)")] string mode = "host_standard",
        [Description("Explicit game folder to use instead of auto-detection")] string? sts2PathOverride = null)
    {
        if (clients is < 1 or > 3) throw new McpException("clients must be 1 to 3");
        string[] modes = ["host_standard", "host_custom", "host_daily", "load"];
        if (!modes.Contains(mode)) throw new McpException($"mode must be one of: {string.Join(", ", modes)}");

        var paths = GamePaths.Detect(sts2PathOverride);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var sandbox = Path.Combine(local, "sts2-mp-test");
        var mirror = Path.Combine(sandbox, "game");
        var logDir = Path.Combine(sandbox, "logs");
        var userData = Path.Combine(roaming, "SlayTheSpire2", "default");
        var modsDir = Path.Combine(mirror, "mods");
        var script = Path.Combine(ws.ScriptsDir, "mp-test.ps1");
        var windows = OperatingSystem.IsWindows();

        var copies = BuildCopies(clients, logDir, userData);
        var running = windows ? RunningFromMirror(mirror) : [];
        var portInUse = windows && PortInUse();
        var firstRun = copies.Where(c => !c.SaveExists).Select(c => c.Name).ToArray();

        var psPrefix = "powershell -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"";
        var modeArg = mode == "host_standard" ? "" : $" -Mode {mode}";

        string[] steps =
        [
            "deploy the mod under test into the mirror, never the live mods folder: dotnet build \"<repo>/<Id>.csproj\" -p:ModsPath=\"" + modsDir + "\\\" (run the prepare command first when the mirror does not exist), or pass a built mod folder with -ModPath",
            "run the script command; it refuses while a mirror copy runs or the port is taken, and starts clients only once the host listens",
            firstRun.Length > 0
                ? $"first run for {string.Join(", ", firstRun)}: no mods load until each copy accepts the mod warning; open Mods on its main menu, accept, close every test window yourself, run the script again"
                : "every copy already has a save folder, so the mod warning acceptance is only needed if a log says 'user has not yet seen the mods warning'",
            "the script prints loaded mods, consent skips and [ERROR] counts per copy; exit 0 clean, 1 refused, 2 needs attention",
            "in the host window pick characters, confirm each client appears in the lobby, then start",
            "close the test windows by hand; the server and agent never end game processes",
        ];

        string[] limits =
        [
            "Steam lobbies, invites, Steam ids and code that branches on PlatformType.Steam are not exercised; those need a real second player",
            "fastmp, --force-steam and -wpos are developer switches in the decompiled code (NMainMenu.CheckCommandLineArgs, NJoinFriendScreen.FastMpJoin), not a supported API; re-check them after a game patch",
            "without Steam the game reads only <exe dir>/mods and <exe dir>/mods_STEAMTEST, not Workshop subscriptions, so BaseLib and the mod under test are copied into the mirror's mods folder",
        ];

        return new MpTestPlan(
            Supported: windows,
            UnsupportedReason: windows ? null : "the mirror, script and save paths here are Windows-only",
            Mode: mode,
            GameDir: paths.Sts2Path,
            GameFound: paths.GameFound,
            MirrorDir: mirror,
            MirrorExists: Directory.Exists(mirror),
            MirrorModsDir: modsDir,
            LogDir: logDir,
            UserDataDir: userData,
            ScriptPath: script,
            ScriptFound: File.Exists(script),
            ScriptCommand: $"{psPrefix} -Clients {clients}{modeArg} [-ModPath <built mod folder>...]",
            PrepareCommand: $"{psPrefix} -Prepare",
            DeployToMirrorHint: "-p:ModsPath=\"" + modsDir + "\\\"",
            RunningMirrorPids: running,
            PortInUse: portInUse,
            SafeToLaunch: windows && paths.GameFound && running.Length == 0 && !portInUse,
            FirstRunCopies: firstRun,
            Copies: copies,
            Steps: steps,
            Limits: limits);
    }

    /// <summary>
    /// Host (player id 1) and clients (1000, 2000, 3000) with the log and save paths mp-test.ps1 uses. Launch arguments are
    /// deliberately absent: they live only in the script.
    /// </summary>
    internal static MpTestCopy[] BuildCopies(int clients, string logDir, string userData)
    {
        var list = new List<MpTestCopy>();
        for (var slot = 0; slot <= clients; slot++)
        {
            var name = slot == 0 ? "host" : $"client{slot}";
            var id = slot == 0 ? 1 : slot * 1000;
            var save = Path.Combine(userData, id.ToString());
            list.Add(new MpTestCopy(name, id, Path.Combine(logDir, name + ".log"), save, File.Exists(Path.Combine(save, "settings.save"))));
        }
        return list.ToArray();
    }

    /// <summary>
    /// Pids of game processes whose image lives under the mirror. Only the mirror counts: the play game under the Steam
    /// install is never inspected. Read-only; processes we cannot query are skipped rather than assumed.
    /// </summary>
    private static int[] RunningFromMirror(string mirror)
    {
        // trailing separator so a sibling like game2\ never matches
        var prefix = Path.TrimEndingDirectorySeparator(mirror) + Path.DirectorySeparatorChar;
        var pids = new List<int>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
        {
            try
            {
                var file = p.MainModule?.FileName;
                if (file is not null && file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) pids.Add(p.Id);
            }
            catch { /* access denied or exited between listing and query */ }
            finally { p.Dispose(); }
        }
        return pids.ToArray();
    }

    /// <summary>Whether any process holds the fastmp udp port; a new host could not bind and clients would join the holder.</summary>
    private static bool PortInUse() =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Any(e => e.Port == ListenPort);
}
