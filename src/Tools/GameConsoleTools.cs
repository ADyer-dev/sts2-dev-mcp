using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tools;

/// <summary>
/// Runs dev-console commands (every game command except the four in ConsoleCommandPolicy.DeniedCommands) in a
/// running Slay the Spire 2 copy through the Sts2DevBridge mod. The
/// bridge only accepts them when the game was started from the mp-test mirror with STS2_BRIDGE_ALLOW_ACTIONS=1.
/// </summary>
[McpServerToolType]
public static class GameConsoleTools
{
    // one pooled loopback client for the server's lifetime
    private static readonly HttpClient Http = GameStateService.CreateHttpClient();

    [McpServerTool(Name = "game_console", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
        "Run one dev-console command in a running Slay the Spire 2 copy that has the Sts2DevBridge mod, as that copy's local " +
        "player, and return the console output. Every game command is allowed except sentry, cloud, leaderboard and " +
        "achievement (their effect leaves the local copy). Strictly checked forms: gold <-9999..9999> (adds gold), " +
        "potion <POTION_ID> (procures a potion), fight <ENCOUNTER_ID> (enters that combat; needs a run), " +
        "power <POWER_ID> <-99..99> <target 0..15> (applies a power to the creature at that index), " +
        "block <0..999> [target 0..15] (adds block; default the local player), " +
        "card <CARD_ID> [Hand|Draw|Discard|Exhaust] (adds a card; default Hand), help [command]; their ids are upper snake " +
        "case (no '-') and are checked against the game catalog. " +
        "Other common forms: damage <amount> [target] (no target = every enemy; needs combat), " +
        "heal <amount> [ally-index] (no index = the local player; an index needs combat), " +
        "relic [add|remove] <RELIC_ID> (default add; the id is matched exactly, then by prefix, then by substring), " +
        "kill [enemy-index|all] (no arg = the first enemy), win [run], die, unlock <type>, energy <n>, draw [n], " +
        "upgrade [hand-index], remove_card <CARD_ID> [pile], room <id>, event <id>, act <n|id>; help lists the rest. " +
        "Target indexes are global, not relative to the caller: power, block and damage index CombatState.Creatures " +
        "(the player side, players in lobby order, then enemies); heal indexes CombatState.Allies, the player-side part of " +
        "that same list, so a player's heal index equals its damage index; kill indexes CombatState.Enemies only, so " +
        "kill 0 is the first enemy. Other commands take at most 8 args of A-Z a-z 0-9 _ . : + - " +
        "and the game reports their usage errors. card, power, block, draw, upgrade and heal with an index need a combat " +
        "in progress. " +
        "Mutating: only works when the game was launched from the mp-test mirror with STS2_BRIDGE_ALLOW_ACTIONS=1. " +
        "In co-op, networked commands are queued to all peers and reported as success before they run; the effect lands " +
        "shortly after, so confirm with game_state. " +
        "Errors start with a stable code: bridge_actions_disabled (gate closed; message says why), invalid_argument, " +
        "bridge_command_rejected (the game refused, e.g. no run), bridge_command_failed, bridge_unavailable, bridge_ambiguous, " +
        "bridge_timeout (may or may not have run), bridge_busy, bridge_unauthorized, bridge_invalid_response.")]
    public static async Task<GameConsoleResult> GameConsole(
        [Description("Console line, e.g. \"gold 100\", \"fight AXEBOTS_NORMAL\", \"power STRENGTH_POWER 2 0\", \"block 10\", \"card STRIKE_IRONCLAD Hand\", \"damage 10 1\", \"heal 10\", \"relic BURNING_BLOOD\",\"help\"")] string command,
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
