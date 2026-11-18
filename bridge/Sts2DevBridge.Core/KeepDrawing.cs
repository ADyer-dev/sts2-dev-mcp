namespace Sts2DevBridge.Core;

/// <summary>
/// Decides whether the bridge keeps the game window drawing for unattended test runs. Godot stops rendering a
/// minimized window, so a screenshot of it is empty (<c>viewport_empty</c>); an unfocused, covered or off-screen
/// window keeps drawing. When enabled, the game side disables the root window's minimize button at startup and,
/// if the window is minimized anyway (Win+M, Win+D), restores it without activating it before refusing a screenshot.
/// Follows the <see cref="ActionGate"/> decision exactly, so only mp-test mirror copies started with the opt-in
/// qualify and the Steam install never does.
/// </summary>
public static class KeepDrawing
{
    /// <summary>Detail of the <c>viewport_empty</c> answer after the bridge restored a minimized window.</summary>
    public const string RestoredMessage =
        "the game window was minimized, so it drew nothing; the bridge restored it without focus, retry in a second";

    /// <summary>True when the window guard should run.</summary>
    /// <param name="gate">The bridge's action gate decision.</param>
    public static bool IsEnabled(ActionGateDecision gate) => gate.Allowed;

    /// <summary>The single log line written at bridge start.</summary>
    /// <param name="modId">Prefix for the line (the bridge's manifest id).</param>
    /// <param name="gate">The bridge's action gate decision.</param>
    public static string LogLine(string modId, ActionGateDecision gate) =>
        IsEnabled(gate)
            ? $"{modId} keep-drawing ENABLED: minimize disabled, a minimized window is restored without focus before a screenshot"
            : $"{modId} keep-drawing disabled: {gate.Reason}";
}
