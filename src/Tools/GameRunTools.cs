using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tools;

/// <summary>
/// Run control for verify scenarios through the Sts2DevBridge mod: character select, embark and abandon. The bridge
/// refuses every action unless that game copy runs from the mp-test mirror with STS2_BRIDGE_ALLOW_ACTIONS=1.
/// </summary>
[McpServerToolType]
public static class GameRunTools
{
    // one pooled loopback client for the server's lifetime (same settings as game_state)
    private static readonly HttpClient Http = GameStateService.CreateHttpClient();

    /// <summary>MCP entry point for <c>game_run</c>; orchestration only, rules live in <see cref="GameRunService"/>.</summary>
    [McpServerTool(Name = "game_run", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
        "Control the run of one Slay the Spire 2 copy that has the Sts2DevBridge mod, for co-op verify tests. Actions: " +
        "select_character {character} (character select screen, any copy), ready (co-op client embarks), " +
        "start_run {character?, seed?} (host or solo embarks; in co-op every client must be ready first; the run begins when all are ready, " +
        "then poll game_state until screen == map), abandon_run (host or solo, in a run; ends on the game over screen and disconnects clients), quit (any screen; the game saves and exits, status quitting; relaunch to use that copy again). " +
        "Only works when the game runs from the mp-test mirror (%LOCALAPPDATA%\\sts2-mp-test\\game) with STS2_BRIDGE_ALLOW_ACTIONS=1. " +
        "Errors start with a stable code: bridge_actions_disabled (gate closed), bridge_invalid_state (wrong screen, role or lobby state; " +
        "message says what to do), bridge_command_failed (a game API threw), bridge_unavailable, bridge_ambiguous, bridge_timeout (may or may not have applied), " +
        "bridge_busy, bridge_unauthorized, bridge_invalid_response (also a bridge too old for game_run), invalid_argument.")]
    public static async Task<GameRunResult> GameRun(
        [Description("select_character, ready, start_run, abandon_run or quit")] string action,
        [Description("Which copy: host, client1, client2, client3, solo, a game pid, or auto (only when exactly one copy runs)")] string instance,
        [Description("Character id such as IRONCLAD, SILENT, DEFECT, NECROBINDER, REGENT; required for select_character, optional for start_run")] string? character = null,
        [Description("Optional run seed for start_run, 1-20 letters or digits")] string? seed = null,
        [Description("Whole-request timeout in milliseconds, 100-10000; also the bridge's main-thread wait (minus 250 ms)")] int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        try
        {
            return await new GameRunService(BridgeInstanceLocator.Default(), Http).RunAsync(instance, action, character, seed, timeoutMs, ct);
        }
        catch (GameBridgeException ex)
        {
            // mcp exceptions are the only ones whose message reaches the client
            throw new McpException(ex.ToMcpMessage());
        }
    }
}
