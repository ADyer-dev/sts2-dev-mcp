using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>
/// game_screenshot end to end over loopback: real bridge listener + screenshot route with a fake screen source,
/// and stub servers for every error status. no game process is involved.
/// </summary>
public sealed class GameScreenshotServiceTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-shot-test-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<int, DateTime> _alive = [];
    private readonly List<IAsyncDisposable> _servers = [];
    private readonly HttpClient _http = GameStateService.CreateHttpClient();

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _servers) await s.DisposeAsync();
        _http.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string ShotDir => Path.Combine(_dir, "shots");

    private GameScreenshotService Service() =>
        new(new BridgeInstanceLocator(_dir, pid => _alive.TryGetValue(pid, out var t) ? t : null), _http, new ScreenshotStore(ShotDir));

    private static ScreenGrab Grab(int w, int h, string? nodeError = null) =>
        new(w, h, new CanvasTransform(w / 1920.0, h / 1080.0, 0, 0), null, nodeError,
            () => new RawFrame(w, h, 4, Enumerable.Range(0, w * h * 4).Select(i => (byte)i).ToArray()));

    /// <summary>starts a real bridge with the screenshot route and registers its discovery file.</summary>
    private void StartBridge(int pid, Func<string?, CancellationToken, Task<ScreenGrab>> grab)
    {
        var shots = new ScreenshotHandler("host", pid, grab, TimeSpan.FromSeconds(1));
        var handler = new BridgeRequestHandler("tok", "host", pid,
            _ => Task.FromResult(new GameSnapshot(null, new RunSnapshot(false, false, 0), [], [])), TimeSpan.FromSeconds(1))
            .Map(ScreenshotProtocol.Path, shots.HandleAsync);
        var server = new BridgeHttpServer(handler);
        var port = server.Start();
        _servers.Add(server);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: port, token: "tok"));
        _alive[pid] = TestPayloads.Started;
    }

    private void StartStub(int pid, string raw, bool hang = false)
    {
        var stub = new StubHttpServer(raw, hang);
        _servers.Add(stub);
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, port: stub.Port));
        _alive[pid] = TestPayloads.Started;
    }

    private static string ErrorBody(string code) => new JsonObject { ["error"] = code, ["message"] = "m" }.ToJsonString();

    /// <summary>a valid bridge envelope around a real png.</summary>
    private static JsonObject Envelope(int pid = 4242, int w = 4, int h = 2)
    {
        var png = PngEncoder.Encode(new RawFrame(w, h, 3, new byte[w * h * 3]), new PixelRect(0, 0, w, h));
        return new JsonObject
        {
            ["protocol"] = BridgeProtocol.Version,
            ["instance"] = "host",
            ["pid"] = pid,
            ["captured_utc"] = "2026-10-03T00:00:01Z",
            ["viewport"] = new JsonObject { ["width"] = 1920, ["height"] = 1080 },
            ["region"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["w"] = w, ["h"] = h },
            ["width"] = w,
            ["height"] = h,
            ["png_base64"] = Convert.ToBase64String(png),
        };
    }

    [Fact]
    public async Task Captures_a_reference_region_from_a_live_bridge()
    {
        StartBridge(4242, (_, _) => Task.FromResult(Grab(960, 540)));
        var result = await Service().CaptureAsync(new GameScreenshotOptions(Region: new ScreenshotRegion { X = 0, Y = 160, W = 460, H = 560 }), CancellationToken.None);

        Assert.Equal("host", result.Instance);
        Assert.Equal(4242, result.Pid);
        Assert.Equal(960, result.ViewportWidth);
        // half-scale window: 0,160,460,560 reference -> 0,80,230,280 pixels
        Assert.Equal((0, 80, 230, 280), (result.Region.X, result.Region.Y, result.Region.W, result.Region.H));
        Assert.True(PngEncoder.TryReadSize(result.Png, out var w, out var h));
        Assert.Equal((230, 280), (w, h));
        Assert.Equal(result.Png.Length, result.Bytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(result.Png)), result.Sha256);
        Assert.Null(result.Path);
    }

    [Fact]
    public async Task SaveAs_writes_into_the_screenshot_folder()
    {
        StartBridge(4242, (_, _) => Task.FromResult(Grab(64, 36)));
        var result = await Service().CaptureAsync(new GameScreenshotOptions(SaveAs: "player-gold"), CancellationToken.None);
        Assert.Equal(Path.Combine(Path.GetFullPath(ShotDir), "player-gold.png"), result.Path);
        Assert.Equal(result.Png, File.ReadAllBytes(result.Path!));
    }

    [Fact]
    public async Task Bad_saveAs_fails_before_contacting_the_bridge()
    {
        var called = false;
        StartBridge(4242, (_, _) => { called = true; return Task.FromResult(Grab(8, 8)); });
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(SaveAs: "../x"), CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
        Assert.False(called);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(10_001)]
    public async Task Timeout_out_of_range_is_invalid_argument(int timeoutMs)
    {
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(TimeoutMs: timeoutMs), CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task No_bridge_is_bridge_unavailable()
    {
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Unavailable, ex.Code);
    }

    [Fact]
    public async Task Missing_node_maps_to_bridge_node_not_found()
    {
        StartBridge(4242, (_, _) => Task.FromResult(Grab(64, 36, nodeError: "no node named TopBar")));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(Node: "TopBar"), CancellationToken.None));
        Assert.Equal(GameScreenshotErrors.NodeNotFound, ex.Code);
        Assert.Contains("TopBar", ex.Message);
    }

    [Theory]
    [InlineData(409, "viewport_empty", GameScreenshotErrors.ViewportEmpty)]
    [InlineData(413, "too_large", GameScreenshotErrors.TooLarge)]
    [InlineData(416, "region_outside", GameBridgeErrors.InvalidArgument)]
    [InlineData(422, "node_not_found", GameScreenshotErrors.NodeNotFound)]
    [InlineData(400, "bad_request", GameBridgeErrors.InvalidArgument)]
    [InlineData(404, "not_found", GameBridgeErrors.InvalidResponse)]
    [InlineData(401, "unauthorized", GameBridgeErrors.Unauthorized)]
    [InlineData(429, "busy", GameBridgeErrors.Busy)]
    [InlineData(500, "capture_failed", GameBridgeErrors.CaptureFailed)]
    [InlineData(503, "capture_timeout", GameBridgeErrors.Timeout)]
    [InlineData(418, "teapot", GameBridgeErrors.InvalidResponse)]
    public async Task Bridge_statuses_map_to_stable_codes(int status, string bridgeCode, string expected)
    {
        StartStub(4242, StubHttpServer.Response(status, ErrorBody(bridgeCode)));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None));
        Assert.Equal(expected, ex.Code);
    }

    [Fact]
    public async Task Old_bridge_without_the_route_says_rebuild()
    {
        StartStub(4242, StubHttpServer.Response(404, ErrorBody("not_found")));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None));
        Assert.Contains("rebuild", ex.Message);
    }

    [Fact]
    public async Task Hung_bridge_is_bridge_timeout()
    {
        StartStub(4242, "", hang: true);
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(TimeoutMs: 300), CancellationToken.None));
        Assert.Equal(GameBridgeErrors.Timeout, ex.Code);
    }

    [Fact]
    public async Task Valid_stub_envelope_is_accepted()
    {
        StartStub(4242, StubHttpServer.Response(200, Envelope().ToJsonString()));
        var result = await Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None);
        Assert.Equal((4, 2), (result.Width, result.Height));
    }

    public static TheoryData<string, Action<JsonObject>> BadEnvelopes => new()
    {
        { "pid mismatch", e => e["pid"] = 1 },
        { "protocol", e => e["protocol"] = 99 },
        { "no png", e => e.Remove("png_base64") },
        { "not base64", e => e["png_base64"] = "!!!" },
        { "not a png", e => e["png_base64"] = Convert.ToBase64String(new byte[64]) },
        { "size mismatch", e => e["width"] = 5 },
        { "region mismatch", e => e["region"]!["w"] = 3 },
        { "region outside viewport", e => e["region"]!["x"] = 1919 },
        { "bad instance", e => e["instance"] = "a b" },
        { "viewport missing", e => e.Remove("viewport") },
        { "captured not string", e => e["captured_utc"] = 5 },
    };

    [Theory]
    [MemberData(nameof(BadEnvelopes))]
    public async Task Envelopes_outside_the_contract_are_bridge_invalid_response(string why, Action<JsonObject> mutate)
    {
        var env = Envelope();
        mutate(env);
        StartStub(4242, StubHttpServer.Response(200, env.ToJsonString()));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None));
        Assert.True(ex.Code == GameBridgeErrors.InvalidResponse, $"{why}: got {ex.Code}");
    }

    [Fact]
    public async Task Non_json_body_is_bridge_invalid_response()
    {
        StartStub(4242, StubHttpServer.Response(200, "not json"));
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
    }

    [Fact]
    public async Task Oversized_content_length_is_rejected_without_reading()
    {
        var raw = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {GameScreenshotService.MaxResponseBytes + 1}\r\nConnection: close\r\n\r\n{{";
        StartStub(4242, raw);
        var ex = await Assert.ThrowsAsync<GameBridgeException>(() => Service().CaptureAsync(new GameScreenshotOptions(), CancellationToken.None));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
    }

    [Fact]
    public void Error_codes_have_a_documented_harness_exit()
    {
        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "game-state.md"));
        foreach (var code in new[] { GameScreenshotErrors.ViewportEmpty, GameScreenshotErrors.NodeNotFound, GameScreenshotErrors.TooLarge, GameScreenshotErrors.SaveFailed })
            Assert.Matches($@"\|\s*`{code}`[^\n]*\|\s*[123]", doc);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Sts2DevMcp.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
