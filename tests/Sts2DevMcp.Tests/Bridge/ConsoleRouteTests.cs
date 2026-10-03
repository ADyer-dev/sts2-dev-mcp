using System.Net;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>POST /console through the real request handler: auth, gate, validation, main-thread timeout.</summary>
public class ConsoleRouteTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly ActionGateDecision Open = new(true, "test");

    private readonly List<string> _ran = [];

    /// <summary>handler with only the console route; run records the line and echoes success.</summary>
    private BridgeRequestHandler Handler(
        ActionGateDecision? gate = null,
        Func<string, CancellationToken, Task<ConsoleOutcome>>? run = null,
        Func<CancellationToken, Task<IReadOnlySet<string>?>>? potions = null,
        TimeSpan? timeout = null)
    {
        run ??= (line, _) => { _ran.Add(line); return Task.FromResult(new ConsoleOutcome(true, $"ran {line}")); };
        var route = new ConsoleRoute(gate ?? Open, "host", 4242, run, potions);
        return new BridgeRequestHandler(Token, "host", 4242,
            _ => Task.FromResult(new GameSnapshot(null, new RunSnapshot(false, false, 0), [], [])),
            timeout ?? TimeSpan.FromSeconds(1), null, [route]);
    }

    private static HttpRequestHead Req(string body, string method = "POST", string path = ConsoleRoute.RoutePath, string? token = Token, string host = "127.0.0.1:1")
    {
        var head = $"{method} {path} HTTP/1.1\r\nHost: {host}\r\n" + (token is null ? "" : $"{BridgeProtocol.TokenHeader}: {token}\r\n");
        Assert.True(HttpRequestHead.TryParse(head, out var req, out var err), err);
        return req!.WithBody(body);
    }

    private static string Cmd(string line) => new JsonObject { ["command"] = line }.ToJsonString();

    private static string Code(BridgeResponse res) => (string)JsonNode.Parse(res.Body)!["error"]!;

    [Fact]
    public async Task Runs_an_allowlisted_command_and_returns_the_console_output()
    {
        var res = await Handler().HandleAsync(Req(Cmd("GOLD 100")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var body = JsonNode.Parse(res.Body)!;
        Assert.Equal(BridgeProtocol.Version, (int)body["protocol"]!);
        Assert.Equal(4242, (int)body["pid"]!);
        Assert.Equal("host", (string?)body["instance"]);
        Assert.Equal("gold 100", (string?)body["command"]);
        Assert.True((bool)body["success"]!);
        Assert.Equal("ran gold 100", (string?)body["output"]);
        Assert.Equal(["gold 100"], _ran);
    }

    [Fact]
    public async Task Game_side_failure_is_200_with_success_false()
    {
        var h = Handler(run: (_, _) => Task.FromResult(new ConsoleOutcome(false, "A run does not appear to be in progress")));
        var res = await h.HandleAsync(Req(Cmd("gold 1")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.False((bool)JsonNode.Parse(res.Body)!["success"]!);
    }

    [Fact]
    public async Task Closed_gate_answers_403_actions_disabled_and_never_runs()
    {
        var res = await Handler(gate: ActionGateDecision.Disabled("STS2_BRIDGE_ALLOW_ACTIONS is not 1")).HandleAsync(Req(Cmd("gold 1")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, res.Status);
        Assert.Equal(ConsoleRoute.ActionsDisabledCode, Code(res));
        Assert.Contains("STS2_BRIDGE_ALLOW_ACTIONS", res.Body);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Auth_and_host_checks_run_before_the_gate()
    {
        var closed = Handler(gate: ActionGateDecision.Disabled("off"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await closed.HandleAsync(Req(Cmd("gold 1"), token: null), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Handler().HandleAsync(Req(Cmd("gold 1"), token: "nope"), CancellationToken.None)).Status);
        var foreign = await Handler().HandleAsync(Req(Cmd("gold 1"), host: "evil.example"), CancellationToken.None);
        Assert.Equal("forbidden_host", Code(foreign));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Get_on_console_and_post_on_state_are_refused()
    {
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Handler().HandleAsync(Req("", method: "GET"), CancellationToken.None)).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Handler().HandleAsync(Req(Cmd("gold 1"), path: "/state"), CancellationToken.None)).Status);
        // unknown paths keep the read-only answer: only GET exists outside the action routes
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Handler().HandleAsync(Req(Cmd("gold 1"), path: "/nope"), CancellationToken.None)).Status);
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"command\":5}")]
    [InlineData("{\"command\":\"kill\"}")]
    [InlineData("{\"command\":\"gold 1\",\"extra\":true}")]
    [InlineData("{\"command\":\"gold 100000\"}")]
    public async Task Bad_bodies_answer_400_invalid_argument(string body)
    {
        var res = await Handler().HandleAsync(Req(body), CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, res.Status);
        Assert.Equal("invalid_argument", Code(res));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Unknown_potion_ids_are_rejected_against_the_game_catalog()
    {
        IReadOnlySet<string> ids = new HashSet<string> { "FIRE_POTION" };
        var h = Handler(potions: _ => Task.FromResult<IReadOnlySet<string>?>(ids));
        var bad = await h.HandleAsync(Req(Cmd("potion nope_potion")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Contains("NOPE_POTION", bad.Body);
        Assert.Equal(HttpStatusCode.OK, (await h.HandleAsync(Req(Cmd("potion fire_potion")), CancellationToken.None)).Status);
        Assert.Equal(["potion FIRE_POTION"], _ran);
    }

    [Fact]
    public async Task Unavailable_catalog_defers_the_potion_check_to_the_game()
    {
        var h = Handler(potions: _ => Task.FromResult<IReadOnlySet<string>?>(null));
        Assert.Equal(HttpStatusCode.OK, (await h.HandleAsync(Req(Cmd("potion fire_potion")), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Hung_main_thread_answers_503_within_the_timeout()
    {
        var h = Handler(run: async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new ConsoleOutcome(true, ""); }, timeout: TimeSpan.FromMilliseconds(50));
        var res = await h.HandleAsync(Req(Cmd("gold 1")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.Status);
        Assert.Equal("capture_timeout", Code(res));
    }

    [Fact]
    public async Task Throwing_command_answers_500_without_leaking_details()
    {
        var logged = new List<Exception>();
        var route = new ConsoleRoute(Open, "host", 4242, (_, _) => throw new InvalidOperationException("secret C:\\path"), null, logged.Add);
        var h = new BridgeRequestHandler(Token, "host", 4242, _ => throw new NotSupportedException(), TimeSpan.FromSeconds(1), null, [route]);
        var res = await h.HandleAsync(Req(Cmd("gold 1")), CancellationToken.None);
        Assert.Equal(HttpStatusCode.InternalServerError, res.Status);
        Assert.Equal(ConsoleRoute.CommandFailedCode, Code(res));
        Assert.DoesNotContain("secret", res.Body);
        Assert.Single(logged);
    }

    [Fact]
    public async Task Output_is_capped()
    {
        var h = Handler(run: (_, _) => Task.FromResult(new ConsoleOutcome(true, new string('x', ConsoleRoute.MaxOutputChars * 2))));
        var res = await h.HandleAsync(Req(Cmd("help")), CancellationToken.None);
        Assert.Equal(ConsoleRoute.MaxOutputChars, ((string)JsonNode.Parse(res.Body)!["output"]!).Length);
    }
}
