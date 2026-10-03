using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>Result of <c>game_run</c>.</summary>
/// <param name="Instance">Instance that ran the action.</param>
/// <param name="Pid">Its game process id.</param>
/// <param name="Action">Wire name of the action.</param>
/// <param name="Status">done, started (run is beginning) or waiting (host ready, lobby not begun) or quitting (game is exiting).</param>
/// <param name="Detail">One line from the bridge on what happened or what to wait for.</param>
public sealed record GameRunResult(string Instance, int Pid, string Action, string Status, string Detail);

/// <summary>
/// Validates <c>game_run</c> arguments before any connection, posts them to the bridge's <c>/run</c> route through
/// <see cref="BridgeActionClient"/> (transport and status mapping) and validates the envelope.
/// </summary>
/// <param name="locator">Discovery and instance selection.</param>
/// <param name="http">Client from <see cref="GameStateService.CreateHttpClient"/> (no proxy, no redirects).</param>
public sealed class GameRunService(BridgeInstanceLocator locator, HttpClient http)
{
    /// <summary>Runs one action on one instance.</summary>
    /// <param name="instance">host, client1..3, solo, a pid, or auto.</param>
    /// <param name="action">select_character, ready, start_run, abandon_run or quit.</param>
    /// <param name="character">Character id for select_character (required) or start_run (optional).</param>
    /// <param name="seed">Optional start_run seed.</param>
    /// <param name="timeoutMs">Whole-request budget, <see cref="GameStateService.MinTimeoutMs"/>..<see cref="GameStateService.MaxTimeoutMs"/>.</param>
    /// <param name="ct">Caller cancellation.</param>
    /// <exception cref="GameBridgeException">See <see cref="GameBridgeErrors"/> and <see cref="GameActionErrors"/>.</exception>
    public async Task<GameRunResult> RunAsync(string instance, string action, string? character, string? seed, int timeoutMs, CancellationToken ct)
    {
        if (timeoutMs is < GameStateService.MinTimeoutMs or > GameStateService.MaxTimeoutMs)
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, $"timeoutMs must be {GameStateService.MinTimeoutMs}..{GameStateService.MaxTimeoutMs}");
        if (!RunActionRequest.TryCreate(action, character, seed, out var req, out var error))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, error);

        var record = locator.Select(instance);
        try
        {
            var env = await new BridgeActionClient(http).PostAsync(record, RunActionRoute.RoutePath, req!.ToJson(), timeoutMs, ct);
            return GameRunValidator.Validate(env, record, RunActionRequest.Wire(req.Action));
        }
        // quit tears the process down, so a connection closed after the request was sent means it worked
        catch (GameBridgeException ex) when (req!.Action == RunAction.Quit && ex.ClosedAfterSend)
        {
            return new GameRunResult(record.Instance, record.Pid, RunActionRequest.Wire(req.Action), RunControlRules.QuittingStatus,
                "connection closed after the request; the game is exiting");
        }
    }
}
