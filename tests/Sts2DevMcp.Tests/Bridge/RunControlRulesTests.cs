using System.Net;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>in-memory game behind <see cref="IRunControlGame"/>; records every mutation in order.</summary>
internal sealed class FakeRunGame : IRunControlGame
{
    public string? Screen { get; set; } = "NCharacterSelectScreen";
    public bool CharacterSelectOpen { get; set; } = true;
    public NetRole Role { get; set; } = NetRole.Host;
    public bool RunInProgress { get; set; }
    public bool RunAbandoned { get; set; }
    public List<string> Characters { get; } = ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT"];
    public List<string> Locked { get; } = [];
    public List<LobbyPlayerView> Lobby { get; } = [new(1, "IRONCLAD", false, true), new(1000, "SILENT", true, false)];
    public bool StartsOnReady { get; set; } = true;
    public bool IgnoreSelect { get; set; }
    public Exception? ThrowOn { get; set; }
    public List<string> Calls { get; } = [];

    public RunControlView Read() => new(Screen, CharacterSelectOpen, Role, RunInProgress, RunAbandoned, Characters, Locked, Lobby.ToList());

    private void Local(Func<LobbyPlayerView, LobbyPlayerView> change)
    {
        var i = Lobby.FindIndex(p => p.Local);
        Lobby[i] = change(Lobby[i]);
    }

    public void SelectCharacter(string id)
    {
        Calls.Add($"select:{id}");
        if (ThrowOn is not null) throw ThrowOn;
        if (!IgnoreSelect) Local(p => p with { Character = id });
    }

    public void SetSeed(string seed) => Calls.Add($"seed:{seed}");

    public void SetReady()
    {
        Calls.Add("ready");
        Local(p => p with { Ready = true });
    }

    public bool RunStarting() => StartsOnReady;

    public void Quit() => Calls.Add("quit");

    public void Abandon()
    {
        Calls.Add("abandon");
        RunAbandoned = true;
    }
}

/// <summary>screen and role preconditions plus the mutation order of each run action.</summary>
public class RunControlRulesTests
{
    private static RunActionRequest Req(string action, string? character = null, string? seed = null)
    {
        Assert.True(RunActionRequest.TryCreate(action, character, seed, out var r, out var err), err);
        return r!;
    }

    private static FakeRunGame InRun(NetRole role) => new()
    {
        Screen = "NMapScreen", CharacterSelectOpen = false, Role = role, RunInProgress = true,
    };

    private static void AssertError(RunActionResult result, HttpStatusCode status, string code, string? contains = null)
    {
        Assert.NotNull(result.Error);
        Assert.Equal(status, result.Error!.Status);
        Assert.Equal(code, result.Error.Code);
        if (contains is not null) Assert.Contains(contains, result.Error.Message);
    }

    [Fact]
    public void Select_character_selects_and_verifies()
    {
        var game = new FakeRunGame();
        var result = RunControlRules.Execute(Req("select_character", "DEFECT"), game);
        Assert.Null(result.Error);
        Assert.Equal("done", result.Outcome!.Status);
        Assert.Equal(["select:DEFECT"], game.Calls);
    }

    [Fact]
    public void Select_character_reports_a_selection_that_did_not_apply()
    {
        var game = new FakeRunGame { IgnoreSelect = true };
        AssertError(RunControlRules.Execute(Req("select_character", "DEFECT"), game), HttpStatusCode.InternalServerError, RunActionErrors.ActionFailed);
    }

