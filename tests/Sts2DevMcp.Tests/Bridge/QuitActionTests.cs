using System.Net;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>quit: allowed anywhere, answers quitting before the game is asked to exit, stays behind the gate.</summary>
public class QuitActionTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    private static RunActionRequest Quit() => new(RunAction.Quit, null, null);

    [Theory]
    [InlineData(true, false, NetRole.Host)]
    [InlineData(false, false, NetRole.None)]
    [InlineData(true, true, NetRole.Client)]
    [InlineData(false, false, NetRole.Solo)]
    public void Check_passes_on_any_screen_and_role(bool charSelect, bool inRun, NetRole role)
    {
        var game = new FakeRunGame { CharacterSelectOpen = charSelect, RunInProgress = inRun, Role = role, Screen = "NMainMenu" };
        Assert.Null(RunControlRules.Check(Quit(), game.Read()));
    }

    [Fact]
    public void Execute_answers_quitting_and_does_not_touch_the_game()
    {
        var game = new FakeRunGame();
        var res = RunControlRules.Execute(Quit(), game);
        Assert.Equal("quitting", res.Outcome!.Status);
        Assert.Empty(game.Calls);
    }

    private static (BridgeRequestHandler handler, FakeRunGame game) Build(string? closedReason = null)
    {
        var game = new FakeRunGame();
        var gate = closedReason is null ? new ActionGateDecision(true, "test") : ActionGateDecision.Disabled(closedReason);
        // 300ms delay leaves a wide window to observe that quit has not run when the response returns
        var route = new RunActionRoute(gate, "host", 4242, game, new InlineDispatcher(), null, TimeSpan.FromMilliseconds(300));
        var handler = new BridgeRequestHandler(Token, "host", 4242,
            _ => Task.FromResult(new GameSnapshot("NMainMenu", new RunSnapshot(false, false, 0), [], [])),
            TimeSpan.FromMilliseconds(200)).Map(route);
        return (handler, game);
    }

    private static HttpRequestHead Req()
    {
        var head = $"POST /run HTTP/1.1\r\nHost: 127.0.0.1:5000\r\n{BridgeProtocol.TokenHeader}: {Token}\r\n\r\n";
        Assert.True(HttpRequestHead.TryParse(head, out var req, out var err), err);
        return req!.WithBody("{\"action\":\"quit\"}");
    }

    [Fact]
    public async Task Route_returns_quitting_before_the_quit_callback_runs()
    {
        var (handler, game) = Build();
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("quitting", (string?)JsonNode.Parse(res.Body)!["status"]);
        Assert.Equal("quit", (string?)JsonNode.Parse(res.Body)!["action"]);
        Assert.Empty(game.Calls);

        // the deferred quit lands shortly after the response
        for (var i = 0; i < 50 && game.Calls.Count == 0; i++) await Task.Delay(50);
        Assert.Equal(["quit"], game.Calls);
    }

    [Fact]
    public async Task Closed_gate_refuses_quit_and_never_quits()
    {
        var (handler, game) = Build("STS2_BRIDGE_ALLOW_ACTIONS is not 1");
        var res = await handler.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, res.Status);
        await Task.Delay(500);
        Assert.Empty(game.Calls);
    }
}
