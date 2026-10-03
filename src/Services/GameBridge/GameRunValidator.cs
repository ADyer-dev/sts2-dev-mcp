using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Checks the run-specific part of a <c>/run</c> 200 envelope (protocol and pid are checked by
/// <see cref="BridgeActionClient"/>): echoed action, status enum and a clean detail line.
/// </summary>
public static class GameRunValidator
{
    private static readonly HashSet<string> Statuses = ["done", "started", "waiting", "quitting"];

    /// <summary>Validates <paramref name="env"/> against the action it was sent for.</summary>
    /// <exception cref="GameBridgeException">bridge_invalid_response naming the first bad field.</exception>
    public static GameRunResult Validate(JsonObject env, DiscoveryRecord expected, string action)
    {
        if (Str(env["action"], "action") != action) throw Invalid($"bridge answered for action '{BridgeActionClient.Clean(env["action"]?.ToJsonString() ?? "", 40)}', expected '{action}'");
        var status = Str(env["status"], "status");
        if (!Statuses.Contains(status)) throw Invalid($"status '{BridgeActionClient.Clean(status, 40)}' is not done, started, waiting or quitting");
        var detail = BridgeActionClient.Clean(Str(env["detail"], "detail"), 300);
        return new GameRunResult(expected.Instance, expected.Pid, action, status, detail);
    }

    private static string Str(JsonNode? node, string path) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw Invalid($"{path} is missing or not a string");

    private static GameBridgeException Invalid(string why) => new(GameBridgeErrors.InvalidResponse, $"run response outside the contract: {why}");
}
