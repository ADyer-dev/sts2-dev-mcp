using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sts2DevBridge.Core;

/// <summary>What the game console answered for one line.</summary>
/// <param name="Success">The game's CmdResult.success.</param>
/// <param name="Output">The game's CmdResult.msg (may contain bbcode such as [gold]).</param>
public sealed record ConsoleOutcome(bool Success, string Output);

/// <summary>
/// <c>POST /console</c> with <c>{"command":"gold 100"}</c>: gate check, <see cref="ConsoleCommandPolicy"/> validation, optional id check
/// against the game catalog for the command's <see cref="IdKind"/>, then one console line on the main thread within
/// the request's budget.
/// Answers 200 <c>{protocol,instance,pid,command,success,output}</c>, 403 actions_disabled, 400 invalid_argument,
/// 503 capture_timeout (the command may or may not have run) or 500 command_failed (details only in the game log).
/// </summary>
/// <param name="gate">Decision from <see cref="ActionGate"/>, evaluated once at bridge start.</param>
/// <param name="instance">Instance name echoed in the response.</param>
/// <param name="pid">Process id echoed in the response.</param>
/// <param name="run">Runs one canonical line on the main thread (game side: the dev console).</param>
/// <param name="knownIds">Game ids for one catalog kind, or null when that catalog is not loaded yet (the game then reports unknown ids itself).</param>
/// <param name="onError">Logger for unexpected failures.</param>
public sealed class ConsoleRoute(
    ActionGateDecision gate, string instance, int pid,
    Func<string, CancellationToken, Task<ConsoleOutcome>> run,
    Func<IdKind, CancellationToken, Task<IReadOnlySet<string>?>>? knownIds = null,
    Action<Exception>? onError = null) : IBridgeActionRoute
{
    /// <summary>Request path.</summary>
    public const string RoutePath = "/console";

    /// <summary>Error code when the game command threw.</summary>
    public const string CommandFailedCode = "command_failed";

    /// <summary>Error code when the gate is closed (same as <see cref="ActionGate.DisabledCode"/>).</summary>
    public const string ActionsDisabledCode = ActionGate.DisabledCode;

    /// <summary>Longest output returned; help lists every command and stays well under this.</summary>
    public const int MaxOutputChars = 8192;

    /// <inheritdoc />
    public string Path => RoutePath;

    /// <inheritdoc />
    public async Task<BridgeResponse> HandleAsync(string body, TimeSpan wait, CancellationToken ct)
    {
        if (!gate.Allowed) return BridgeErrors.Of(HttpStatusCode.Forbidden, ActionsDisabledCode, gate.Reason);
        if (!TryReadCommand(body, out var line, out var bodyError)) return Invalid(bodyError);
        if (!ConsoleCommandPolicy.TryParse(line, null, out var cmd, out var error)) return Invalid(error);

        // one budget covers the catalog lookup and the command, both of which need the main thread
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(wait);
        try
        {
            // fetch only the catalog this command's id belongs to, then re-validate against it
            if (ConsoleCommandPolicy.IdKindOf(cmd!.Name) is { } kind && knownIds is not null)
            {
                var ids = await knownIds(kind, budget.Token).WaitAsync(budget.Token);
                if (ids is not null && !ConsoleCommandPolicy.TryParse(line, (k, id) => k == kind && ids.Contains(id), out cmd, out error)) return Invalid(error);
            }
            var outcome = await run(cmd!.Line, budget.Token).WaitAsync(budget.Token);
            var output = outcome.Output ?? "";
            return new BridgeResponse(HttpStatusCode.OK, new JsonObject
            {
                ["protocol"] = BridgeProtocol.Version,
                ["instance"] = instance,
                ["pid"] = pid,
                ["command"] = cmd.Line,
                ["success"] = outcome.Success,
                ["output"] = output.Length > MaxOutputChars ? output[..MaxOutputChars] : output,
            }.ToJsonString());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return BridgeErrors.Of(HttpStatusCode.ServiceUnavailable, "capture_timeout",
                $"the game main thread did not answer within {wait.TotalMilliseconds:0}ms; the command may or may not have run, check game_state before retrying");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onError?.Invoke(ex);
            return BridgeErrors.Of(HttpStatusCode.InternalServerError, CommandFailedCode, "the console command threw; see the game log for Sts2DevBridge errors");
        }
    }

    /// <summary>Body must be exactly <c>{"command": string}</c>; extra keys are refused so typos never pass silently.</summary>
    private static bool TryReadCommand(string body, out string line, out string error)
    {
        line = "";
        error = "body must be json {\"command\": \"<console line>\"}";
        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch (JsonException) { return false; }
        if (root is not JsonObject obj || obj.Count != 1 || obj["command"] is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return false;
        line = v.GetValue<string>();
        return true;
    }

    private static BridgeResponse Invalid(string message) => BridgeErrors.Of(HttpStatusCode.BadRequest, "invalid_argument", message);
}
