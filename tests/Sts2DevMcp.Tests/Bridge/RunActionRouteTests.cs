using System.Net;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>runs work inline, or never, to simulate a live or a stalled main thread.</summary>
internal sealed class InlineDispatcher(bool hang = false) : IMainThreadDispatcher
{
    public int Invocations { get; private set; }

    public Task<T> InvokeAsync<T>(Func<T> work, CancellationToken ct)
    {
        if (hang) return new TaskCompletionSource<T>().Task;
        Invocations++;
        try { return Task.FromResult(work()); }
        catch (Exception ex) { return Task.FromException<T>(ex); }
    }
}

/// <summary>POST /run through the real request handler: auth, host check, method, gate, timeout, error mapping.</summary>
public class RunActionRouteTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    private static (BridgeRequestHandler handler, FakeRunGame game, InlineDispatcher dispatcher, List<Exception> errors) Build(
        string? closedReason = null, bool hang = false, FakeRunGame? game = null)
    {
        game ??= new FakeRunGame();
        var dispatcher = new InlineDispatcher(hang);
        var errors = new List<Exception>();
        var gate = closedReason is null ? new ActionGateDecision(true, "test") : ActionGateDecision.Disabled(closedReason);
        var route = new RunActionRoute(gate, "host", 4242, game, dispatcher, errors.Add);
        // 200ms main-thread budget keeps the stalled-dispatcher test fast
        var handler = new BridgeRequestHandler(Token, "host", 4242,
            _ => Task.FromResult(new GameSnapshot("NMainMenu", new RunSnapshot(false, false, 0), [], [])),
            TimeSpan.FromMilliseconds(200), null, [route]);
        return (handler, game, dispatcher, errors);
    }

    private static HttpRequestHead Req(string body = "{\"action\":\"start_run\"}", string method = "POST", string path = "/run", string? token = Token, string host = "127.0.0.1:5000")
    {
        var head = $"{method} {path} HTTP/1.1\r\nHost: {host}\r\n" + (token is null ? "" : $"{BridgeProtocol.TokenHeader}: {token}\r\n") + "\r\n";
        Assert.True(HttpRequestHead.TryParse(head, out var req, out var err), err);
        return req!.WithBody(body);
    }

    private static string Code(BridgeResponse res) => (string)JsonNode.Parse(res.Body)!["error"]!;

    [Fact]
    public async Task Success_returns_the_action_envelope()
    {
        var (handler, game, _, _) = Build();
        var res = await handler.HandleAsync(Req("{\"action\":\"start_run\",\"character\":\"SILENT\"}"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var body = JsonNode.Parse(res.Body)!;
        Assert.Equal(BridgeProtocol.Version, (int)body["protocol"]!);
        Assert.Equal("host", (string?)body["instance"]);
        Assert.Equal(4242, (int)body["pid"]!);
        Assert.Equal("start_run", (string?)body["action"]);
        Assert.Equal("started", (string?)body["status"]);
        Assert.False(string.IsNullOrEmpty((string?)body["detail"]));
        Assert.Equal(["select:SILENT", "ready"], game.Calls);
    }

    [Fact]
    public async Task Wrong_token_is_rejected_before_the_route()
    {
        var (handler, game, dispatcher, _) = Build();
        var res = await handler.HandleAsync(Req(token: "nope"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, res.Status);
        Assert.Equal(0, dispatcher.Invocations);
        Assert.Empty(game.Calls);
    }

    [Fact]
    public async Task Non_loopback_host_is_rejected_before_the_route()
    {
        var (handler, game, _, _) = Build();
        var res = await handler.HandleAsync(Req(host: "evil.example:80"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, res.Status);
        Assert.Equal("forbidden_host", Code(res));
        Assert.Empty(game.Calls);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Only_post_is_accepted(string method)
    {
        var (handler, game, _, _) = Build();
        var res = await handler.HandleAsync(Req(method: method), CancellationToken.None);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.Status);
        Assert.Empty(game.Calls);
    }

    [Fact]
    public async Task Closed_gate_refuses_with_the_gate_code_and_never_dispatches()
    {
        var (handler, game, dispatcher, _) = Build(closedReason: "STS2_BRIDGE_ALLOW_ACTIONS is not 1");
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, res.Status);
        Assert.Equal(ActionGate.DisabledCode, Code(res));
        Assert.Contains("STS2_BRIDGE_ALLOW_ACTIONS", (string)JsonNode.Parse(res.Body)!["message"]!);
        Assert.Equal(0, dispatcher.Invocations);
        Assert.Empty(game.Calls);
    }

    [Theory]
    [InlineData("{\"action\":\"explode\"}")]
    [InlineData("")]
    [InlineData("{\"action\":\"select_character\",\"character\":\"x y\"}")]
    public async Task Bad_arguments_are_400_and_never_dispatch(string body)
    {
        var (handler, _, dispatcher, _) = Build();
        var res = await handler.HandleAsync(Req(body), CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, res.Status);
        Assert.Equal(RunActionErrors.InvalidArgument, Code(res));
        Assert.Equal(0, dispatcher.Invocations);
    }

    [Fact]
    public async Task Precondition_failures_map_to_their_status()
    {
        var (handler, _, _, _) = Build(game: new FakeRunGame { Role = NetRole.Client });
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Conflict, res.Status);
        Assert.Equal(RunActionErrors.InvalidState, Code(res));
    }

    [Fact]
    public async Task Stalled_main_thread_answers_503_action_timeout()
    {
        var (handler, _, _, _) = Build(hang: true);
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.Status);
        Assert.Equal(RunActionErrors.ActionTimeout, Code(res));
    }

    [Fact]
    public async Task Game_exceptions_become_500_without_details_and_are_logged()
    {
        var game = new FakeRunGame { ThrowOn = new InvalidOperationException("secret internals") };
        var (handler, _, _, errors) = Build(game: game);
        var res = await handler.HandleAsync(Req("{\"action\":\"select_character\",\"character\":\"DEFECT\"}"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.InternalServerError, res.Status);
        Assert.Equal(RunActionErrors.ActionFailed, Code(res));
        Assert.DoesNotContain("secret", res.Body);
        Assert.Single(errors);
    }

    [Fact]
    public async Task State_route_is_unchanged_and_get_only()
    {
        var (handler, _, _, _) = Build();
        Assert.Equal(HttpStatusCode.OK, (await handler.HandleAsync(Req("", method: "GET", path: "/state"), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await handler.HandleAsync(Req(path: "/state"), CancellationToken.None)).Status);
    }

    [Fact]
    public void Route_path_is_run()
    {
        Assert.Equal("/run", RunActionRoute.RoutePath);
    }
}
