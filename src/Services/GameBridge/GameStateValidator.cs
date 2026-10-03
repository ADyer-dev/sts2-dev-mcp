using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>A bridge response that passed validation.</summary>
/// <param name="State">Sanitized state in the verify harness contract shape.</param>
/// <param name="Instance">Instance name the bridge reported.</param>
/// <param name="CapturedUtc">When the bridge took the snapshot.</param>
/// <param name="Warnings">Bridge warnings plus values the server dropped.</param>
public sealed record ValidatedState(JsonObject State, string Instance, string CapturedUtc, string[] Warnings);

/// <summary>
/// Boundary check for bridge responses: the vanilla contract fields are type-checked strictly (a mismatch is a bridge
/// bug and fails the call), mod-published values are free-form but sanitized (primitive leaves, bounded depth and
/// size, control characters stripped) and dropped with a warning when unsafe. <c>drawing_color</c> and <c>cursor</c>
/// are mod-owned too, so a wrong type there drops that field with a warning and never fails the call.
/// </summary>
public static partial class GameStateValidator
{
    /// <summary>Longest string kept.</summary>
    public const int MaxStringLength = 256;

    private const int MaxPlayers = 8;
    private const int MaxSlots = 32;
    private const int MaxItems = 256;
    private const int MaxKeys = 64;
    private const int MaxFreeDepth = 3;
    private const int MaxWarnings = 50;

    private static readonly HashSet<string> PlayerKeys = ["index", "id", "character", "gold", "deck_size", "potion_slots", "potions", "drawing_color", "cursor", "local"];

    /// <summary>Parses and validates one response body against the record it was fetched from.</summary>
    /// <exception cref="GameBridgeException">bridge_invalid_response with the first offending path.</exception>
    public static ValidatedState Validate(string body, DiscoveryRecord expected)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch (JsonException) { throw Invalid("response is not json"); }
        if (root is not JsonObject env) throw Invalid("response is not a json object");

        var protocol = Int(env["protocol"], "protocol");
        if (protocol != BridgeProtocol.Version)
            throw Invalid($"bridge speaks protocol {protocol}, this server expects {BridgeProtocol.Version}; rebuild and redeploy the bridge from the same sts2-dev-mcp checkout");
        if (Int(env["pid"], "pid") != expected.Pid)
            throw Invalid($"bridge pid {env["pid"]} does not match discovery pid {expected.Pid}; another process holds the port, restart the game");

        var warnings = new List<string>();
        if (env["warnings"] is JsonArray bridgeWarnings)
            foreach (var w in bridgeWarnings.Take(MaxWarnings)) if (w is JsonValue v && v.TryGetValue<string>(out var s)) warnings.Add(Clean(s));

        if (env["state"] is not JsonObject state) throw Invalid("state is missing or not an object");
        var outState = new JsonObject
        {
            ["screen"] = Str(state["screen"], "state.screen"),
            ["run"] = Run(state["run"]),
            ["players"] = Players(state["players"], warnings),
            ["ui"] = Ui(state["ui"], warnings),
        };
        foreach (var key in state.Select(kv => kv.Key).Where(k => !outState.ContainsKey(k)))
            warnings.Add($"state.{Clean(key)}: not part of the contract, dropped");

