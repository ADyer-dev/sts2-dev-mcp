using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Finds running bridges through their discovery files and picks one by selector: <c>auto</c> (the only one),
/// an instance name (host, client1..3, solo) or a pid. Files whose process is dead, inaccessible or started at a
/// different time than the file says (pid reuse) are ignored, never deleted: the bridge owns its folder.
/// </summary>
/// <param name="dir">Discovery folder, normally <see cref="BridgeProtocol.DiscoveryDir"/>.</param>
/// <param name="startUtc">Process start time probe (null = dead or inaccessible); injectable for tests.</param>
public sealed class BridgeInstanceLocator(string dir, Func<int, DateTime?> startUtc)
{
    /// <summary>One-line install hint repeated in every unavailable error.</summary>
    public const string InstallHint =
        "install the Sts2DevBridge mod (sts2-dev-mcp/bridge, see docs/game-state.md) into the game's or the mp-test mirror's mods folder, then start the game";

    /// <summary>Locator over the default folder with a real process probe.</summary>
    public static BridgeInstanceLocator Default() => new(BridgeProtocol.DiscoveryDir(), DiscoveryFile.ProcessStartUtc);

    /// <summary>Records of live processes (matching start time) of any protocol version.</summary>
    private List<DiscoveryRecord> LiveAnyProtocol() =>
        DiscoveryFile.ReadAll(dir, out _).Where(r => DiscoveryFile.Matches(r, startUtc(r.Pid))).OrderBy(r => r.Instance).ThenBy(r => r.Pid).ToList();

    /// <summary>Records of live processes speaking this protocol version.</summary>
    public IReadOnlyList<DiscoveryRecord> Live() => LiveAnyProtocol().Where(r => r.Protocol == BridgeProtocol.Version).ToList();

    /// <summary>Resolves a selector to exactly one live instance.</summary>
    /// <exception cref="GameBridgeException">invalid_argument, bridge_unavailable or bridge_ambiguous.</exception>
    public DiscoveryRecord Select(string selector)
    {
        if (!InstanceNaming.IsValidSelector(selector))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, "instance must be auto, host, client1..client3, solo or a pid");

        var all = LiveAnyProtocol();
        var live = all.Where(r => r.Protocol == BridgeProtocol.Version).ToList();
        if (live.Count == 0 && all.Count > 0)
            throw new GameBridgeException(GameBridgeErrors.InvalidResponse,
                $"running bridge speaks protocol {all[0].Protocol}, this server expects {BridgeProtocol.Version}; rebuild and redeploy the bridge from the same sts2-dev-mcp checkout");
        if (live.Count == 0)
            throw new GameBridgeException(GameBridgeErrors.Unavailable, $"no game with the bridge is running (looked in {dir}); {InstallHint}");

        var running = string.Join(", ", live.Select(r => $"{r.Instance} (pid {r.Pid})"));
        List<DiscoveryRecord> matches = selector.Equals("auto", StringComparison.OrdinalIgnoreCase) ? [.. live]
            : int.TryParse(selector, out var pid) ? live.Where(r => r.Pid == pid).ToList()
            : live.Where(r => r.Instance.Equals(selector, StringComparison.OrdinalIgnoreCase)).ToList();

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new GameBridgeException(GameBridgeErrors.Unavailable, $"no running instance matches '{selector}'; running: {running}"),
            _ => throw new GameBridgeException(GameBridgeErrors.Ambiguous, $"'{selector}' matches several instances: {running}; pass an instance name or a pid"),
        };
    }
}
