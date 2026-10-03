namespace Sts2DevBridge.Core;

/// <summary>
/// Decides whether the bridge reports every unlock (characters, epochs, ancients, cards, relics, potions) for the
/// local player. It follows the <see cref="ActionGate"/> decision exactly, so only mp-test mirror copies started
/// with the opt-in ever qualify and the Steam install never does. Decided once at bridge start; the game-side
/// patch never writes the progress save; it changes only the in-memory unlock state the game derives from it, so
/// run saves made in the mirror carry the derived unlock state.
/// </summary>
public static class UnlockAll
{
    /// <summary>True when the patch should report everything unlocked.</summary>
    /// <param name="gate">The bridge's action gate decision.</param>
    public static bool IsEnabled(ActionGateDecision gate) => gate.Allowed;

    /// <summary>The single log line written at bridge start.</summary>
    /// <param name="modId">Prefix for the line (the bridge's manifest id).</param>
    /// <param name="gate">The bridge's action gate decision.</param>
    public static string LogLine(string modId, ActionGateDecision gate) =>
        IsEnabled(gate)
            ? $"{modId} unlock-all ENABLED (action gate open)"
            : $"{modId} unlock-all disabled: {gate.Reason}";
}
