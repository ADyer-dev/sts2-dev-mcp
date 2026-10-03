using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>the optional fields filter trims the validated state to the subtrees a caller asks for.</summary>
public class StateFieldFilterTests
{
    private static System.Text.Json.Nodes.JsonObject State() => (System.Text.Json.Nodes.JsonObject)TestPayloads.Envelope()["state"]!.DeepClone();

    [Fact]
    public void Apply_without_fields_returns_everything()
    {
        var state = State();
        Assert.Equal(state.ToJsonString(), StateFieldFilter.Apply(state, null).ToJsonString());
        Assert.Equal(state.ToJsonString(), StateFieldFilter.Apply(state, []).ToJsonString());
    }

    [Fact]
    public void Apply_keeps_top_level_and_nested_object_paths()
    {
        var filtered = StateFieldFilter.Apply(State(), ["screen", "run.floor", "ui.player_panels"]);
        Assert.Equal("map", (string?)filtered["screen"]);
        Assert.Equal(1, (int)filtered["run"]!["floor"]!);
        Assert.False(filtered["run"]!.AsObject().ContainsKey("active"));
        Assert.Single(filtered["ui"]!["player_panels"]!.AsArray());
        Assert.False(filtered.ContainsKey("players"));
    }

    [Fact]
    public void Apply_merges_overlapping_paths()
    {
        var filtered = StateFieldFilter.Apply(State(), ["run", "run.floor"]);
        Assert.True((bool)filtered["run"]!["active"]!);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("run.nope")]
    [InlineData("players.gold")]
    public void Apply_rejects_unknown_or_non_object_paths(string field)
    {
        var ex = Assert.Throws<GameBridgeException>(() => StateFieldFilter.Apply(State(), [field]));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
        Assert.Contains("screen", ex.Message); // lists valid top-level keys
    }

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("players[0]")]
    public void Apply_rejects_malformed_paths(string field)
    {
        var ex = Assert.Throws<GameBridgeException>(() => StateFieldFilter.Apply(State(), [field]));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }
}
