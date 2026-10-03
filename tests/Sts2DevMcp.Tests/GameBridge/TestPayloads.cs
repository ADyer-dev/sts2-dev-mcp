using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>canned bridge envelopes shaped like the verify harness contract.</summary>
internal static class TestPayloads
{
    /// <summary>process start time the fake records claim.</summary>
    public static readonly DateTime Started = new(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>a discovery record for a fake instance.</summary>
    public static DiscoveryRecord Record(int pid = 4242, int port = 1, string instance = "host", string token = "tok") =>
        new(BridgeProtocol.Version, pid, port, token, instance, "2026-10-03T00:00:00Z", "v0.111.0");

    /// <summary>a valid two-player envelope; mutate the returned node to make it malformed.</summary>
    public static JsonObject Envelope(int pid = 4242, string instance = "host") => new()
    {
        ["protocol"] = BridgeProtocol.Version,
        ["instance"] = instance,
        ["pid"] = pid,
        ["captured_utc"] = "2026-10-03T00:00:01Z",
        ["warnings"] = new JsonArray(),
        ["state"] = new JsonObject
        {
            ["screen"] = "map",
            ["run"] = new JsonObject { ["active"] = true, ["coop"] = true, ["floor"] = 1 },
            ["players"] = new JsonArray
            {
                Player(0, 1, "IRONCLAD", 99, local: true, potion: "FIRE_POTION"),
                Player(1, 1000, "SILENT", 120, local: false, potion: null),
            },
            ["ui"] = new JsonObject
            {
                ["player_panels"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["player"] = 1, ["visible"] = true, ["gold_label"] = "120", ["gold_value"] = 120, ["deck_count"] = 10,
                        ["potion_slots"] = new JsonArray { new JsonObject { ["empty"] = true, ["id"] = null } },
                    },
                },
            },
        },
    };

    /// <summary>one player record.</summary>
    public static JsonObject Player(int index, long id, string? character, int gold, bool local, string? potion) => new()
    {
        ["index"] = index,
        ["id"] = id,
        ["character"] = character,
        ["gold"] = gold,
        ["deck_size"] = 10,
        ["potion_slots"] = 3,
        ["potions"] = new JsonArray { potion is null ? null : new JsonObject { ["id"] = potion }, null, null },
        ["drawing_color"] = "#e04040",
        ["cursor"] = new JsonObject { ["tint"] = "#e04040", ["tinted"] = true },
        ["local"] = local,
    };
}
