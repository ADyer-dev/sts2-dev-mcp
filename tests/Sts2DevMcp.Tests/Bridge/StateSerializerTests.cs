using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>snapshot to wire-contract conversion; the shape must match .claude/verify/README.md.</summary>
public class StateSerializerTests
{
    private static GameSnapshot TwoPlayerRun(params NodeContribution[] contributions) => new(
        ScreenTypeName: "NMapScreen",
        Run: new RunSnapshot(Active: true, Coop: true, Floor: 3),
        Players:
        [
            new PlayerSnapshot(1, "IRONCLAD", 99, 10, ["FIRE_POTION", null, null], Local: true),
            new PlayerSnapshot(1000, "SILENT", 120, 12, [null, null, null], Local: false),
        ],
        Contributions: contributions);

    [Fact]
    public void Serialize_emits_vanilla_contract_shape()
    {
        var (state, warnings) = StateSerializer.Serialize(TwoPlayerRun());

        Assert.Empty(warnings);
        Assert.Equal("map", (string?)state["screen"]);
        Assert.True((bool)state["run"]!["active"]!);
        Assert.True((bool)state["run"]!["coop"]!);
        Assert.Equal(3, (int)state["run"]!["floor"]!);

        var p0 = state["players"]![0]!;
        Assert.Equal(0, (int)p0["index"]!);
        Assert.Equal(1, (long)p0["id"]!);
        Assert.Equal("IRONCLAD", (string?)p0["character"]);
        Assert.Equal(99, (int)p0["gold"]!);
        Assert.Equal(10, (int)p0["deck_size"]!);
        Assert.Equal(3, (int)p0["potion_slots"]!);
        Assert.Equal("FIRE_POTION", (string?)p0["potions"]![0]!["id"]);
        Assert.Null(p0["potions"]![1]);
        Assert.True((bool)p0["local"]!);
        // mod-owned fields exist as null until a mod publishes them
        Assert.True(((JsonObject)p0).ContainsKey("drawing_color"));
        Assert.Null(p0["drawing_color"]);
        Assert.Null(p0["cursor"]);
        Assert.False((bool)state["players"]![1]!["local"]!);
        Assert.Empty(state["ui"]!.AsObject());
    }

    [Fact]
    public void Serialize_merges_player_contributions_and_expands_dotted_keys()
    {
        var contrib = new NodeContribution(null, 1, 0, new Dictionary<string, object?>
        {
            ["drawing_color"] = "#40b0e0",
            ["cursor.tint"] = "#40b0e0",
            ["cursor.tinted"] = true,
        });
        var (state, warnings) = StateSerializer.Serialize(TwoPlayerRun(contrib));

        Assert.Empty(warnings);
        var p1 = state["players"]![1]!;
        Assert.Equal("#40b0e0", (string?)p1["drawing_color"]);
        Assert.Equal("#40b0e0", (string?)p1["cursor"]!["tint"]);
        Assert.True((bool)p1["cursor"]!["tinted"]!);
    }

    [Fact]
    public void Serialize_never_lets_a_contribution_override_vanilla_fields()
    {
        var contrib = new NodeContribution(null, 0, 0, new Dictionary<string, object?> { ["gold"] = 9999 });
        var (state, warnings) = StateSerializer.Serialize(TwoPlayerRun(contrib));

        Assert.Equal(99, (int)state["players"]![0]!["gold"]!);
        Assert.Contains(warnings, w => w.Contains("gold"));
    }

    [Fact]
    public void Serialize_groups_ui_contributions_by_collection_in_order()
    {
        var a = new NodeContribution("player_panels", null, 1, new Dictionary<string, object?> { ["player"] = 1, ["gold_label"] = "120", ["visible"] = true });
        var b = new NodeContribution("player_panels", null, 0, new Dictionary<string, object?> { ["player"] = 0, ["gold_value"] = 99L, ["potion_slots.0.empty"] = false });
        var (state, _) = StateSerializer.Serialize(TwoPlayerRun(a, b));

        var panels = state["ui"]!["player_panels"]!.AsArray();
        Assert.Equal(2, panels.Count);
        // contribution integers are normalized to int64
        Assert.Equal(0L, (long)panels[0]!["player"]!);
        Assert.Equal(1L, (long)panels[1]!["player"]!);
        Assert.Equal("120", (string?)panels[1]!["gold_label"]);
    }