        var instance = env["instance"] is JsonValue iv && iv.TryGetValue<string>(out var inst) ? Clean(inst) : expected.Instance;
        var captured = env["captured_utc"] is JsonValue cv && cv.TryGetValue<string>(out var cap) ? Clean(cap) : "";
        return new ValidatedState(outState, instance, captured, warnings.Take(MaxWarnings).ToArray());
    }

    private static JsonObject Run(JsonNode? node)
    {
        if (node is not JsonObject run) throw Invalid("state.run is missing or not an object");
        return new JsonObject
        {
            ["active"] = Bool(run["active"], "state.run.active"),
            ["coop"] = Bool(run["coop"], "state.run.coop"),
            ["floor"] = NonNegative(run["floor"], "state.run.floor"),
        };
    }

    private static JsonArray Players(JsonNode? node, List<string> warnings)
    {
        if (node is not JsonArray arr) throw Invalid("state.players is missing or not an array");
        if (arr.Count > MaxPlayers) throw Invalid($"state.players has {arr.Count} entries; at most {MaxPlayers} are plausible");
        var outArr = new JsonArray();
        for (var i = 0; i < arr.Count; i++)
        {
            var at = $"state.players[{i}]";
            if (arr[i] is not JsonObject p) throw Invalid($"{at} is not an object");
            var potionsIn = p["potions"] as JsonArray ?? throw Invalid($"{at}.potions is missing or not an array");
            if (potionsIn.Count > MaxSlots) throw Invalid($"{at}.potions has more than {MaxSlots} slots");
            var potions = new JsonArray();
            for (var s = 0; s < potionsIn.Count; s++)
            {
                if (potionsIn[s] is null) { potions.Add(null); continue; }
                if (potionsIn[s] is not JsonObject pot) throw Invalid($"{at}.potions[{s}] must be null or {{id}}");
                potions.Add(new JsonObject { ["id"] = Str(pot["id"], $"{at}.potions[{s}].id") });
            }

            var outP = new JsonObject
            {
                ["index"] = NonNegative(p["index"], $"{at}.index"),
                ["id"] = PlayerId(p["id"], $"{at}.id"),
                ["character"] = NullableStr(p["character"], $"{at}.character"),
                ["gold"] = NonNegative(p["gold"], $"{at}.gold"),
                ["deck_size"] = NonNegative(p["deck_size"], $"{at}.deck_size"),
                ["potion_slots"] = Bounded(p["potion_slots"], $"{at}.potion_slots", MaxSlots),
                ["potions"] = potions,
                ["drawing_color"] = LenientStr(p["drawing_color"], $"{at}.drawing_color", warnings),
                ["cursor"] = Cursor(p["cursor"], $"{at}.cursor", warnings),
                ["local"] = Bool(p["local"], $"{at}.local"),
            };
            // extra keys are mod-published; keep them sanitized
            foreach (var (key, value) in p.Where(kv => !PlayerKeys.Contains(kv.Key)))
                AddFree(outP, key, value, $"{at}", warnings);
            outArr.Add(outP);
        }
        return outArr;
    }

    /// <summary>Mod-owned string: null stays null, any other type is dropped with a warning.</summary>
    private static string? LenientStr(JsonNode? node, string at, List<string> warnings)
    {
        if (node is null) return null;
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String) return Clean(v.GetValue<string>());
        warnings.Add($"{at}: must be a string or null, dropped");
        return null;
    }

    /// <summary>
    /// Mod-owned cursor: {tint: string|null, tinted: bool}. A wrong shape drops the whole cursor, extra keys are
    /// dropped individually; both leave a warning.
    /// </summary>
    private static JsonObject? Cursor(JsonNode? node, string at, List<string> warnings)
    {
        if (node is null) return null;
        if (node is not JsonObject c) { warnings.Add($"{at}: must be null or an object {{tint,tinted}}, dropped"); return null; }
        foreach (var key in c.Select(kv => kv.Key).Where(k => k is not ("tint" or "tinted")))
            warnings.Add($"{at}.{Clean(key)}: not part of the cursor contract, dropped");
        var tintOk = c["tint"] is null || c["tint"] is JsonValue t && t.GetValueKind() == JsonValueKind.String;
        var tinted = c["tinted"] as JsonValue;
        if (!tintOk || tinted is null || tinted.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            warnings.Add($"{at}: needs tint (string or null) and tinted (boolean), dropped");
            return null;
        }
        return new JsonObject { ["tint"] = NullableStr(c["tint"], $"{at}.tint"), ["tinted"] = tinted.GetValue<bool>() };
    }

    private static JsonObject Ui(JsonNode? node, List<string> warnings)
    {
        if (node is not JsonObject ui) throw Invalid("state.ui is missing or not an object");
        var outUi = new JsonObject();
        foreach (var (name, value) in ui)
        {
            if (!CollectionPattern().IsMatch(name)) { warnings.Add($"state.ui.{Clean(name)}: invalid collection name, dropped"); continue; }
            if (value is not JsonArray items) { warnings.Add($"state.ui.{name}: not an array, dropped"); continue; }
            var outItems = new JsonArray();
            foreach (var item in items.Take(MaxItems))
            {
                if (item is not JsonObject obj) { warnings.Add($"state.ui.{name}: non-object item dropped"); continue; }
                var outObj = new JsonObject();
                foreach (var (key, v) in obj.Take(MaxKeys)) AddFree(outObj, key, v, $"state.ui.{name}[{outItems.Count}]", warnings);
                outItems.Add(outObj);
            }
            outUi[name] = outItems;
        }
        return outUi;
    }

    /// <summary>Copies one free-form value when its key, depth and leaves are safe; otherwise warns and skips it.</summary>
    private static void AddFree(JsonObject target, string key, JsonNode? value, string at, List<string> warnings)
    {
        if (!KeyPattern().IsMatch(key)) { warnings.Add($"{at}: key '{Clean(key)}' dropped"); return; }
        if (Depth(value) > MaxFreeDepth) { warnings.Add($"{at}.{key}: nested deeper than {MaxFreeDepth}, dropped"); return; }
        target[key] = Sanitize(value);
    }

    private static int Depth(JsonNode? node) => node switch
    {
        JsonObject o => 1 + (o.Count == 0 ? 0 : o.Max(kv => Depth(kv.Value))),
        JsonArray a => 1 + (a.Count == 0 ? 0 : a.Max(Depth)),
        _ => 0,
    };

    private static JsonNode? Sanitize(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => new JsonObject(o.Where(kv => KeyPattern().IsMatch(kv.Key)).Take(MaxKeys)
            .Select(kv => KeyValuePair.Create(kv.Key, Sanitize(kv.Value)))),
        JsonArray a => new JsonArray(a.Take(MaxItems).Select(Sanitize).ToArray()),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(Clean(v.GetValue<string>())),
        JsonValue v => v.DeepClone(),
        _ => null,
    };

    private static JsonNode PlayerId(JsonNode? node, string at)
    {
        // number for fastmp ids; digit string for steam ids above 2^53
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<long>(out var n) && n >= 0) return JsonValue.Create(n);
        if (node is JsonValue s && s.GetValueKind() == JsonValueKind.String && DigitsPattern().IsMatch(s.GetValue<string>())) return JsonValue.Create(s.GetValue<string>());
        throw Invalid($"{at} must be a non-negative integer or a digit string");
    }

    private static int Int(JsonNode? node, string at) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : throw Invalid($"{at} must be an integer");

    private static int NonNegative(JsonNode? node, string at) => Int(node, at) is var n and >= 0 ? n : throw Invalid($"{at} must be >= 0");

    private static int Bounded(JsonNode? node, string at, int max) => NonNegative(node, at) is var n && n <= max ? n : throw Invalid($"{at} must be <= {max}");

    private static bool Bool(JsonNode? node, string at) =>
        node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValue<bool>() : throw Invalid($"{at} must be a boolean");

    private static string Str(JsonNode? node, string at) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? Clean(v.GetValue<string>()) : throw Invalid($"{at} must be a string");

    private static string? NullableStr(JsonNode? node, string at) => node is null ? null : Str(node, at);

    /// <summary>Strips control characters and caps length.</summary>
    private static string Clean(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, MaxStringLength));
        foreach (var ch in s)
        {
            if (char.IsControl(ch)) continue;
            if (sb.Length == MaxStringLength) break;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static GameBridgeException Invalid(string message) => new(GameBridgeErrors.InvalidResponse, message);

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[a-z0-9_]{1,32}$")]
    private static partial Regex CollectionPattern();

    [GeneratedRegex("^[0-9]{1,20}$")]
    private static partial Regex DigitsPattern();
}
