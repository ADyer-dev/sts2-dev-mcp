using System.Net;

namespace Sts2DevBridge.Core;

/// <summary>This game copy's network role.</summary>
public enum NetRole
{
    /// <summary>No lobby or run.</summary>
    None,

    /// <summary>Singleplayer lobby or run.</summary>
    Solo,

    /// <summary>Co-op host (fastmp host).</summary>
    Host,

    /// <summary>Co-op client (fastmp join).</summary>
    Client,
}

/// <summary>One character select lobby slot.</summary>
/// <param name="Id">Network player id.</param>
/// <param name="Character">Chosen character entry, or null.</param>
/// <param name="Ready">The player pressed embark.</param>
/// <param name="Local">This copy controls the player.</param>
public sealed record LobbyPlayerView(ulong Id, string? Character, bool Ready, bool Local);

/// <summary>What the preconditions need from the game, copied on the main thread.</summary>
/// <param name="ScreenTypeName">Class name of the active screen (for error messages).</param>
/// <param name="CharacterSelectOpen">The character select screen is the active screen and has a lobby.</param>
/// <param name="Role">Role from the lobby on character select, from the run otherwise.</param>
/// <param name="RunInProgress">A run exists.</param>
/// <param name="RunAbandoned">The run is already being abandoned.</param>
/// <param name="Characters">Selectable character entries from game data.</param>
/// <param name="LockedCharacters">Entries locked in this profile.</param>
/// <param name="Lobby">Lobby slots; empty outside character select.</param>
public sealed record RunControlView(
    string? ScreenTypeName, bool CharacterSelectOpen, NetRole Role, bool RunInProgress, bool RunAbandoned,
    IReadOnlyList<string> Characters, IReadOnlyList<string> LockedCharacters, IReadOnlyList<LobbyPlayerView> Lobby);

/// <summary>
/// Game adapter for run control. Every member runs on the game's main thread; the bridge mod implements it with
/// game APIs (verified in game only), tests with an in-memory fake.
/// </summary>
public interface IRunControlGame
{
    /// <summary>Copies the state the preconditions need.</summary>
    RunControlView Read();

    /// <summary>Selects a character on the character select screen (unlocked, validated beforehand).</summary>
    void SelectCharacter(string id);

    /// <summary>Sets the lobby seed (host or solo).</summary>
    void SetSeed(string seed);

    /// <summary>Marks the local lobby player ready.</summary>
    void SetReady();

    /// <summary>True when every lobby player is ready and the run is beginning.</summary>
    bool RunStarting();

    /// <summary>Abandons the run in progress (host or solo).</summary>
    void Abandon();

    /// <summary>Asks the game to exit through its normal quit path (saves settings and profile, then ends the main loop).</summary>
    void Quit();
}

/// <summary>Wire error codes of the run route (the gate uses <see cref="ActionGate.DisabledCode"/>, the handler method_not_allowed).</summary>
public static class RunActionErrors
{
    /// <summary>400: malformed or disallowed arguments, or a character id that is not in game data.</summary>
    public const string InvalidArgument = "invalid_argument";

    /// <summary>409: the action does not fit this copy's screen, role or lobby state.</summary>
    public const string InvalidState = "invalid_state";

    /// <summary>503: the main thread did not run the action in time; it may or may not have applied.</summary>
    public const string ActionTimeout = "action_timeout";

    /// <summary>500: a game API threw or the action did not take effect.</summary>
    public const string ActionFailed = "action_failed";
}

/// <summary>A refused or failed action.</summary>
/// <param name="Status">Http status.</param>
/// <param name="Code">One of <see cref="RunActionErrors"/>.</param>
/// <param name="Message">Actionable reason, no game internals.</param>
public sealed record RunActionError(HttpStatusCode Status, string Code, string Message);

/// <summary>A completed action.</summary>
/// <param name="Status">done, started (run is beginning), waiting (host ready, lobby not begun) or quitting (exit follows the response).</param>
/// <param name="Detail">One line for the caller.</param>
public sealed record RunActionOutcome(string Status, string Detail);

/// <summary>Either an outcome or an error.</summary>
/// <param name="Outcome">Set on success.</param>
/// <param name="Error">Set on refusal or failure.</param>
public sealed record RunActionResult(RunActionOutcome? Outcome, RunActionError? Error)
{
    /// <summary>Success.</summary>
    public static RunActionResult Ok(string status, string detail) => new(new RunActionOutcome(status, detail), null);

    /// <summary>Failure.</summary>
    public static RunActionResult Fail(RunActionError error) => new(null, error);
}

/// <summary>
/// Screen, role and lobby preconditions plus the mutation order of each action. Every check runs before the first
/// mutation, so a refused action changes nothing.
/// </summary>
public static class RunControlRules
{
    /// <summary>Returns the first failed precondition, or null when the action may run. Never mutates.</summary>
    public static RunActionError? Check(RunActionRequest req, RunControlView view) => req.Action switch
    {
        RunAction.SelectCharacter => CheckLobby(view, mustBe: null, req.Character, needCharacter: false),
        RunAction.Ready => CheckLobby(view, mustBe: NetRole.Client, null, needCharacter: true),
        RunAction.StartRun => CheckLobby(view, mustBe: NetRole.Host, req.Character, needCharacter: req.Character is null) ?? CheckRemotesReady(view),
        RunAction.AbandonRun => CheckAbandon(view),
        // quit is valid on every screen, role and run state
        RunAction.Quit => null,
        _ => State($"unsupported action {req.Action}"),
    };