    [Fact]
    public void Serialize_expands_numeric_segments_into_arrays()
    {
        var c = new NodeContribution("player_panels", null, 0, new Dictionary<string, object?>
        {
            ["potion_slots.0.empty"] = false,
            ["potion_slots.0.id"] = "FIRE_POTION",
            ["potion_slots.1.empty"] = true,
            ["potion_slots.1.id"] = null,
        });
        var (state, warnings) = StateSerializer.Serialize(TwoPlayerRun(c));

        Assert.Empty(warnings);
        var slots = state["ui"]!["player_panels"]![0]!["potion_slots"]!.AsArray();
        Assert.Equal(2, slots.Count);
        Assert.Equal("FIRE_POTION", (string?)slots[0]!["id"]);
        Assert.True((bool)slots[1]!["empty"]!);
    }

    [Fact]
    public void Serialize_drops_unsafe_keys_and_values_with_warnings()
    {
        var c = new NodeContribution("player_panels", null, 0, new Dictionary<string, object?>
        {
            ["Bad Key"] = "x",
            ["obj"] = new object(),
            ["nan"] = double.NaN,
            ["long_text"] = new string('a', 5000),
        });
        var (state, warnings) = StateSerializer.Serialize(TwoPlayerRun(c));

        var panel = state["ui"]!["player_panels"]![0]!.AsObject();
        Assert.False(panel.ContainsKey("Bad Key"));
        Assert.False(panel.ContainsKey("obj"));
        Assert.False(panel.ContainsKey("nan"));
        Assert.Equal(StateSerializer.MaxStringLength, ((string?)panel["long_text"])!.Length);
        Assert.True(warnings.Count >= 3);
    }

    [Fact]
    public void Serialize_reports_out_of_range_player_contribution()
    {
        var c = new NodeContribution(null, 7, 0, new Dictionary<string, object?> { ["drawing_color"] = "#fff" });
        var (_, warnings) = StateSerializer.Serialize(TwoPlayerRun(c));
        Assert.Contains(warnings, w => w.Contains("player 7"));
    }

    [Fact]
    public void Serialize_emits_steam_sized_ids_as_strings_to_keep_precision()
    {
        var snap = new GameSnapshot("NMapScreen", new RunSnapshot(true, false, 1),
            [new PlayerSnapshot(76561198000000001UL, "IRONCLAD", 99, 10, [], true)], []);
        var (state, _) = StateSerializer.Serialize(snap);
        Assert.Equal("76561198000000001", (string?)state["players"]![0]!["id"]);
    }

    [Theory]
    [InlineData("NMapScreen", "map")]
    [InlineData("NMainMenu", "main_menu")]
    [InlineData("NCardRewardSelectionScreen", "card_reward_selection")]
    [InlineData("NCombatRoom", "combat_room")]
    [InlineData(null, "none")]
    [InlineData("", "none")]
    [InlineData("Nope", "nope")]
    public void ScreenName_normalizes_godot_class_names(string? typeName, string expected)
    {
        Assert.Equal(expected, StateSerializer.ScreenName(typeName));
    }

    [Fact]
    public void Serialize_without_run_has_empty_players()
    {
        var snap = new GameSnapshot("NMainMenu", new RunSnapshot(false, false, 0), [], []);
        var (state, _) = StateSerializer.Serialize(snap);
        Assert.Equal("main_menu", (string?)state["screen"]);
        Assert.Empty(state["players"]!.AsArray());
        Assert.False((bool)state["run"]!["active"]!);
    }
}
