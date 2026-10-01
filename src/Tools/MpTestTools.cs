using System.ComponentModel;
using System.Diagnostics;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tools;

/// <summary>One game copy of a local co-op test: the host or a client.</summary>
public sealed record MpTestInstance(string Name, int PlayerId, string[] Args, string LogPath, string SavePath, bool SaveExists, string Command);

/// <summary>Everything an agent needs to run or explain a local co-op test; nothing here was executed.</summary>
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
    bool SafeToLaunch,
    string[] FirstRunCopies,
    MpTestInstance[] Instances,
    string[] Env,
    string[] Steps,
    string[] Limits);

/// <summary>
/// Local co-op test of Slay the Spire 2 mods with no second player: one host plus 1-3 clients on this PC over the game's
/// <c>--fastmp</c> developer switch. This tool only plans; the launch itself is <c>scripts/mp-test.ps1</c> in the boilerplate,
/// which the user runs. The server never starts or ends a game process.
/// </summary>
[McpServerToolType]
public static class MpTestTools
{
    private const string ExeName = "SlayTheSpire2.exe";
    private const int ListenPort = 33771;

    [McpServerTool(Name = "env_mp_test_plan", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Plan a local co-op test with no second player: one host plus 1-3 client windows of Slay the Spire 2 on this PC, " +
        "linked over ENet on 127.0.0.1:33771 through the game's --fastmp switch, with Steam skipped (--force-steam off) so " +
        "saves go to %APPDATA%\\SlayTheSpire2\\default\\<clientId>\\ and never touch the play profiles. Returns the exact " +
        "per-copy launch arguments, the hardlinked mirror, log and save paths, the boilerplate script command, whether a " +
        "mirror copy is already running (then launching is unsafe), which copies still need the one-time mod-warning " +
        "acceptance, and the manual steps. Read-only: it starts nothing, ends nothing and writes nothing. The user runs " +
        "the script; never close a test window with a kill command.")]
    public static MpTestPlan Plan(
        Workspace ws,
        [Description("Client windows to join the host, 1-3 (client ids 1000, 2000, 3000; the host is player id 1)")] int clients = 1,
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
        var script = Path.Combine(ws.ScriptsDir, "mp-test.ps1");
        var windows = OperatingSystem.IsWindows();

        var instances = BuildInstances(clients, mode, logDir, userData, mirror);
        var running = windows ? RunningFromMirror(mirror) : [];
        var firstRun = instances.Where(i => !i.SaveExists).Select(i => i.Name).ToArray();
        var modsDir = Path.Combine(mirror, "mods");

        var psPrefix = "powershell -NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"";
        var modeArg = mode == "host_standard" ? "" : $" -Mode {mode}";
        var scriptCommand = $"{psPrefix} -Clients {clients}{modeArg} [-ModPath <built mod folder>...]";

        string[] steps =
        [
            "deploy the mod under test into the mirror, never the live mods folder: dotnet build \"<repo>/<Id>.csproj\" -p:ModsPath=\"" + modsDir + "\\\" (run the prepare command first when the mirror does not exist), or pass a built mod folder with -ModPath",
            "run the script command; it refuses while a copy from the mirror is running and never inspects or closes the play game",
            firstRun.Length > 0
                ? $"first run for {string.Join(", ", firstRun)}: no mods load until each copy accepts the mod warning; open Mods on its main menu, accept, close every test window yourself, run the script again"
                : "every copy already has a save folder, so the mod warning acceptance is only needed if a log says 'user has not yet seen the mods warning'",
            "read each copy's log under the log folder; success is \"Finished mod initialization for '<Id>'\" and no [ERROR] lines",
            "in the host window pick characters, confirm each client appears in the lobby, then start",
            "close the test windows by hand; the server and agent never end game processes",
        ];

        string[] limits =
        [
            "Steam lobbies, invites, Steam ids and code that branches on PlatformType.Steam are not exercised; those need a real second player",
            "fastmp, --force-steam and -wpos are developer switches in the decompiled code (NMainMenu.CheckCommandLineArgs, NJoinFriendScreen.FastMpJoin), not a supported API; re-check them after a game patch",
            "without Steam the game reads only <exe dir>/mods and <exe dir>/mods_STEAMTEST, not Workshop subscriptions, so BaseLib and the mod under test are copied into the mirror's mods folder",
            "the host must be listening on 127.0.0.1:" + ListenPort + " before a client joins; the script waits 8 s after starting the host",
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
            ScriptCommand: scriptCommand,
            PrepareCommand: $"{psPrefix} -Prepare",
            DeployToMirrorHint: "-p:ModsPath=\"" + modsDir + "\\\"",
            RunningMirrorPids: running,
            SafeToLaunch: windows && paths.GameFound && running.Length == 0,
            FirstRunCopies: firstRun,
            Instances: instances,
            Env: ["STS2_DEV_WINDOWED=1"],
            Steps: steps,
            Limits: limits);
    }

    /// <summary>
    /// Per-copy launch arguments, mirroring mp-test.ps1: the host takes the fastmp mode and needs no client id (the null
    /// platform defaults to player id 1); clients join with ids 1000, 2000, 3000. Windows tile left to right via -wpos.
    /// </summary>
    internal static MpTestInstance[] BuildInstances(int clients, string mode, string logDir, string userData, string mirror)
    {
        var list = new List<MpTestInstance>();
        for (var slot = 0; slot <= clients; slot++)
        {
            var host = slot == 0;
            var name = host ? "host" : $"client{slot}";
            var id = host ? 1 : slot * 1000;
            var log = Path.Combine(logDir, name + ".log");
            string[] fastmp = host ? ["--fastmp", mode] : ["--fastmp", "join", "--clientId", id.ToString()];
            // wpos x is a placeholder slot index times a step the script derives from the screen width
            string[] args = ["--force-steam", "off", .. fastmp, "--log-file", log, "-wpos", "<x" + slot + ">", "0"];
            var save = Path.Combine(userData, id.ToString());
            var command = "\"" + Path.Combine(mirror, ExeName) + "\" " + string.Join(' ', args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));
            list.Add(new MpTestInstance(name, id, args, log, save, File.Exists(Path.Combine(save, "settings.save")), command));
        }
        return list.ToArray();
    }

    /// <summary>
    /// Pids of game processes whose image lives under the mirror. Only the mirror counts: the play game under the Steam
    /// install is never inspected. Read-only; processes we cannot query are skipped rather than assumed.
    /// </summary>
    private static int[] RunningFromMirror(string mirror)
    {
        var pids = new List<int>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
        {
            try
            {
                var file = p.MainModule?.FileName;
                if (file is not null && file.StartsWith(mirror, StringComparison.OrdinalIgnoreCase)) pids.Add(p.Id);
            }
            catch { /* access denied or exited between listing and query */ }
            finally { p.Dispose(); }
        }
        return pids.ToArray();
    }
}
