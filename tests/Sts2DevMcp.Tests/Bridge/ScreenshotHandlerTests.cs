using System.Net;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>bridge /screenshot route with a fake screen source: envelope, caps, timeouts and error statuses.</summary>
public class ScreenshotHandlerTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    /// <summary>solid-color rgba frame of the given size.</summary>
    private static RawFrame Frame(int w, int h, int channels = 4) => new(w, h, channels, Enumerable.Repeat((byte)0x7F, w * h * channels).ToArray());

    private static ScreenGrab Grab(int w = 64, int h = 36, Func<RawFrame>? read = null, CanvasRect? node = null, string? nodeError = null) =>
        new(w, h, new CanvasTransform(w / 1920.0, h / 1080.0, 0, 0), node, nodeError, read ?? (() => Frame(w, h)));

    private static ScreenshotHandler Handler(Func<string?, CancellationToken, Task<ScreenGrab>> grab, TimeSpan? timeout = null) =>
        new("host", 4242, grab, timeout ?? TimeSpan.FromSeconds(1));

    private static HttpRequestHead Req(params (string Name, string Value)[] headers)
    {
        var head = $"GET {ScreenshotProtocol.Path} HTTP/1.1\r\nHost: 127.0.0.1:5000\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n"
            + string.Concat(headers.Select(h => $"{h.Name}: {h.Value}\r\n")) + "\r\n";
        Assert.True(HttpRequestHead.TryParse(head, out var req, out var err), err);
        return req!;
    }

    private static string Code(BridgeResponse res) => (string)JsonNode.Parse(res.Body)!["error"]!;

    [Fact]
    public async Task Returns_a_png_envelope_for_the_whole_viewport()
    {
        var res = await Handler((_, _) => Task.FromResult(Grab())).HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var body = JsonNode.Parse(res.Body)!;
        Assert.Equal(BridgeProtocol.Version, (int)body["protocol"]!);
        Assert.Equal("host", (string?)body["instance"]);
        Assert.Equal(4242, (int)body["pid"]!);
        Assert.Equal(64, (int)body["viewport"]!["width"]!);
        Assert.Equal(36, (int)body["viewport"]!["height"]!);
        Assert.Equal(64, (int)body["region"]!["w"]!);
        var png = Convert.FromBase64String((string)body["png_base64"]!);
        Assert.True(PngEncoder.TryReadSize(png, out var w, out var h));
        Assert.Equal((64, 36), (w, h));
        // base64 '+' and '/' must not be json-escaped (keeps 40 MB bodies from doubling)
        Assert.DoesNotContain("\\u002B", res.Body);
    }

    [Fact]
    public async Task Crops_to_a_reference_region_and_passes_the_node_selector()
    {
        string? seenNode = "unset";
        var res = await Handler((node, _) => { seenNode = node; return Task.FromResult(Grab(1920, 1080)); })
            .HandleAsync(Req((ScreenshotProtocol.RegionHeader, "0,160,460,560")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Null(seenNode);
        var body = JsonNode.Parse(res.Body)!;
        Assert.Equal(160, (int)body["region"]!["y"]!);
        Assert.Equal(560, (int)body["region"]!["h"]!);

        await Handler((node, _) => { seenNode = node; return Task.FromResult(Grab(node: new CanvasRect(0, 0, 10, 10))); })
            .HandleAsync(Req((ScreenshotProtocol.NodeHeader, "TopBar")), CancellationToken.None);
        Assert.Equal("TopBar", seenNode);
    }

    [Fact]
    public async Task Bad_headers_are_400_without_touching_the_game()
    {
        var called = false;
        var res = await Handler((_, _) => { called = true; return Task.FromResult(Grab()); })
            .HandleAsync(Req((ScreenshotProtocol.RegionHeader, "1,2,3")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, res.Status);
        Assert.Equal("bad_request", Code(res));
        Assert.False(called);
    }

    [Fact]
    public async Task Main_thread_timeout_is_503()
    {
        var res = await Handler((_, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Grab()), TimeSpan.FromMilliseconds(100))
            .HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.Status);
        Assert.Equal("capture_timeout", Code(res));
    }

    [Fact]
    public async Task Grab_or_pixel_read_failures_are_500_and_logged_without_details()
    {
        var logged = new List<Exception>();
        var h1 = new ScreenshotHandler("host", 1, (_, _) => throw new InvalidOperationException("secret detail"), TimeSpan.FromSeconds(1), logged.Add);
        var r1 = await h1.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.InternalServerError, r1.Status);
        Assert.DoesNotContain("secret", r1.Body);

        var h2 = new ScreenshotHandler("host", 1, (_, _) => Task.FromResult(Grab(read: () => throw new IOException("gpu"))), TimeSpan.FromSeconds(1), logged.Add);
        Assert.Equal(HttpStatusCode.InternalServerError, (await h2.HandleAsync(Req(), CancellationToken.None)).Status);
        Assert.Equal(2, logged.Count);
    }

    [Fact]
    public async Task Pixel_buffer_that_does_not_match_the_grab_is_500()
    {
        var res = await Handler((_, _) => Task.FromResult(Grab(64, 36, () => Frame(32, 36)))).HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.InternalServerError, res.Status);
        Assert.Equal("capture_failed", Code(res));
    }

    [Fact]
    public async Task Zero_size_viewport_is_409_and_never_reads_pixels()
    {
        var read = false;
        var res = await Handler((_, _) => Task.FromResult(Grab(0, 0, () => { read = true; return Frame(1, 1); }))).HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Conflict, res.Status);
        Assert.Equal(ScreenshotErrorCodes.ViewportEmpty, Code(res));
        Assert.False(read);
    }

    [Fact]
    public async Task Missing_node_is_422()
    {
        var res = await Handler((_, _) => Task.FromResult(Grab(nodeError: "no node named TopBar")))
            .HandleAsync(Req((ScreenshotProtocol.NodeHeader, "TopBar")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.Status);
        Assert.Equal(ScreenshotErrorCodes.NodeNotFound, Code(res));
    }

    [Fact]
    public async Task Region_outside_is_416()
    {
        var res = await Handler((_, _) => Task.FromResult(Grab()))
            .HandleAsync(Req((ScreenshotProtocol.RegionHeader, "500,500,10,10"), (ScreenshotProtocol.SpaceHeader, "pixels")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, res.Status);
        Assert.Equal(ScreenshotErrorCodes.RegionOutside, Code(res));
    }

    [Fact]
    public async Task Viewport_over_the_cap_is_413()
    {
        var res = await Handler((_, _) => Task.FromResult(Grab(ScreenshotProtocol.MaxEdge + 1, 10))).HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.Status);
        Assert.Equal(ScreenshotErrorCodes.TooLarge, Code(res));
    }

    [Fact]
    public async Task Png_over_the_byte_cap_is_413()
    {
        var handler = new ScreenshotHandler("host", 1, (_, _) => Task.FromResult(Grab()), TimeSpan.FromSeconds(1)) { MaxPngBytes = 10 };
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.Status);
    }

    [Fact]
    public async Task Second_concurrent_capture_is_429_busy()
    {
        var gate = new TaskCompletionSource();
        var handler = Handler(async (_, _) => { await gate.Task; return Grab(); }, TimeSpan.FromSeconds(5));
        var first = handler.HandleAsync(Req(), CancellationToken.None);
        var second = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.Status);
        Assert.Equal("busy", Code(second));
        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).Status);
        // the slot is released after the first finished
        Assert.Equal(HttpStatusCode.OK, (await handler.HandleAsync(Req(), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Request_handler_routes_screenshot_after_host_and_token_checks()
    {
        var shot = Handler((_, _) => Task.FromResult(Grab()));
        var bridge = new BridgeRequestHandler(Token, "host", 4242,
            _ => Task.FromResult(new GameSnapshot(null, new RunSnapshot(false, false, 0), [], [])), TimeSpan.FromSeconds(1))
            .Map(ScreenshotProtocol.Path, shot.HandleAsync);

        Assert.Equal(HttpStatusCode.OK, (await bridge.HandleAsync(Req(), CancellationToken.None)).Status);

        Assert.True(HttpRequestHead.TryParse($"GET /screenshot HTTP/1.1\r\nHost: 127.0.0.1:1\r\n{BridgeProtocol.TokenHeader}: wrong\r\n\r\n", out var bad, out _));
        Assert.Equal(HttpStatusCode.Unauthorized, (await bridge.HandleAsync(bad!, CancellationToken.None)).Status);

        Assert.True(HttpRequestHead.TryParse($"GET /screenshot HTTP/1.1\r\nHost: evil.example\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n\r\n", out var rebind, out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await bridge.HandleAsync(rebind!, CancellationToken.None)).Status);

        Assert.True(HttpRequestHead.TryParse($"GET /nope HTTP/1.1\r\nHost: 127.0.0.1:1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n\r\n", out var missing, out _));
        Assert.Equal(HttpStatusCode.NotFound, (await bridge.HandleAsync(missing!, CancellationToken.None)).Status);
    }
}
