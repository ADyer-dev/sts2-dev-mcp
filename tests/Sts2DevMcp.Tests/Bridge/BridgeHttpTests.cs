using System.Net;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>request parsing and routing of the bridge's tiny http/1.1 surface.</summary>
public class BridgeHttpTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    private static BridgeRequestHandler Handler(Func<CancellationToken, Task<GameSnapshot>>? capture = null, TimeSpan? captureTimeout = null) =>
        new(Token, "host", 4242, capture ?? (_ => Task.FromResult(new GameSnapshot("NMainMenu", new RunSnapshot(false, false, 0), [], []))),
            captureTimeout ?? TimeSpan.FromSeconds(1));

    private static HttpRequestHead Req(string method = "GET", string target = "/state", string? token = Token, string host = "127.0.0.1:5000")
    {
        var head = $"{method} {target} HTTP/1.1\r\nHost: {host}\r\n" + (token is null ? "" : $"{BridgeProtocol.TokenHeader}: {token}\r\n") + "\r\n";
        Assert.True(HttpRequestHead.TryParse(head, out var req, out var err), err);
        return req!;
    }

    [Fact]
    public void TryParse_reads_method_path_and_headers_case_insensitively()
    {
        Assert.True(HttpRequestHead.TryParse("GET /state?x=1 HTTP/1.1\r\nhost: localhost:1\r\nx-sts2-bridge-token: t\r\n\r\n", out var req, out _));
        Assert.Equal("GET", req!.Method);
        Assert.Equal("/state", req.Path);
        Assert.Equal("t", req.Header(BridgeProtocol.TokenHeader));
        Assert.Equal("localhost:1", req.Header("Host"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("GET /state\r\n\r\n")]
    [InlineData("GET /state HTTP/1.1\r\nno-colon-header\r\n\r\n")]
    public void TryParse_rejects_malformed_heads(string head)
    {
        Assert.False(HttpRequestHead.TryParse(head, out _, out var err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public async Task Handle_returns_envelope_with_state()
    {
        var res = await Handler().HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var body = JsonNode.Parse(res.Body)!;
        Assert.Equal(BridgeProtocol.Version, (int)body["protocol"]!);
        Assert.Equal("host", (string?)body["instance"]);
        Assert.Equal(4242, (int)body["pid"]!);
        Assert.Equal("main_menu", (string?)body["state"]!["screen"]);
        Assert.NotNull(body["warnings"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-token-wrong-token-wrong-tok")]
    [InlineData("")]
    public async Task Handle_rejects_missing_or_wrong_token(string? token)
    {
        var res = await Handler().HandleAsync(Req(token: token), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, res.Status);
    }

    [Fact]
    public async Task Handle_rejects_foreign_host_header_against_dns_rebinding()
    {
        var res = await Handler().HandleAsync(Req(host: "evil.example:5000"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, res.Status);
    }

    [Fact]
    public async Task Handle_rejects_non_get_and_unknown_paths()
    {
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Handler().HandleAsync(Req(method: "POST"), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Handler().HandleAsync(Req(target: "/give_gold"), CancellationToken.None)).Status);
    }

    /// <summary>action route stub that records whether it ran.</summary>
    private sealed class StubAction(string path) : IBridgeActionRoute
    {
        public string Path => path;
        public int Calls { get; private set; }

        /// <summary>counts the call and answers 200.</summary>
        public Task<BridgeResponse> HandleAsync(string body, TimeSpan wait, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new BridgeResponse(HttpStatusCode.OK, "{}"));
        }
    }

    [Fact]
    public void Map_refuses_a_path_that_is_already_registered()
    {
        var h = Handler().Map("/shot", (_, _) => Task.FromResult(new BridgeResponse(HttpStatusCode.OK, "{}")));
        Assert.Throws<InvalidOperationException>(() => h.Map("/shot", (_, _) => Task.FromResult(new BridgeResponse(HttpStatusCode.OK, "{}"))));
        Assert.Throws<InvalidOperationException>(() => h.Map(new StubAction(BridgeProtocol.StatePath)));
    }

    [Fact]
    public async Task Route_table_enforces_each_routes_method_after_auth()
    {
        var ran = 0;
        var action = new StubAction("/act");
        var h = Handler().Map("/shot", (_, _) => { ran++; return Task.FromResult(new BridgeResponse(HttpStatusCode.OK, "{}")); }).Map(action);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await h.HandleAsync(Req(method: "POST", target: "/shot"), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await h.HandleAsync(Req(method: "GET", target: "/act"), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.HandleAsync(Req(method: "POST", target: "/act", token: "wrong"), CancellationToken.None)).Status);
        Assert.Equal(0, ran);
        Assert.Equal(0, action.Calls);

        Assert.Equal(HttpStatusCode.OK, (await h.HandleAsync(Req(target: "/shot"), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.HandleAsync(Req(method: "POST", target: "/act"), CancellationToken.None)).Status);
        Assert.Equal(1, ran);
        Assert.Equal(1, action.Calls);
    }

    [Fact]
    public async Task Handle_returns_503_when_capture_hangs()
    {
        var handler = Handler(async ct => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }, TimeSpan.FromMilliseconds(50));
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.Status);
        Assert.Contains("capture_timeout", res.Body);
    }

    [Fact]
    public async Task Handle_returns_500_without_leaking_exception_details()
    {
        var handler = Handler(_ => throw new InvalidOperationException("secret internal path C:\\x"));
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.InternalServerError, res.Status);
        Assert.DoesNotContain("secret", res.Body);
    }

    [Fact]
    public async Task Server_binds_loopback_only_and_answers_over_tcp()
    {
        await using var server = new BridgeHttpServer(Handler());
        var port = server.Start();
        Assert.True(port > 0);
        Assert.Equal(IPAddress.Loopback, server.BoundAddress);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var msg = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/state");
        msg.Headers.Add(BridgeProtocol.TokenHeader, Token);
        using var res = await http.SendAsync(msg);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains($"\"protocol\":{BridgeProtocol.Version}", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Handle_honors_the_timeout_header_within_its_clamp()
    {
        var slow = Handler(async _ => { await Task.Delay(300); return new GameSnapshot(null, new RunSnapshot(false, false, 0), [], []); }, TimeSpan.FromMilliseconds(50));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await slow.HandleAsync(Req(), CancellationToken.None)).Status);

        var head = $"GET /state HTTP/1.1\r\nHost: 127.0.0.1:1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n{BridgeProtocol.TimeoutHeader}: 2000\r\n\r\n";
        Assert.True(HttpRequestHead.TryParse(head, out var req, out _));
        Assert.Equal(HttpStatusCode.OK, (await slow.HandleAsync(req!, CancellationToken.None)).Status);
    }

    [Fact]
    public void EffectiveTimeout_clamps_huge_small_and_garbage_values()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(BridgeProtocol.MaxCaptureTimeoutMs), BridgeRequestHandler.EffectiveTimeout("999999999", TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromMilliseconds(BridgeProtocol.MinCaptureTimeoutMs), BridgeRequestHandler.EffectiveTimeout("1", TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(1), BridgeRequestHandler.EffectiveTimeout("abc", TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(1), BridgeRequestHandler.EffectiveTimeout(null, TimeSpan.FromSeconds(1)));
    }

    /// <summary>sends raw bytes to a real server and returns the first 12 chars of the reply (the status line start).</summary>
    private static async Task<string> RawStatusAsync(int port, byte[] bytes)
    {
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, port);
        var s = c.GetStream();
        await s.WriteAsync(bytes);
        var buf = new byte[12];
        var n = await s.ReadAtLeastAsync(buf, 12, throwOnEndOfStream: false);
        return System.Text.Encoding.ASCII.GetString(buf, 0, n);
    }

    [Fact]
    public async Task Server_rejects_an_oversized_request_head_with_400()
    {
        await using var server = new BridgeHttpServer(Handler());
        var port = server.Start();
        var big = System.Text.Encoding.ASCII.GetBytes("GET /state HTTP/1.1\r\nX-Pad: " + new string('a', BridgeHttpServer.MaxHeadBytes + 100) + "\r\n\r\n");
        Assert.Equal("HTTP/1.1 400", await RawStatusAsync(port, big));
    }

    [Fact]
    public async Task Server_answers_429_when_all_connection_slots_are_taken()
    {
        await using var server = new BridgeHttpServer(Handler());
        var port = server.Start();
        var idle = new List<System.Net.Sockets.TcpClient>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var c = new System.Net.Sockets.TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                idle.Add(c);
            }
            await Task.Delay(300);
            var req = System.Text.Encoding.ASCII.GetBytes($"GET /state HTTP/1.1\r\nHost: 127.0.0.1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n\r\n");
            Assert.Equal("HTTP/1.1 429", await RawStatusAsync(port, req));
        }
        finally { foreach (var c in idle) c.Dispose(); }
    }
}
