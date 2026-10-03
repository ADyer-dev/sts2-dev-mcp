namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Stable error codes for game bridge failures. The tool message starts with <c>&lt;code&gt;: </c> so callers (the
/// verify harness live adapter) can branch on it: <see cref="Unavailable"/> means no live game capability (exit 3).
/// </summary>
public static class GameBridgeErrors
{
    /// <summary>No running bridge matched, or it refused the connection. Install or start the game with the bridge.</summary>
    public const string Unavailable = "bridge_unavailable";

    /// <summary>More than one instance matched the selector.</summary>
    public const string Ambiguous = "bridge_ambiguous";

    /// <summary>The bridge accepted the connection but did not answer in time, or its main thread was busy (503).</summary>
    public const string Timeout = "bridge_timeout";

    /// <summary>The bridge is up but refused or dropped this connection (its 4-connection cap is full); retry shortly.</summary>
    public const string Busy = "bridge_busy";

    /// <summary>The bridge could not read the game state (a game API threw, often during boot or a scene change); retry.</summary>
    public const string CaptureFailed = "bridge_capture_failed";

    /// <summary>The bridge rejected the token: the discovery file is stale or belongs to another process.</summary>
    public const string Unauthorized = "bridge_unauthorized";

    /// <summary>The bridge answered with something outside the contract: a bridge bug or a protocol mismatch.</summary>
    public const string InvalidResponse = "bridge_invalid_response";

    /// <summary>A tool argument was out of range or malformed.</summary>
    public const string InvalidArgument = "invalid_argument";
}

/// <summary>A game bridge failure with a stable <see cref="Code"/> and an actionable message.</summary>
public sealed class GameBridgeException(string code, string message) : Exception(message)
{
    /// <summary>One of <see cref="GameBridgeErrors"/>.</summary>
    public string Code { get; } = code;

    /// <summary>True when the request was sent and the connection then closed before a full answer (the game may have exited).</summary>
    public bool ClosedAfterSend { get; init; }

    /// <summary>Message shape sent to the mcp client: <c>code: message</c>.</summary>
    public string ToMcpMessage() => $"{Code}: {Message}";
}
