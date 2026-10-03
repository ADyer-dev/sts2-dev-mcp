namespace Sts2DevBridge.Core;

/// <summary>Outcome of <see cref="ActionGate.Evaluate"/>.</summary>
/// <param name="Allowed">State-mutating routes may run.</param>
/// <param name="Reason">Why, in words a user can act on; sent to authenticated callers when refused.</param>
public sealed record ActionGateDecision(bool Allowed, string Reason)
{
    /// <summary>A refusal with <paramref name="reason"/>.</summary>
    public static ActionGateDecision Disabled(string reason) => new(false, reason);
}

/// <summary>
/// The single switch for every state-mutating bridge route (console commands, run control, ...). Mutations run only
/// when BOTH hold: the game process has <see cref="EnvVar"/>=1, and its exe lives in the mp-test mirror
/// (<c>%LOCALAPPDATA%\sts2-mp-test\game</c>, stamped by mp-test.ps1), never the Steam install. Read-only routes
/// ignore the gate. Evaluate once at bridge start and pass the decision to each action route; a refused request
/// answers 403 <c>actions_disabled</c> after the token and Host checks, so only an authenticated caller sees why.
/// </summary>
public static class ActionGate
{
    /// <summary>Env var the user sets to 1 in the shell that launches mp-test.ps1 (child processes inherit it).</summary>
    public const string EnvVar = "STS2_BRIDGE_ALLOW_ACTIONS";

    /// <summary>Marker file mp-test.ps1 writes into the mirror root; a folder without it is not a mirror.</summary>
    public const string MirrorStampFile = ".sts2-mp-test-mirror";

    /// <summary>Error code a refused action route returns (http 403).</summary>
    public const string DisabledCode = "actions_disabled";

    /// <summary>The mirror folder under a given LOCALAPPDATA.</summary>
    public static string MirrorDir(string localAppData) => Path.Combine(localAppData, "sts2-mp-test", "game");

    /// <summary>Decision for the current process: its env, its exe path, the real file system.</summary>
    public static ActionGateDecision FromEnvironment() => Evaluate(
        Environment.GetEnvironmentVariable(EnvVar),
        Environment.ProcessPath,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        File.Exists);

    /// <summary>
    /// Pure decision; every input is injectable for tests. Fails closed: any missing input, odd value or probe
    /// exception refuses.
    /// </summary>
    /// <param name="envValue">Value of <see cref="EnvVar"/>; only the exact string <c>1</c> opts in.</param>
    /// <param name="processPath">Full path of the game exe.</param>
    /// <param name="localAppData">The user's LOCALAPPDATA folder.</param>
    /// <param name="fileExists">File probe used for the mirror stamp.</param>
    public static ActionGateDecision Evaluate(string? envValue, string? processPath, string? localAppData, Func<string, bool> fileExists)
    {
        if (envValue != "1")
            return ActionGateDecision.Disabled($"{EnvVar} is not 1 in the game's environment; set it in the shell that runs mp-test.ps1, then restart the game");
        if (string.IsNullOrWhiteSpace(localAppData))
            return ActionGateDecision.Disabled("LOCALAPPDATA is unknown, so the mp-test mirror cannot be located");

        string mirror, exe;
        try
        {
            // GetFullPath folds '..' and '/' so a crafted path cannot climb out of the mirror
            mirror = Path.TrimEndingDirectorySeparator(Path.GetFullPath(MirrorDir(localAppData)));
            exe = string.IsNullOrWhiteSpace(processPath) ? "" : Path.GetFullPath(processPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ActionGateDecision.Disabled("the game path could not be resolved; actions run only from the mp-test mirror");
        }

        // windows paths are case-insensitive; the trailing separator stops 'game-evil' from matching 'game'
        if (exe.Length == 0 || !exe.StartsWith(mirror + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return ActionGateDecision.Disabled($"the game is not running from the mp-test mirror ({mirror}); actions never run against the Steam install");

        bool stamped;
        try { stamped = fileExists(Path.Combine(mirror, MirrorStampFile)); }
        catch (Exception) { stamped = false; }
        if (!stamped)
            return ActionGateDecision.Disabled($"{mirror} has no {MirrorStampFile} marker; rebuild the mirror with mp-test.ps1 -Prepare");

        return new ActionGateDecision(true, $"{EnvVar}=1 and the game runs from the mp-test mirror");
    }
}