    [Fact]
    public void Select_character_outside_character_select_is_invalid_state_naming_the_screen()
    {
        var game = InRun(NetRole.Host);
        AssertError(RunControlRules.Execute(Req("select_character", "DEFECT"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "map");
        Assert.Empty(game.Calls);
    }

    [Fact]
    public void Unknown_character_is_rejected_against_game_data()
    {
        var game = new FakeRunGame();
        AssertError(RunControlRules.Execute(Req("select_character", "WATCHER"), game), HttpStatusCode.BadRequest, RunActionErrors.InvalidArgument, "IRONCLAD");
        Assert.Empty(game.Calls);
    }

    [Fact]
    public void Locked_character_is_invalid_state()
    {
        var game = new FakeRunGame();
        game.Locked.Add("REGENT");
        AssertError(RunControlRules.Execute(Req("select_character", "REGENT"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "locked");
        Assert.Empty(game.Calls);
    }

    [Fact]
    public void Select_after_ready_is_invalid_state()
    {
        var game = new FakeRunGame { Role = NetRole.Client };
        game.Lobby[0] = game.Lobby[0] with { Ready = true };
        AssertError(RunControlRules.Execute(Req("select_character", "DEFECT"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "ready");
    }

    [Fact]
    public void Missing_local_lobby_player_is_invalid_state()
    {
        var game = new FakeRunGame();
        game.Lobby.Clear();
        AssertError(RunControlRules.Execute(Req("select_character", "DEFECT"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "lobby");
    }

    [Fact]
    public void Ready_on_a_client_sets_ready()
    {
        var game = new FakeRunGame { Role = NetRole.Client };
        var result = RunControlRules.Execute(Req("ready"), game);
        Assert.Equal("done", result.Outcome!.Status);
        Assert.Equal(["ready"], game.Calls);
    }

    [Fact]
    public void Ready_twice_is_idempotent()
    {
        var game = new FakeRunGame { Role = NetRole.Client };
        game.Lobby[0] = game.Lobby[0] with { Ready = true };
        var result = RunControlRules.Execute(Req("ready"), game);
        Assert.Equal("done", result.Outcome!.Status);
        Assert.Contains("already", result.Outcome.Detail);
        Assert.Empty(game.Calls);
    }

    [Theory]
    [InlineData(NetRole.Host)]
    [InlineData(NetRole.Solo)]
    public void Ready_on_host_or_solo_points_to_start_run(NetRole role)
    {
        var game = new FakeRunGame { Role = role };
        AssertError(RunControlRules.Execute(Req("ready"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "start_run");
    }

    [Fact]
    public void Ready_without_a_character_is_invalid_state()
    {
        var game = new FakeRunGame { Role = NetRole.Client };
        game.Lobby[0] = game.Lobby[0] with { Character = null };
        AssertError(RunControlRules.Execute(Req("ready"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "character");
    }

    [Fact]
    public void Start_run_selects_seeds_then_readies_in_order()
    {
        var game = new FakeRunGame();
        var result = RunControlRules.Execute(Req("start_run", "SILENT", "SEED1"), game);
        Assert.Equal("started", result.Outcome!.Status);
        Assert.Equal(["select:SILENT", "seed:SEED1", "ready"], game.Calls);
    }

    [Fact]
    public void Start_run_skips_select_when_character_already_chosen()
    {
        var game = new FakeRunGame();
        RunControlRules.Execute(Req("start_run", "IRONCLAD"), game);
        Assert.Equal(["ready"], game.Calls);
    }

    [Fact]
    public void Start_run_reports_waiting_when_the_lobby_does_not_begin()
    {
        var game = new FakeRunGame { StartsOnReady = false };
        Assert.Equal("waiting", RunControlRules.Execute(Req("start_run"), game).Outcome!.Status);
    }

    [Fact]
    public void Start_run_on_solo_needs_no_clients()
    {
        var game = new FakeRunGame { Role = NetRole.Solo };
        game.Lobby.RemoveAt(1);
        Assert.Equal("started", RunControlRules.Execute(Req("start_run"), game).Outcome!.Status);
    }

    [Fact]
    public void Start_run_on_a_client_is_invalid_state()
    {
        var game = new FakeRunGame { Role = NetRole.Client };
        AssertError(RunControlRules.Execute(Req("start_run"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "ready");
        Assert.Empty(game.Calls);
    }

    [Fact]
    public void Start_run_without_joined_clients_is_invalid_state()
    {
        var game = new FakeRunGame();
        game.Lobby.RemoveAt(1);
        AssertError(RunControlRules.Execute(Req("start_run"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "joined");
    }

    [Fact]
    public void Start_run_names_unready_players_and_mutates_nothing()
    {
        var game = new FakeRunGame();
        game.Lobby.Add(new LobbyPlayerView(2000, "DEFECT", false, false));
        AssertError(RunControlRules.Execute(Req("start_run", "SILENT", "S1"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "2000");
        Assert.Empty(game.Calls);
    }

    [Fact]
    public void Start_run_twice_is_invalid_state()
    {
        var game = new FakeRunGame();
        game.Lobby[0] = game.Lobby[0] with { Ready = true };
        AssertError(RunControlRules.Execute(Req("start_run"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "already");
    }

    [Fact]
    public void Start_run_validates_its_character_before_mutating()
    {
        var game = new FakeRunGame();
        game.Locked.Add("REGENT");
        AssertError(RunControlRules.Execute(Req("start_run", "REGENT", "S1"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "locked");
        Assert.Empty(game.Calls);
    }

    [Theory]
    [InlineData(NetRole.Host)]
    [InlineData(NetRole.Solo)]
    public void Abandon_run_abandons_on_host_or_solo(NetRole role)
    {
        var game = InRun(role);
        var result = RunControlRules.Execute(Req("abandon_run"), game);
        Assert.Equal("done", result.Outcome!.Status);
        Assert.Equal(["abandon"], game.Calls);
    }

    [Fact]
    public void Abandon_run_on_a_client_is_invalid_state()
    {
        AssertError(RunControlRules.Execute(Req("abandon_run"), InRun(NetRole.Client)), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "host");
    }

    [Fact]
    public void Abandon_run_without_a_run_is_invalid_state()
    {
        AssertError(RunControlRules.Execute(Req("abandon_run"), new FakeRunGame()), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "no run");
    }

    [Fact]
    public void Abandon_run_twice_is_invalid_state()
    {
        var game = InRun(NetRole.Host);
        game.RunAbandoned = true;
        AssertError(RunControlRules.Execute(Req("abandon_run"), game), HttpStatusCode.Conflict, RunActionErrors.InvalidState, "already");
    }

    [Fact]
    public void Check_is_pure()
    {
        var game = new FakeRunGame();
        Assert.Null(RunControlRules.Check(Req("start_run"), game.Read()));
        Assert.Empty(game.Calls);
    }
}
