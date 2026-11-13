using System.Text.Json.Nodes;
using Sts2DevBridge.Core;
using Sts2DevMcp.Services.GameBridge;
using Sts2DevMcp.Tests.Bridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>
/// game_run end to end over loopback: argument validation, the real bridge server with a fake game behind the run
/// route, and the error-code mapping the verify harness branches on. no game process is involved.
/// </summary>
public sealed class GameRunServiceTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-run-test-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, DateTime> _alive = [];
    private readonly List<IAsyncDisposable> _servers = [];
    private readonly HttpClient _http = GameStateService.CreateHttpClient();

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _servers) await s.DisposeAsync();
        _http.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private GameRunService Service() => new(new BridgeInstanceLocator(_dir, pid => _alive.TryGetValue(pid, out var t) ? t : null), _http);

    /// <summary>starts a real bridge with the run route over a fake game and registers its discovery file.</summary>
    private FakeRunGame StartBridge(int pid = 4242, string instance = "host", FakeRunGame? game = null, string? gate = null)
    {
        game ??= new FakeRunGame();
        var route = new RunActionRoute(gate is null ? new ActionGateDecision(true, "test") : ActionGateDecision.Disabled(gate), instance, pid, game, new InlineDispatcher());
        var server = new BridgeHttpServer(new BridgeRequestHandler("tok", instance, pid,
            _ => Task.FromResult(new GameSnapshot(null, new RunSnapshot(false, false, 0), [], [])), TimeSpan.FromSeconds(1)).Map(route));
        var port = server.Start();
        _servers.Add(server);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: port, instance: instance, token: "tok"));
        _alive[pid] = TestPayloads.Started;
        return game;
    }

    /// <summary>registers a stub server answering one canned response.</summary>
    private void StartStub(string raw, int pid = 4242)
    {
        var stub = new StubHttpServer(raw);
        _servers.Add(stub);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: stub.Port));
        _alive[pid] = TestPayloads.Started;
    }

    private static string Envelope(string action = "start_run", string status = "started", int pid = 4242, string detail = "ok") =>
        new JsonObject { ["protocol"] = BridgeProtocol.Version, ["instance"] = "host", ["pid"] = pid, ["action"] = action, ["status"] = status, ["detail"] = detail }.ToJsonString();

    private async Task<GameBridgeException> Fails(string action = "start_run", string instance = "host", string? character = null, string? seed = null, int timeoutMs = 2000) =>
        await Assert.ThrowsAsync<GameBridgeException>(() => Service().RunAsync(instance, action, character, seed, timeoutMs, CancellationToken.None));

    [Fact]
    public async Task Start_run_reaches_the_game_and_returns_its_outcome()
    {
        var game = StartBridge();
        var result = await Service().RunAsync("host", "start_run", "SILENT", "SEED1", 2000, CancellationToken.None);
        Assert.Equal("host", result.Instance);
        Assert.Equal(4242, result.Pid);
        Assert.Equal("start_run", result.Action);
        Assert.Equal("started", result.Status);
        Assert.Equal(["select:SILENT", "seed:SEED1", "ready"], game.Calls);
    }

    [Fact]
    public async Task Select_character_targets_the_chosen_instance()
    {
        StartBridge(10, "host");
        var client = StartBridge(20, "client1", new FakeRunGame { Role = NetRole.Client });
        var result = await Service().RunAsync("client1", "select_character", "DEFECT", null, 2000, CancellationToken.None);
        Assert.Equal("client1", result.Instance);
        Assert.Equal(["select:DEFECT"], client.Calls);
    }

    [Theory]
    [InlineData("explode", null, null, 2000)]
    [InlineData("select_character", null, null, 2000)]
    [InlineData("select_character", "bad id", null, 2000)]
    [InlineData("ready", null, "SEED", 2000)]
    [InlineData("start_run", null, null, 50)]
    [InlineData("start_run", null, null, 10_001)]
    public async Task Bad_arguments_fail_before_any_connection(string action, string? character, string? seed, int timeoutMs)
    {
        // no bridge registered: an argument error must win over bridge_unavailable
        var ex = await Fails(action, character: character, seed: seed, timeoutMs: timeoutMs);
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task Bad_instance_selector_is_invalid_argument()
    {
        var ex = await Fails(instance: "host;rm");
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task No_bridge_is_unavailable()
    {
        Assert.Equal(GameBridgeErrors.Unavailable, (await Fails()).Code);
    }

    [Fact]
    public async Task Closed_gate_maps_to_actions_disabled()
    {
        StartBridge(gate: "set STS2_BRIDGE_ALLOW_ACTIONS=1 and run from the mp-test mirror");
        var ex = await Fails();
        Assert.Equal(GameActionErrors.ActionsDisabled, ex.Code);
        Assert.Contains("STS2_BRIDGE_ALLOW_ACTIONS", ex.Message);
    }

    [Fact]
    public async Task Wrong_screen_maps_to_invalid_state_with_the_bridge_reason()
    {
        StartBridge(game: new FakeRunGame { Screen = "NMapScreen", CharacterSelectOpen = false });
        var ex = await Fails();
        Assert.Equal(GameActionErrors.InvalidState, ex.Code);
        Assert.Contains("map", ex.Message);
    }

    [Fact]
    public async Task Unknown_character_maps_to_invalid_argument()
    {
        StartBridge();
        var ex = await Fails("select_character", character: "WATCHER");
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
        Assert.Contains("IRONCLAD", ex.Message);
    }

    [Fact]
    public async Task Game_exception_maps_to_action_failed()
    {
        StartBridge(game: new FakeRunGame { ThrowOn = new InvalidOperationException("x") });
        Assert.Equal(GameActionErrors.CommandFailed, (await Fails("select_character", character: "DEFECT")).Code);
    }

    [Theory]
    [InlineData(503, "{\"error\":\"action_timeout\",\"message\":\"m\"}", GameBridgeErrors.Timeout)]
    [InlineData(503, "{}", GameBridgeErrors.Timeout)]
    [InlineData(429, "{\"error\":\"busy\"}", GameBridgeErrors.Busy)]
    [InlineData(401, "{\"error\":\"unauthorized\"}", GameBridgeErrors.Unauthorized)]
    [InlineData(404, "{\"error\":\"not_found\"}", GameBridgeErrors.InvalidResponse)]
    [InlineData(405, "{\"error\":\"method_not_allowed\"}", GameBridgeErrors.InvalidResponse)]
    [InlineData(403, "{\"error\":\"forbidden_host\"}", GameBridgeErrors.InvalidResponse)]
    [InlineData(409, "not json", GameBridgeErrors.InvalidResponse)]
    [InlineData(418, "{}", GameBridgeErrors.InvalidResponse)]
    public async Task Http_failures_map_to_stable_codes(int status, string body, string code)
    {
        StartStub(StubHttpServer.Response(status, body));
        Assert.Equal(code, (await Fails()).Code);
    }

    [Fact]
    public async Task Old_bridge_without_run_route_says_to_redeploy()
    {
        StartStub(StubHttpServer.Response(404, "{\"error\":\"not_found\"}"));
        Assert.Contains("redeploy", (await Fails()).Message);
    }

    [Fact]
    public async Task Bridge_messages_are_cleaned_and_capped()
    {
        var noisy = "bad" + (char)7 + new string('z', 1000);
        StartStub(StubHttpServer.Response(409, new JsonObject { ["error"] = "invalid_state", ["message"] = noisy }.ToJsonString()));
        var ex = await Fails();
        Assert.Equal(GameActionErrors.InvalidState, ex.Code);
        Assert.DoesNotContain((char)7, ex.Message);
        Assert.True(ex.Message.Length < 600, $"message length {ex.Message.Length}");
    }

    [Theory]
    [InlineData("start_run", "started", 9999, "ok")]
    [InlineData("ready", "started", 4242, "ok")]
    [InlineData("start_run", "exploded", 4242, "ok")]
    public async Task Envelopes_outside_the_contract_are_invalid_response(string action, string status, int pid, string detail)
    {
        StartStub(StubHttpServer.Response(200, Envelope(action, status, pid, detail)));
        Assert.Equal(GameBridgeErrors.InvalidResponse, (await Fails()).Code);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"protocol\":99,\"pid\":4242,\"action\":\"start_run\",\"status\":\"started\",\"detail\":\"x\"}")]
    [InlineData("{\"protocol\":4,\"pid\":4242,\"action\":\"start_run\",\"status\":\"started\"}")]
    public async Task Malformed_envelopes_are_invalid_response(string body)
    {
        StartStub(StubHttpServer.Response(200, body));
        Assert.Equal(GameBridgeErrors.InvalidResponse, (await Fails()).Code);
    }

    [Fact]
    public async Task Valid_stub_envelope_round_trips()
    {
        StartStub(StubHttpServer.Response(200, Envelope(status: "waiting", detail: "lobby still connecting")));
        var result = await Service().RunAsync("host", "start_run", null, null, 2000, CancellationToken.None);
        Assert.Equal("waiting", result.Status);
        Assert.Equal("lobby still connecting", result.Detail);
    }

    [Fact]
    public void New_codes_are_stable()
    {
        Assert.Equal("bridge_actions_disabled", GameActionErrors.ActionsDisabled);
        Assert.Equal("bridge_invalid_state", GameActionErrors.InvalidState);
        Assert.Equal("bridge_command_failed", GameActionErrors.CommandFailed);
    }

    [Fact]
    public async Task Quit_returns_quitting_from_the_bridge()
    {
        StartBridge();
        var res = await Service().RunAsync("host", "quit", null, null, 2000, CancellationToken.None);
        Assert.Equal("quitting", res.Status);
        Assert.Equal("quit", res.Action);
    }

    [Fact]
    public async Task Quit_treats_a_connection_closed_without_an_answer_as_success()
    {
        StartStub("");
        var res = await Service().RunAsync("host", "quit", null, null, 2000, CancellationToken.None);
        Assert.Equal("quitting", res.Status);
    }

    [Fact]
    public async Task Other_actions_still_fail_when_the_connection_closes()
    {
        StartStub("");
        Assert.Equal(GameBridgeErrors.Busy, (await Fails("abandon_run")).Code);
    }

    [Theory]
    [InlineData("IRONCLAD", null)]
    [InlineData(null, "ABC")]
    public async Task Quit_rejects_character_and_seed(string? character, string? seed)
    {
        Assert.Equal(GameBridgeErrors.InvalidArgument, (await Fails("quit", character: character, seed: seed)).Code);
    }
}
