using System.Net;
using System.Text.Json.Nodes;

namespace Sts2DevBridge.Core;

/// <summary>
/// <c>POST /run</c> with <c>{"action", "character"?, "seed"?}</c>: run control for verify scenarios.
/// <see cref="BridgeRequestHandler"/> has already checked Host, token and POST. Order here: <see cref="ActionGate"/>,
/// argument validation, then preconditions and mutation on the main thread within <c>wait</c>. No exception escapes
/// into the game and none of its details reach the client.
/// </summary>
/// <param name="gate">Decision from <see cref="ActionGate.FromEnvironment"/>; closed refuses every request.</param>
/// <param name="instance">Instance name echoed in the envelope.</param>
/// <param name="pid">Process id echoed in the envelope.</param>
/// <param name="game">Game adapter, only touched on the main thread.</param>
/// <param name="dispatcher">Marshals work to the main thread.</param>
/// <param name="onError">Optional logger for unexpected game failures.</param>
/// <param name="quitDelay">Pause between answering <c>quit</c> and asking the game to exit, so the reply is flushed first; default 250 ms.</param>
public sealed class RunActionRoute(
    ActionGateDecision gate, string instance, int pid, IRunControlGame game, IMainThreadDispatcher dispatcher, Action<Exception>? onError = null, TimeSpan? quitDelay = null)
    : IBridgeActionRoute
{
    private readonly TimeSpan _quitDelay = quitDelay ?? TimeSpan.FromMilliseconds(250);

    /// <summary>Route path.</summary>
    public const string RoutePath = "/run";

    /// <inheritdoc />
    public string Path => RoutePath;

    /// <inheritdoc />
    public async Task<BridgeResponse> HandleAsync(string body, TimeSpan wait, CancellationToken ct)
    {
        if (!gate.Allowed) return BridgeErrors.Of(HttpStatusCode.Forbidden, ActionGate.DisabledCode, gate.Reason);
        if (!RunActionRequest.TryParseJson(body, out var action, out var bad))
            return BridgeErrors.Of(HttpStatusCode.BadRequest, RunActionErrors.InvalidArgument, bad);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        RunActionResult result;
        try
        {
            result = await dispatcher.InvokeAsync(() => RunControlRules.Execute(action!, game), cts.Token).WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
            // cancelling makes the dispatcher skip the work if it has not started; once started it runs to the end
            cts.Cancel();
            return BridgeErrors.Of(HttpStatusCode.ServiceUnavailable, RunActionErrors.ActionTimeout,
                $"the game main thread did not run the action within {wait.TotalMilliseconds:0}ms; it may or may not have applied, check game_state");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            onError?.Invoke(ex);
            return BridgeErrors.Of(HttpStatusCode.InternalServerError, RunActionErrors.ActionFailed, "the game rejected the action; see the game log for Sts2DevBridge errors");
        }

        if (result.Error is { } err) return BridgeErrors.Of(err.Status, err.Code, err.Message);
        if (action!.Action == RunAction.Quit) _ = QuitAfterReplyAsync();
        var envelope = new JsonObject
        {
            ["protocol"] = BridgeProtocol.Version,
            ["instance"] = instance,
            ["pid"] = pid,
            ["action"] = RunActionRequest.Wire(action!.Action),
            ["status"] = result.Outcome!.Status,
            ["detail"] = result.Outcome.Detail,
        };
        return new BridgeResponse(HttpStatusCode.OK, envelope.ToJsonString());
    }

    /// <summary>
    /// Fire and forget: waits so the listener can flush the quitting reply, then asks the game to exit on the main
    /// thread. Failures are logged, never thrown (the caller is already gone).
    /// </summary>
    private async Task QuitAfterReplyAsync()
    {
        try
        {
            await Task.Delay(_quitDelay);
            await dispatcher.InvokeAsync(() => { game.Quit(); return 0; }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
    }
}
