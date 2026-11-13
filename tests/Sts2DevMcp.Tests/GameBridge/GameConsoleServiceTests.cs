using System.Text.Json.Nodes;
using Sts2DevBridge.Core;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>
/// game_console end to end over loopback: discovery file, the real bridge server with a fake console, and the
/// server-side validation and error mapping. stubs simulate old or broken bridges. no game process is involved.
/// </summary>
public sealed class GameConsoleServiceTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-console-test-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, DateTime> _alive = [];
    private readonly List<IAsyncDisposable> _servers = [];
    private readonly HttpClient _http = GameStateService.CreateHttpClient();
    private readonly List<string> _ran = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _servers) await s.DisposeAsync();
        _http.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private GameConsoleService Service() => new(new BridgeInstanceLocator(_dir, pid => _alive.TryGetValue(pid, out var t) ? t : null), _http);

    /// <summary>starts a real bridge with a console route and registers its discovery file.</summary>
    private void StartBridge(int pid = 4242, string instance = "host", ActionGateDecision? gate = null,
        Func<string, CancellationToken, Task<ConsoleOutcome>>? run = null)
    {
        run ??= (line, _) => { lock (_ran) _ran.Add(line); return Task.FromResult(new ConsoleOutcome(true, $"[gold]{line}[/gold] done")); };
        var route = new ConsoleRoute(gate ?? new ActionGateDecision(true, "test"), instance, pid, run);
        var server = new BridgeHttpServer(new BridgeRequestHandler("secret-token", instance, pid,
            _ => Task.FromResult(new GameSnapshot(null, new RunSnapshot(false, false, 0), [], [])), TimeSpan.FromSeconds(1)).Map(route));
        var port = server.Start();
        _servers.Add(server);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: port, instance: instance, token: "secret-token"));
        _alive[pid] = TestPayloads.Started;
    }

    /// <summary>registers a stub that answers every request with one raw response.</summary>
    private void StartStub(string raw, int pid = 4242, bool hang = false)
    {
        var stub = new StubHttpServer(raw, hang);
        _servers.Add(stub);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: stub.Port));
        _alive[pid] = TestPayloads.Started;
    }

    private async Task<GameBridgeException> Fails(string command = "gold 1", int timeoutMs = 2000, string instance = "auto") =>
        await Assert.ThrowsAsync<GameBridgeException>(() => Service().RunAsync(instance, command, timeoutMs, CancellationToken.None));

    [Fact]
    public async Task RunAsync_runs_the_canonical_command_and_returns_clean_output()
    {
        StartBridge();
        var result = await Service().RunAsync("host", "  Gold 25 ", 2000, CancellationToken.None);
        Assert.Equal("host", result.Instance);
        Assert.Equal(4242, result.Pid);
        Assert.Equal("gold 25", result.Command);
        Assert.Equal("gold 25 done", result.Output);
        Assert.Equal(["gold 25"], _ran);
    }

    [Theory]
    [InlineData("fight axebots_normal", "fight AXEBOTS_NORMAL")]
    [InlineData("power strength_power -2 1", "power STRENGTH_POWER -2 1")]
    [InlineData("block 12", "block 12")]
    [InlineData("card strike_ironclad exhaust", "card STRIKE_IRONCLAD Exhaust")]
    public async Task RunAsync_sends_canonical_combat_lines(string command, string canonical)
    {
        // the server has no catalog: pattern and range checks only, the bridge route here has none either
        StartBridge();
        var result = await Service().RunAsync("host", command, 2000, CancellationToken.None);
        Assert.Equal(canonical, result.Command);
        Assert.Equal([canonical], _ran);
    }

    [Fact]
    public async Task RunAsync_picks_the_requested_instance()
    {
        StartBridge(pid: 1, instance: "host");
        StartBridge(pid: 2, instance: "client1");
        var result = await Service().RunAsync("client1", "help", 2000, CancellationToken.None);
        Assert.Equal("client1", result.Instance);
        Assert.Equal(2, result.Pid);
    }

    [Theory]
    [InlineData("sentry test")]
    [InlineData("gold 100000")]
    [InlineData("potion ../x")]
    [InlineData("")]
    [InlineData("block -1")]
    [InlineData("power STRENGTH_POWER 100 0")]
    [InlineData("card STRIKE_IRONCLAD Deck")]
    [InlineData("fight")]
    [InlineData("achievement unlock")]
    [InlineData("damage 5;cloud delete")]
    public async Task Invalid_commands_fail_before_any_connection(string command)
    {
        // no bridge running: an invalid argument must win over bridge_unavailable
        Assert.Equal(GameBridgeErrors.InvalidArgument, (await Fails(command)).Code);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(10_001)]
    public async Task Out_of_range_timeout_is_invalid_argument(int timeoutMs)
    {
        StartBridge();
        Assert.Equal(GameBridgeErrors.InvalidArgument, (await Fails(timeoutMs: timeoutMs)).Code);
    }

    [Fact]
    public async Task Closed_gate_maps_to_bridge_actions_disabled_with_the_reason()
    {
        StartBridge(gate: ActionGateDecision.Disabled($"{ActionGate.EnvVar} is not 1"));
        var ex = await Fails();
        Assert.Equal(GameActionErrors.ActionsDisabled, ex.Code);
        Assert.Contains(ActionGate.EnvVar, ex.Message);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Game_refusal_maps_to_bridge_command_rejected_with_the_game_message()
    {
        StartBridge(run: (_, _) => Task.FromResult(new ConsoleOutcome(false, "A run does not appear to be in progress")));
        var ex = await Fails();
        Assert.Equal(GameActionErrors.CommandRejected, ex.Code);
        Assert.Contains("run does not appear", ex.Message);
    }

    [Fact]
    public async Task Throwing_command_maps_to_bridge_command_failed()
    {
        StartBridge(run: (_, _) => throw new InvalidOperationException("boom"));
        Assert.Equal(GameActionErrors.CommandFailed, (await Fails()).Code);
    }

    [Fact]
    public async Task No_bridge_is_unavailable()
    {
        Assert.Equal(GameBridgeErrors.Unavailable, (await Fails()).Code);
    }

    [Theory]
    [InlineData(401, "{\"error\":\"unauthorized\"}", GameBridgeErrors.Unauthorized)]
    [InlineData(403, "{\"error\":\"actions_disabled\",\"message\":\"off\"}", GameActionErrors.ActionsDisabled)]
    [InlineData(403, "{\"error\":\"forbidden_host\"}", GameBridgeErrors.InvalidResponse)]
    [InlineData(400, "{\"error\":\"invalid_argument\",\"message\":\"unknown potion id 'X'\"}", GameBridgeErrors.InvalidArgument)]
    [InlineData(413, "{\"error\":\"payload_too_large\"}", GameBridgeErrors.InvalidArgument)]
    [InlineData(429, "{\"error\":\"busy\"}", GameBridgeErrors.Busy)]
    [InlineData(500, "{\"error\":\"command_failed\"}", GameActionErrors.CommandFailed)]
    [InlineData(503, "{\"error\":\"capture_timeout\"}", GameBridgeErrors.Timeout)]
    [InlineData(418, "{}", GameBridgeErrors.InvalidResponse)]
    public async Task Status_codes_map_to_stable_error_codes(int status, string body, string code)
    {
        StartStub(StubHttpServer.Response(status, body));
        Assert.Equal(code, (await Fails()).Code);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    public async Task Old_bridge_without_the_route_says_rebuild(int status)
    {
        StartStub(StubHttpServer.Response(status, "{\"error\":\"not_found\"}"));
        var ex = await Fails();
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
        Assert.Contains("rebuild", ex.Message);
    }

    [Fact]
    public async Task Bridge_400_message_is_forwarded_without_control_characters()
    {
        StartStub(StubHttpServer.Response(400, new JsonObject { ["error"] = "invalid_argument", ["message"] = "unknown potion" + (char)7 + " id" }.ToJsonString()));
        var ex = await Fails();
        Assert.Contains("unknown potion id", ex.Message);
    }

    [Fact]
    public async Task Hung_bridge_is_timeout()
    {
        StartStub("", hang: true);
        Assert.Equal(GameBridgeErrors.Timeout, (await Fails(timeoutMs: 300)).Code);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"protocol\":4,\"pid\":4242,\"command\":\"gold 1\",\"success\":\"yes\",\"output\":\"\"}")]
    [InlineData("{\"protocol\":4,\"pid\":9,\"command\":\"gold 1\",\"success\":true,\"output\":\"\"}")]
    [InlineData("{\"protocol\":99,\"pid\":4242,\"command\":\"gold 1\",\"success\":true,\"output\":\"\"}")]
    [InlineData("{\"protocol\":4,\"pid\":4242,\"command\":\"kill\",\"success\":true,\"output\":\"\"}")]
    [InlineData("{\"protocol\":4,\"pid\":4242,\"success\":true,\"output\":\"\"}")]
    public async Task Malformed_or_mismatched_200_is_invalid_response(string body)
    {
        StartStub(StubHttpServer.Response(200, body));
        Assert.Equal(GameBridgeErrors.InvalidResponse, (await Fails()).Code);
    }

    [Fact]
    public async Task Long_output_is_capped()
    {
        StartBridge(run: (_, _) => Task.FromResult(new ConsoleOutcome(true, new string('y', 20_000))));
        var result = await Service().RunAsync("auto", "help", 2000, CancellationToken.None);
        Assert.True(result.Output.Length <= GameConsoleService.MaxOutputChars);
    }
}
