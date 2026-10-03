using System.Text.Json.Nodes;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>the server never trusts the bridge: every response is shape-checked and sanitized.</summary>
public class GameStateValidatorTests
{
    private static GameBridgeException Invalid(JsonObject env)
    {
        var ex = Assert.Throws<GameBridgeException>(() => GameStateValidator.Validate(env.ToJsonString(), TestPayloads.Record()));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
        return ex;
    }

    [Fact]
    public void Validate_accepts_contract_shape()
    {
        var v = GameStateValidator.Validate(TestPayloads.Envelope().ToJsonString(), TestPayloads.Record());
        Assert.Equal("map", (string?)v.State["screen"]);
        Assert.Equal("FIRE_POTION", (string?)v.State["players"]![0]!["potions"]![0]!["id"]);
        Assert.Equal("120", (string?)v.State["ui"]!["player_panels"]![0]!["gold_label"]);
        Assert.Equal("2026-10-03T00:00:01Z", v.CapturedUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    public void Validate_rejects_non_object_bodies(string body)
    {
        var ex = Assert.Throws<GameBridgeException>(() => GameStateValidator.Validate(body, TestPayloads.Record()));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(99)]
    public void Validate_rejects_protocol_mismatch_with_upgrade_hint(int protocol)
    {
        var env = TestPayloads.Envelope();
        env["protocol"] = protocol;
        Assert.Contains("rebuild and redeploy the bridge", Invalid(env).Message);
    }

    [Fact]
    public void Validate_rejects_pid_mismatch()
    {
        var env = TestPayloads.Envelope(pid: 1);
        Assert.Contains("pid", Invalid(env).Message);
    }

    [Fact]
    public void Validate_rejects_missing_state()
    {
        var env = TestPayloads.Envelope();
        env.Remove("state");
        Invalid(env);
    }

    [Fact]
    public void Validate_rejects_wrong_types_naming_the_path()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![1]!["gold"] = "lots";
        Assert.Contains("players[1].gold", Invalid(env).Message);
    }

    [Fact]
    public void Validate_rejects_negative_gold_and_bad_potion_entries()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["gold"] = -5;
        Invalid(env);

        env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["potions"]![1] = 7;
        Assert.Contains("players[0].potions[1]", Invalid(env).Message);
    }

    [Fact]
    public void Validate_rejects_too_many_players()
    {
        var env = TestPayloads.Envelope();
        var players = env["state"]!["players"]!.AsArray();
        for (var i = 2; i < 10; i++) players.Add(TestPayloads.Player(i, i * 1000, "IRONCLAD", 1, false, null));
        Invalid(env);
    }

