namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Error codes specific to state-mutating bridge routes, used alongside <see cref="GameBridgeErrors"/>. Harness exit
/// mapping (docs/game-state.md): <see cref="ActionsDisabled"/> 3 (no action capability), the others 1.
/// </summary>
public static class GameActionErrors
{
    /// <summary>
    /// The bridge refused because the gate is closed: the game lacks STS2_BRIDGE_ALLOW_ACTIONS=1 or does not run from
    /// the mp-test mirror. The message carries the bridge's reason.
    /// </summary>
    public const string ActionsDisabled = "bridge_actions_disabled";

    /// <summary>The game ran the command and reported failure (e.g. no run in progress); the message is the game's.</summary>
    public const string CommandRejected = "bridge_command_rejected";

    /// <summary>The command threw inside the game (bridge 500); details are only in the game log.</summary>
    public const string CommandFailed = "bridge_command_failed";

    /// <summary>The action does not fit the copy's screen, role or lobby (bridge 409 invalid_state); the message says what to do first.</summary>
    public const string InvalidState = "bridge_invalid_state";
}