    /// <summary>Checks preconditions, then applies the action through <paramref name="game"/>.</summary>
    /// <remarks>Game exceptions propagate; the route turns them into action_failed and logs them.</remarks>
    public static RunActionResult Execute(RunActionRequest req, IRunControlGame game)
    {
        var view = game.Read();
        if (Check(req, view) is { } error) return RunActionResult.Fail(error);
        var local = view.Lobby.FirstOrDefault(p => p.Local);

        switch (req.Action)
        {
            case RunAction.SelectCharacter:
                return Select(game, req.Character!) ?? RunActionResult.Ok("done", $"selected {req.Character}");

            case RunAction.Ready:
                // idempotent: a second ready is a no-op instead of an error so retries are safe
                if (local!.Ready) return RunActionResult.Ok("done", "already ready; the host starts the run with start_run");
                game.SetReady();
                return RunActionResult.Ok("done", "ready; the host starts the run with start_run");

            case RunAction.StartRun:
                if (req.Character is not null && local!.Character != req.Character && Select(game, req.Character) is { } failed) return failed;
                if (req.Seed is not null) game.SetSeed(req.Seed);
                game.SetReady();
                return game.RunStarting()
                    ? RunActionResult.Ok("started", "run is starting; wait for game_state screen == map")
                    : RunActionResult.Ok("waiting", "host is ready but the lobby has not begun (a player may still be connecting); poll game_state, do not call start_run again");

            case RunAction.AbandonRun:
                game.Abandon();
                return RunActionResult.Ok("done", "run abandoned; the game moves to the game over screen and co-op clients are disconnected (relaunch for a new run)");

            case RunAction.Quit:
                // the route calls game.Quit after the response is flushed; doing it here would kill the reply
                return RunActionResult.Ok(QuittingStatus, "the game is exiting; this copy stops answering shortly");

            default:
                return RunActionResult.Fail(State($"unsupported action {req.Action}"));
        }
    }

    /// <summary>Status of a quit outcome: accepted, the exit happens after the response.</summary>
    public const string QuittingStatus = "quitting";

    /// <summary>Selects and confirms the lobby took it; null on success.</summary>
    private static RunActionResult? Select(IRunControlGame game, string id)
    {
        game.SelectCharacter(id);
        var now = game.Read().Lobby.FirstOrDefault(p => p.Local)?.Character;
        return now == id ? null : RunActionResult.Fail(new RunActionError(HttpStatusCode.InternalServerError, RunActionErrors.ActionFailed,
            $"selecting {id} did not apply (lobby shows {now ?? "none"}); see the game log for Sts2DevBridge errors"));
    }

    /// <summary>Character select preconditions shared by select_character, ready and start_run.</summary>
    /// <param name="view">Game view.</param>
    /// <param name="mustBe">Required role (Host also admits Solo), or null for any.</param>
    /// <param name="character">Character to validate, or null.</param>
    /// <param name="needCharacter">The local player must already have a character.</param>
    private static RunActionError? CheckLobby(RunControlView view, NetRole? mustBe, string? character, bool needCharacter)
    {
        if (!view.CharacterSelectOpen)
            return State($"this action needs the character select screen; the current screen is {StateSerializer.ScreenName(view.ScreenTypeName)}");
        if (mustBe == NetRole.Client && view.Role != NetRole.Client)
            return State("ready is for co-op clients; on the host or a solo game use start_run");
        if (mustBe == NetRole.Host && view.Role is not (NetRole.Host or NetRole.Solo))
            return State("only the host or a solo game can start the run; on clients use ready");

        var local = view.Lobby.FirstOrDefault(p => p.Local);
        if (local is null) return State("the lobby has no local player yet; wait for the character select screen to finish loading");

        if (character is not null)
        {
            if (!view.Characters.Contains(character, StringComparer.Ordinal))
                return new RunActionError(HttpStatusCode.BadRequest, RunActionErrors.InvalidArgument,
                    $"unknown character '{character}'; valid: {string.Join(", ", view.Characters)}");
            if (view.LockedCharacters.Contains(character, StringComparer.Ordinal))
                return State($"{character} is locked in this profile; unlock it in the verify seed save or pick another");
        }
        // ready is idempotent and handled in Execute; everything else must happen before embark
        if (local.Ready && mustBe != NetRole.Client)
            return State(mustBe == NetRole.Host
                ? "this copy is already ready (embarked); the run is starting or waiting for players"
                : "this copy is already ready (embarked), so its character is locked in");
        if (needCharacter && local.Character is null) return State("the local player has no character yet; call select_character first");
        return null;
    }

    /// <summary>Host start needs at least one joined client and every remote player ready.</summary>
    private static RunActionError? CheckRemotesReady(RunControlView view)
    {
        if (view.Role != NetRole.Host) return null;
        var remotes = view.Lobby.Where(p => !p.Local).ToList();
        if (remotes.Count == 0) return State("no client has joined the lobby yet; wait for mp-test clients to connect");
        var waiting = remotes.Where(p => !p.Ready).Select(p => p.Id.ToString()).ToList();
        return waiting.Count == 0 ? null
            : State($"players not ready: {string.Join(", ", waiting)}; call game_run ready on each client first");
    }

    /// <summary>Abandon needs a live run on the host or a solo game.</summary>
    private static RunActionError? CheckAbandon(RunControlView view)
    {
        if (!view.RunInProgress) return State($"no run in progress (screen {StateSerializer.ScreenName(view.ScreenTypeName)})");
        if (view.RunAbandoned) return State("the run is already being abandoned");
        if (view.Role is not (NetRole.Host or NetRole.Solo)) return State("only the host or a solo game can abandon a run; clients follow the host");
        return null;
    }

    private static RunActionError State(string message) => new(HttpStatusCode.Conflict, RunActionErrors.InvalidState, message);
}