    [Fact]
    public void Validate_drops_unknown_top_level_keys_and_strips_control_chars()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["debug_dump"] = "x";
        env["state"]!["players"]![0]!["character"] = "IRON" + (char)7 + "CLAD";
        var v = GameStateValidator.Validate(env.ToJsonString(), TestPayloads.Record());
        Assert.False(v.State.ContainsKey("debug_dump"));
        Assert.Equal("IRONCLAD", (string?)v.State["players"]![0]!["character"]);
        Assert.Contains(v.Warnings, w => w.Contains("debug_dump"));
    }

    [Fact]
    public void Validate_drops_deep_ui_values_and_caps_strings()
    {
        var env = TestPayloads.Envelope();
        var panel = env["state"]!["ui"]!["player_panels"]![0]!.AsObject();
        panel["deep"] = new JsonObject { ["a"] = new JsonObject { ["b"] = new JsonObject { ["c"] = new JsonObject { ["d"] = 1 } } } };
        panel["gold_label"] = new string('9', 10_000);
        var v = GameStateValidator.Validate(env.ToJsonString(), TestPayloads.Record());
        var outPanel = v.State["ui"]!["player_panels"]![0]!.AsObject();
        Assert.False(outPanel.ContainsKey("deep"));
        Assert.Equal(GameStateValidator.MaxStringLength, ((string?)outPanel["gold_label"])!.Length);
    }

    [Fact]
    public void Validate_accepts_string_ids_for_steam_sized_net_ids()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["id"] = "76561198000000001";
        var v = GameStateValidator.Validate(env.ToJsonString(), TestPayloads.Record());
        Assert.Equal("76561198000000001", (string?)v.State["players"]![0]!["id"]);
    }

    [Fact]
    public void Validate_accepts_null_mod_fields()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["drawing_color"] = null;
        env["state"]!["players"]![0]!["cursor"] = null;
        var v = GameStateValidator.Validate(env.ToJsonString(), TestPayloads.Record());
        Assert.Null(v.State["players"]![0]!["cursor"]);
    }

    private static ValidatedState Lenient(JsonObject env) => GameStateValidator.Validate(env.ToJsonString(), TestPayloads.Record());

    [Fact]
    public void Validate_drops_a_bad_drawing_color_with_a_warning_and_keeps_vanilla_state()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["drawing_color"] = true;
        var v = Lenient(env);
        Assert.Null(v.State["players"]![0]!["drawing_color"]);
        Assert.Equal(99, (int)v.State["players"]![0]!["gold"]!);
        Assert.Contains(v.Warnings, w => w.Contains("drawing_color"));
    }

    [Fact]
    public void Validate_drops_a_cursor_missing_tinted_with_a_warning()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["cursor"] = new JsonObject { ["tint"] = "#ff0000" };
        var v = Lenient(env);
        Assert.Null(v.State["players"]![0]!["cursor"]);
        Assert.Contains(v.Warnings, w => w.Contains("cursor"));
    }

    [Fact]
    public void Validate_warns_about_extra_cursor_keys_and_keeps_the_valid_ones()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["cursor"] = new JsonObject { ["tint"] = "#ff0000", ["tinted"] = true, ["size"] = 3 };
        var v = Lenient(env);
        Assert.True((bool)v.State["players"]![0]!["cursor"]!["tinted"]!);
        Assert.False(((JsonObject)v.State["players"]![0]!["cursor"]!).ContainsKey("size"));
        Assert.Contains(v.Warnings, w => w.Contains("cursor.size"));
    }

    [Fact]
    public void Validate_survives_a_non_object_cursor()
    {
        var env = TestPayloads.Envelope();
        env["state"]!["players"]![0]!["cursor"] = "red";
        var v = Lenient(env);
        Assert.Null(v.State["players"]![0]!["cursor"]);
        Assert.NotEmpty(v.Warnings);
    }

    [Theory]
    [InlineData("cursor.tint", "#ff0000")]
    [InlineData("drawing_color", "nope")]
    [InlineData("cursor.size", 3)]
    public void Serializer_output_with_sloppy_mod_contributions_never_fails_validation(string key, object value)
    {
        // round trip through the real serializer: whatever a mod publishes, vanilla state must stay readable
        var snap = new Sts2DevBridge.Core.GameSnapshot("NMapScreen", new Sts2DevBridge.Core.RunSnapshot(true, false, 1),
            [new Sts2DevBridge.Core.PlayerSnapshot(1, "IRONCLAD", 50, 10, ["X"], true)],
            [new Sts2DevBridge.Core.NodeContribution(null, 0, 0, new Dictionary<string, object?> { [key] = value })]);
        var (state, _) = Sts2DevBridge.Core.StateSerializer.Serialize(snap);
        var env = new JsonObject
        {
            ["protocol"] = Sts2DevBridge.Core.BridgeProtocol.Version, ["instance"] = "host", ["pid"] = 4242,
            ["captured_utc"] = "2026-10-03T00:00:01Z", ["state"] = state, ["warnings"] = new JsonArray(),
        };
        var v = Lenient(env);
        Assert.Equal(50, (int)v.State["players"]![0]!["gold"]!);
    }
}
