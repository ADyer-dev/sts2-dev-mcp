using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Sts2DevBridge.Core;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>
/// end to end over real loopback sockets: discovery file, the real bridge http server with a fake game source,
/// and the server-side client, validator and filter. no game process is involved.
/// </summary>
public sealed class GameStateServiceTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-service-test-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, DateTime> _alive = [];
    private readonly List<IAsyncDisposable> _servers = [];
    private readonly HttpClient _http = GameStateService.CreateHttpClient();

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _servers) await s.DisposeAsync();
        _http.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private GameStateService Service() => new(new BridgeInstanceLocator(_dir, pid => _alive.TryGetValue(pid, out var t) ? t : null), _http);

    private static GameSnapshot Snapshot(int gold) => new("NMapScreen", new RunSnapshot(true, true, 2),
        [new PlayerSnapshot(1, "IRONCLAD", gold, 10, ["FIRE_POTION", null, null], true)], []);

    /// <summary>starts a real bridge server for a fake instance and registers its discovery file.</summary>
    private int StartBridge(int pid, string instance, GameSnapshot snapshot, string token = "secret-token")
    {
        var server = new BridgeHttpServer(new BridgeRequestHandler(token, instance, pid, _ => Task.FromResult(snapshot), TimeSpan.FromSeconds(1)));
        var port = server.Start();
        _servers.Add(server);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: port, instance: instance, token: token));
        _alive[pid] = TestPayloads.Started;
        return port;
    }

    /// <summary>registers a stub server under a fake instance.</summary>
    private void StartStub(int pid, string raw, bool hang = false)
    {
        var stub = new StubHttpServer(raw, hang);
        _servers.Add(stub);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: stub.Port));
        _alive[pid] = TestPayloads.Started;
    }

    [Fact]
    public async Task GetAsync_returns_validated_state_from_a_live_bridge()
    {
        StartBridge(4242, "host", Snapshot(99));
        var result = await Service().GetAsync("auto", null, 2000, CancellationToken.None);
        Assert.Equal("host", result.Instance);
        Assert.Equal(4242, result.Pid);
        Assert.Equal("map", (string?)result.State["screen"]);
        Assert.Equal(99, (int)result.State["players"]![0]!["gold"]!);
    }

    [Fact]
    public async Task GetAsync_applies_fields_filter()
    {
        StartBridge(4242, "host", Snapshot(99));
        var result = await Service().GetAsync("auto", ["run.floor"], 2000, CancellationToken.None);
        Assert.Equal(2, (int)result.State["run"]!["floor"]!);
        Assert.False(result.State.ContainsKey("players"));
    }

    [Fact]
    public async Task GetAsync_selects_among_multiple_instances()
    {
        StartBridge(10, "host", Snapshot(99));
        StartBridge(20, "client1", Snapshot(555));
        var result = await Service().GetAsync("client1", null, 2000, CancellationToken.None);
        Assert.Equal("client1", result.Instance);
        Assert.Equal(555, (int)result.State["players"]![0]!["gold"]!);
    }

    [Fact]
    public async Task GetAsync_without_any_bridge_is_unavailable()
    {
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Unavailable, ex.Code);
    }

    [Fact]
    public async Task GetAsync_with_stale_file_and_closed_port_is_unavailable()
    {
        // grab a free port, then release it so nothing listens there
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: 4242, port: port));
        _alive[4242] = TestPayloads.Started;

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 3000, CancellationToken.None));
        sw.Stop();
        Assert.Equal(GameBridgeErrors.Unavailable, ex.Code);
        // windows retries a refused loopback syn for ~2s; the connect budget must cut that short
        Assert.True(sw.Elapsed < GameStateService.ConnectBudget + TimeSpan.FromMilliseconds(750), $"took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task GetAsync_times_out_fast_on_a_hung_bridge()
    {
        StartStub(4242, "", hang: true);
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 300, CancellationToken.None));
        sw.Stop();
        Assert.Equal(GameBridgeErrors.Timeout, ex.Code);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task GetAsync_maps_wrong_token_to_unauthorized()
    {
        var port = StartBridge(4242, "host", Snapshot(99), token: "real-token");
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: 4242, port: port, token: "stale-token"));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Unauthorized, ex.Code);
    }

    [Theory]
    [InlineData(200, "{not json")]
    [InlineData(200, "{\"protocol\":1}")]
    [InlineData(200, "[1,2,3]")]
    public async Task GetAsync_reports_malformed_payloads_as_invalid_response(int status, string body)
    {
        StartStub(4242, StubHttpServer.Response(status, body));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
    }

    [Fact]
    public async Task GetAsync_maps_bridge_503_to_timeout()
    {
        StartStub(4242, StubHttpServer.Response(503, "{\"error\":\"capture_timeout\"}"));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Timeout, ex.Code);
    }

    [Fact]
    public async Task GetAsync_rejects_oversized_payloads()
    {
        var huge = "{\"x\":\"" + new string('a', GameStateService.MaxResponseBytes + 10) + "\"}";
        StartStub(4242, StubHttpServer.Response(200, huge));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(60_000)]
    public async Task GetAsync_rejects_out_of_range_timeout(int timeoutMs)
    {
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, timeoutMs, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Fact]
    public void ToMcpMessage_prefixes_the_stable_code()
    {
        var msg = new GameBridgeException(GameBridgeErrors.Unavailable, "no game").ToMcpMessage();
        Assert.StartsWith("bridge_unavailable: ", msg);
    }

    [Fact]
    public async Task GetAsync_maps_bridge_500_to_capture_failed_with_retry_hint()
    {
        StartStub(4242, StubHttpServer.Response(500, "{\"error\":\"capture_failed\"}"));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.CaptureFailed, ex.Code);
        Assert.Contains("retry", ex.Message);
    }

    [Fact]
    public async Task GetAsync_maps_bridge_429_to_busy()
    {
        StartStub(4242, StubHttpServer.Response(429, "{\"error\":\"busy\"}"));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Busy, ex.Code);
    }

    [Fact]
    public async Task GetAsync_maps_a_connection_closed_without_a_response_to_busy_not_unavailable()
    {
        // accepts, reads, closes: what an older bridge did when its connection cap was full
        StartStub(4242, "");
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Busy, ex.Code);
    }

    [Fact]
    public async Task GetAsync_against_a_full_connection_cap_is_bridge_busy()
    {
        var port = StartBridge(4242, "host", Snapshot(99));
        var idle = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                idle.Add(c);
            }
            await Task.Delay(300);
            var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
            Assert.Equal(GameBridgeErrors.Busy, ex.Code);
        }
        finally { foreach (var c in idle) c.Dispose(); }
    }

    [Fact]
    public async Task GetAsync_with_a_stale_bridge_protocol_says_rebuild()
    {
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: 4242) with { Protocol = 99 });
        _alive[4242] = TestPayloads.Started;
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
        Assert.Contains("rebuild", ex.Message);
    }

    [Fact]
    public async Task GetAsync_rejects_a_response_from_another_pid()
    {
        var env = TestPayloads.Envelope(pid: 9999).ToJsonString();
        StartStub(4242, StubHttpServer.Response(200, env));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().GetAsync("auto", null, 2000, CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
        Assert.Contains("pid", ex.Message);
    }

    [Fact]
    public async Task GetAsync_timeoutMs_extends_the_bridge_capture_wait()
    {
        // capture takes 600ms; the bridge default wait is 200ms, so only the forwarded budget makes this succeed
        var handler = new BridgeRequestHandler("secret-token", "host", 4242,
            async _ => { await Task.Delay(600); return Snapshot(1); }, TimeSpan.FromMilliseconds(200));
        var server = new BridgeHttpServer(handler);
        var port = server.Start();
        _servers.Add(server);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: 4242, port: port, token: "secret-token"));
        _alive[4242] = TestPayloads.Started;

        var result = await Service().GetAsync("auto", null, 3000, CancellationToken.None);
        Assert.Equal(1, (int)result.State["players"]![0]!["gold"]!);
    }
}
