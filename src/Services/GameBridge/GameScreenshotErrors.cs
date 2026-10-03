namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Error codes only <c>game_screenshot</c> raises, on top of <see cref="GameBridgeErrors"/>. Kept apart so other
/// game tools can extend the shared list without touching this one.
/// </summary>
public static class GameScreenshotErrors
{
    /// <summary>The viewport has no pixels (window minimized or still booting). Retryable.</summary>
    public const string ViewportEmpty = "bridge_viewport_empty";

    /// <summary>The node selector matched nothing usable on the current screen (missing, not a Control, hidden). Retryable.</summary>
    public const string NodeNotFound = "bridge_node_not_found";

    /// <summary>Viewport or png over the size caps; crop to a smaller region or shrink the window.</summary>
    public const string TooLarge = "bridge_too_large";

    /// <summary>The png could not be written to the screenshot folder.</summary>
    public const string SaveFailed = "screenshot_save_failed";
}
