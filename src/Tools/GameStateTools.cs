using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tools;

/// <summary>
/// Read-only access to a running Slay the Spire 2 copy through the Sts2DevBridge mod (bridge/ in this repo), which
/// serves its state on 127.0.0.1 with a per-process token. The server never starts, ends or changes a game.
/// </summary>
[McpServerToolType]
public static class GameStateTools
{
    // one pooled loopback client for the server's lifetime
    private static readonly HttpClient Http = GameStateService.CreateHttpClient();

    [McpServerTool(Name = "game_state", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "Read the live state of a running Slay the Spire 2 copy that has the Sts2DevBridge mod: screen, run{active,coop,floor}, " +
        "players[]{index,id,character,gold,deck_size,potion_slots,potions[]{id}|null,drawing_color,cursor{tint,tinted},local} and " +
        "ui.<collection>[] values that mods publish on nodes in the sts2_verify group. Each copy (fastmp host, client1..3, or a " +
        "solo game) has its own port; pick one with instance. Read-only. Errors start with a stable code: bridge_unavailable " +
        "(no game or bridge running; install the bridge), bridge_ambiguous, bridge_timeout, bridge_busy (connection cap, retry), " +
        "bridge_capture_failed (retry), bridge_unauthorized, bridge_invalid_response (also a stale bridge protocol: rebuild the bridge), " +
        "invalid_argument.")]
    public static async Task<GameStateResult> GameState(
        [Description("auto (the only running copy), host, client1, client2, client3, solo, or a game pid")] string instance = "auto",
        [Description("Optional dot paths to keep, e.g. [\"screen\",\"run.floor\",\"players\",\"ui.player_panels\"]; omit for everything")] string[]? fields = null,
        [Description("Whole-request timeout in milliseconds, 100-10000; also the bridge's main-thread wait (minus 250 ms)")] int timeoutMs = 2000,
        CancellationToken ct = default)
    {
        try
        {
            return await new GameStateService(BridgeInstanceLocator.Default(), Http).GetAsync(instance, fields, timeoutMs, ct);
        }
        catch (GameBridgeException ex)
        {
            // mcp exceptions are the only ones whose message reaches the client
            throw new McpException(ex.ToMcpMessage());
        }
    }
}
