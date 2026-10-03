using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tools;

/// <summary>
/// Runs allowlisted dev-console commands in a running Slay the Spire 2 copy through the Sts2DevBridge mod. The
/// bridge only accepts them when the game was started from the mp-test mirror with STS2_BRIDGE_ALLOW_ACTIONS=1.
/// </summary>
[McpServerToolType]
public static class GameConsoleTools
{
    // one pooled loopback client for the server's lifetime
    private static readonly HttpClient Http = GameStateService.CreateHttpClient();

    [McpServerTool(Name = "game_console", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
        "Run one dev-console command in a running Slay the Spire 2 copy that has the Sts2DevBridge mod, as that copy's local " +
        "player, and return the console output. Allowed: gold <-9999..9999> (adds gold), potion <POTION_ID> (procures a potion), " +
        "fight <ENCOUNTER_ID> (enters that combat; needs a run), power <POWER_ID> <-99..99> <target 0..15> (applies a power " +
        "to the creature at that index), block <0..999> [target 0..15] (adds block; default the local player), " +
        "card <CARD_ID> [Hand|Draw|Discard|Exhaust] (adds a card; default Hand), help [command]. power, block and card need " +
        "a combat in progress. The target index is global, not relative to the caller: allies, players in lobby order, then " +
        "enemies. Ids are upper snake case (letters, digits, underscores; no '-') and are checked against the game catalog; " +
        "nothing else is allowed. " +
        "Mutating: only works when the game was launched from the mp-test mirror with STS2_BRIDGE_ALLOW_ACTIONS=1. " +
        "In co-op, every command except help is queued to all peers; the effect lands shortly after, so confirm with game_state. " +
        "Errors start with a stable code: bridge_actions_disabled (gate closed; message says why), invalid_argument, " +
        "bridge_command_rejected (the game refused, e.g. no run), bridge_command_failed, bridge_unavailable, bridge_ambiguous, " +
        "bridge_timeout (may or may not have run), bridge_busy, bridge_unauthorized, bridge_invalid_response.")]
    public static async Task<GameConsoleResult> GameConsole(
        [Description("Console line, e.g. \"gold 100\", \"fight AXEBOTS_NORMAL\", \"power STRENGTH_POWER 2 0\", \"block 10\", \"card STRIKE_IRONCLAD Hand\", \"help\"")] string command,
        [Description("auto (the only running copy), host, client1, client2, client3, solo, or a game pid")] string instance = "auto",
        [Description("Whole-request timeout in milliseconds, 100-10000; also the bridge's main-thread wait (minus 250 ms)")] int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        try
        {
            return await new GameConsoleService(BridgeInstanceLocator.Default(), Http).RunAsync(instance, command, timeoutMs, ct);
        }
        catch (GameBridgeException ex)
        {
            // mcp exceptions are the only ones whose message reaches the client
            throw new McpException(ex.ToMcpMessage());
        }
    }
}
