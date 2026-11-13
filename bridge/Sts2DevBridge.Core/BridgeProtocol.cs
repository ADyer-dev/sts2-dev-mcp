using System.Text.RegularExpressions;

namespace Sts2DevBridge.Core;

/// <summary>
/// Wire constants shared by the in-game bridge and the sts2-dev-mcp server. Bump <see cref="Version"/> on any
/// breaking change to the envelope, the discovery record or the route set; both sides reject a mismatch.
/// </summary>
public static class BridgeProtocol
{
    /// <summary>
    /// Envelope and discovery record version; 2 adds /screenshot, /console and /run; 3 adds fight, power, block and
    /// card to /console; 4 makes /console accept every game command except the four in ConsoleCommandPolicy.DeniedCommands.
    /// </summary>
    public const int Version = 4;

    /// <summary>Request header carrying the per-process secret from the discovery file.</summary>
    public const string TokenHeader = "X-Sts2-Bridge-Token";

    /// <summary>Request header carrying the caller's whole-request budget in ms; the bridge clamps it for its main-thread wait.</summary>
    public const string TimeoutHeader = "X-Sts2-Bridge-Timeout-Ms";

    /// <summary>Smallest main-thread wait the bridge honors.</summary>
    public const int MinCaptureTimeoutMs = 100;

    /// <summary>Largest main-thread wait the bridge honors, matching the server's timeoutMs maximum.</summary>
    public const int MaxCaptureTimeoutMs = 10_000;

    /// <summary>The only route: a read-only state snapshot.</summary>
    public const string StatePath = "/state";

    /// <summary>Overrides the discovery folder (tests, or a sandboxed LOCALAPPDATA).</summary>
    public const string DirEnvVar = "STS2_DEV_BRIDGE_DIR";

    /// <summary>
    /// Folder holding one <c>&lt;pid&gt;.json</c> per running bridge. LOCALAPPDATA is per-user and never roams or
    /// syncs, so the token stays on this machine and readable only by this user.
    /// </summary>
    public static string DiscoveryDir()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DirEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "sts2-dev-bridge", "instances");
    }
}

/// <summary>Derives a stable instance name for a game copy from the switches mp-test.ps1 passes.</summary>
public static partial class InstanceNaming
{
    /// <summary>
    /// <c>--fastmp join --clientId N000</c> is client N, any other <c>--fastmp</c> value is the host, no fastmp is solo.
    /// Client ids outside the mp-test 1000/2000/3000 scheme keep the raw id so they stay distinguishable.
    /// </summary>
    public static string FromArgs(IReadOnlyList<string> args)
    {
        var fast = IndexOf(args, "--fastmp");
        if (fast < 0) return "solo";
        var mode = fast + 1 < args.Count ? args[fast + 1] : "";
        if (!mode.Equals("join", StringComparison.OrdinalIgnoreCase)) return "host";

        var idAt = IndexOf(args, "--clientId");
        if (idAt < 0 || idAt + 1 >= args.Count || !int.TryParse(args[idAt + 1], out var id) || id <= 0) return "client";
        return id % 1000 == 0 && id / 1000 is >= 1 and <= 9 ? $"client{id / 1000}" : $"client-{id}";
    }

    /// <summary>Selectors are <c>auto</c>, an instance name or a pid; anything else is rejected before use.</summary>
    public static bool IsValidSelector(string? selector) => selector is not null && SelectorPattern().IsMatch(selector);

    private static int IndexOf(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    [GeneratedRegex("^[A-Za-z0-9-]{1,32}$")]
    private static partial Regex SelectorPattern();
}
