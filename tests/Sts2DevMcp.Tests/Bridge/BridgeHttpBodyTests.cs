using System.Net;
using System.Text;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>request bodies over real loopback sockets: only action routes read one, and it is size-capped.</summary>
public sealed class BridgeHttpBodyTests : IAsyncDisposable
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private readonly List<string> _ran = [];
    private readonly BridgeHttpServer _server;
    private readonly int _port;

    public BridgeHttpBodyTests()
    {
        var route = new ConsoleRoute(new ActionGateDecision(true, "test"), "host", 4242,
            (line, _) => { lock (_ran) _ran.Add(line); return Task.FromResult(new ConsoleOutcome(true, "ok")); });
        _server = new BridgeHttpServer(new BridgeRequestHandler(Token, "host", 4242,
            _ => Task.FromResult(new GameSnapshot(null, new RunSnapshot(false, false, 0), [], [])), TimeSpan.FromSeconds(1), null, [route]));
        _port = _server.Start();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    /// <summary>writes raw bytes and returns the whole reply.</summary>
    private async Task<string> RawAsync(string text)
    {
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, _port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.UTF8.GetBytes(text));
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms).WaitAsync(TimeSpan.FromSeconds(5));
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string Post(string body, string? extraHeaders = null, int? contentLength = null) =>
        $"POST /console HTTP/1.1\r\nHost: 127.0.0.1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n" +
        $"Content-Length: {contentLength ?? Encoding.UTF8.GetByteCount(body)}\r\n{extraHeaders}\r\n{body}";

    [Fact]
    public async Task Post_body_reaches_the_route_over_tcp()
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/console")
        {
            Content = new StringContent("{\"command\":\"gold 7\"}", Encoding.UTF8, "application/json"),
        };
        msg.Headers.Add(BridgeProtocol.TokenHeader, Token);
        using var res = await http.SendAsync(msg);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("\"command\":\"gold 7\"", await res.Content.ReadAsStringAsync());
        Assert.Equal(["gold 7"], _ran);
    }

    [Fact]
    public async Task Body_split_across_writes_is_read_fully()
    {
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, _port);
        var s = c.GetStream();
        var body = "{\"command\":\"gold 9\"}";
        await s.WriteAsync(Encoding.UTF8.GetBytes(Post("", contentLength: body.Length)));
        await s.FlushAsync();
        await Task.Delay(50);
        await s.WriteAsync(Encoding.UTF8.GetBytes(body));
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith("HTTP/1.1 200", Encoding.UTF8.GetString(ms.ToArray()));
        Assert.Equal(["gold 9"], _ran);
    }

    [Fact]
    public async Task Oversized_content_length_is_413_and_never_read()
    {
        var reply = await RawAsync(Post("", contentLength: BridgeHttpServer.MaxBodyBytes + 1));
        Assert.StartsWith("HTTP/1.1 413", reply);
        Assert.Contains("payload_too_large", reply);
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData("Transfer-Encoding: chunked\r\n")]
    public async Task Chunked_bodies_are_refused(string header)
    {
        var reply = await RawAsync($"POST /console HTTP/1.1\r\nHost: 127.0.0.1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n{header}\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", reply);
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    public async Task Malformed_content_length_is_400(string value)
    {
        var reply = await RawAsync($"POST /console HTTP/1.1\r\nHost: 127.0.0.1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\nContent-Length: {value}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", reply);
    }

    [Fact]
    public async Task Body_shorter_than_content_length_times_out_as_400()
    {
        var reply = await RawAsync(Post("{\"comm", contentLength: 40));
        Assert.StartsWith("HTTP/1.1 400", reply);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Get_state_still_works_without_a_body()
    {
        var reply = await RawAsync($"GET /state HTTP/1.1\r\nHost: 127.0.0.1\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", reply);
    }
}
