using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>Result of <c>game_console</c>.</summary>
/// <param name="Instance">Instance that ran the command.</param>
/// <param name="Pid">Its game process id.</param>
/// <param name="Command">The canonical line the game received (e.g. <c>potion FIRE_POTION</c>).</param>
/// <param name="Output">Console output with bbcode tags and control characters removed.</param>
public sealed record GameConsoleResult(string Instance, int Pid, string Command, string Output);

/// <summary>
/// Validates a console line against <see cref="ConsoleCommandPolicy"/> before any connection, locates the bridge,
/// posts it to <c>/console</c> and checks the answer. A game-side refusal (success false) becomes
/// <see cref="GameActionErrors.CommandRejected"/> with the game's message.
/// </summary>
/// <param name="locator">Discovery and instance selection.</param>
/// <param name="http">Client from <see cref="GameStateService.CreateHttpClient"/>.</param>
public sealed partial class GameConsoleService(BridgeInstanceLocator locator, HttpClient http)
{
    /// <summary>Longest output returned to the client.</summary>
    public const int MaxOutputChars = ConsoleRoute.MaxOutputChars;

    /// <summary>Runs one console command that passes <see cref="ConsoleCommandPolicy"/> in one instance.</summary>
    /// <param name="instance">auto, host, client1..3, solo or a pid.</param>
    /// <param name="command">Console line, e.g. <c>gold 100</c>.</param>
    /// <param name="timeoutMs">Whole-request budget, <see cref="GameStateService.MinTimeoutMs"/>..<see cref="GameStateService.MaxTimeoutMs"/>.</param>
    /// <param name="ct">Caller cancellation.</param>
    /// <exception cref="GameBridgeException">See <see cref="GameBridgeErrors"/> and <see cref="GameActionErrors"/>.</exception>
    public async Task<GameConsoleResult> RunAsync(string instance, string command, int timeoutMs, CancellationToken ct)
    {
        // boundary checks first: a bad argument never touches discovery files or sockets
        if (!ConsoleCommandPolicy.TryParse(command, null, out var cmd, out var error))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, error);
        if (timeoutMs is < GameStateService.MinTimeoutMs or > GameStateService.MaxTimeoutMs)
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, $"timeoutMs must be {GameStateService.MinTimeoutMs}..{GameStateService.MaxTimeoutMs}");

        var record = locator.Select(instance);
        var env = await new BridgeActionClient(http).PostAsync(record, ConsoleRoute.RoutePath, new JsonObject { ["command"] = cmd!.Line }, timeoutMs, ct);

        var where = $"{record.Instance} (pid {record.Pid})";
        // the bridge must echo exactly what was sent; anything else means it ran something else or is broken
        if (env["command"] is not JsonValue c || c.GetValueKind() != JsonValueKind.String || c.GetValue<string>() != cmd.Line)
            throw Invalid($"{where} echoed a different command than '{cmd.Line}'");
        if (env["success"] is not JsonValue s || s.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid($"{where} answered without a boolean success");
        if (env["output"] is not JsonValue o || o.GetValueKind() != JsonValueKind.String)
            throw Invalid($"{where} answered without a string output");

        var output = CleanOutput(o.GetValue<string>());
        if (!s.GetValue<bool>())
            throw new GameBridgeException(GameActionErrors.CommandRejected, $"{where} refused '{cmd.Line}': {BridgeActionClient.Clean(output)}");
        var reported = env["instance"] is JsonValue iv && iv.TryGetValue<string>(out var inst) ? BridgeActionClient.Clean(inst, 32) : record.Instance;
        return new GameConsoleResult(reported, record.Pid, cmd.Line, output);
    }

    /// <summary>Drops bbcode tags such as [gold] and control characters except newline and tab, then caps length.</summary>
    private static string CleanOutput(string raw)
    {
        var text = BbCode().Replace(raw, "");
        var sb = new System.Text.StringBuilder(Math.Min(text.Length, MaxOutputChars));
        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not ('\n' or '\t')) continue;
            if (sb.Length == MaxOutputChars) break;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static GameBridgeException Invalid(string message) => new(GameBridgeErrors.InvalidResponse, message);

    [GeneratedRegex(@"\[/?[a-z_]+(=[^\]\[]{0,32})?\]")]
    private static partial Regex BbCode();
}
