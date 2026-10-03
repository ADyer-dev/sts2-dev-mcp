using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sts2DevBridge.Core;

/// <summary>
/// Turns a <see cref="GameSnapshot"/> into the state contract of <c>.claude/verify/README.md</c>:
/// <c>screen</c>, <c>run{active,coop,floor}</c>, <c>players[]</c>, <c>ui{collection:[...]}</c>.
/// Mod contributions are sanitized here; bad keys or values become warnings, never exceptions.
/// </summary>
public static partial class StateSerializer
{
    /// <summary>Longest string value kept; longer ones are truncated.</summary>
    public const int MaxStringLength = 256;

    /// <summary>Most properties kept from one node.</summary>
    public const int MaxPropsPerNode = 64;

    /// <summary>Most contributing nodes read per snapshot.</summary>
    public const int MaxContributions = 256;

    /// <summary>Highest array index a dotted key may address.</summary>
    public const int MaxArrayIndex = 63;

    // largest integer javascript consumers can hold exactly (2^53 - 1)
    private const ulong MaxSafeInteger = 9_007_199_254_740_991UL;

    // vanilla player fields a mod may not overwrite
    private static readonly HashSet<string> ReservedPlayerKeys = ["index", "id", "character", "gold", "deck_size", "potion_slots", "potions", "local"];

    /// <summary>Builds the contract object and the list of dropped or clamped contribution values.</summary>
    public static (JsonObject State, List<string> Warnings) Serialize(GameSnapshot snap)
    {
        var warnings = new List<string>();
        var players = new JsonArray();
        for (var i = 0; i < snap.Players.Count; i++) players.Add(PlayerNode(i, snap.Players[i]));

        var collections = new SortedDictionary<string, List<(int Order, int Seq, JsonObject Item)>>(StringComparer.Ordinal);
        var contributions = snap.Contributions;
        if (contributions.Count > MaxContributions)
        {
            warnings.Add($"{contributions.Count} contributing nodes; only the first {MaxContributions} were read");
            contributions = contributions.Take(MaxContributions).ToList();
        }

        for (var seq = 0; seq < contributions.Count; seq++)
        {
            var c = contributions[seq];
            if (c.Player is int pi)
            {
                if (pi < 0 || pi >= players.Count) { warnings.Add($"contribution for player {pi} ignored: only {players.Count} players"); continue; }
                ApplyProps((JsonObject)players[pi]!, c.Props, $"players[{pi}]", ReservedPlayerKeys, warnings);
            }
            else if (c.Collection is string name && CollectionPattern().IsMatch(name))
            {
                var item = new JsonObject();
                ApplyProps(item, c.Props, $"ui.{name}", null, warnings);
                if (!collections.TryGetValue(name, out var list)) collections[name] = list = [];
                list.Add((c.Order, seq, item));
            }
            else
            {
                warnings.Add($"contribution ignored: collection '{Truncate(c.Collection ?? "null", 40)}' must match [a-z0-9_]{{1,32}} or a player index must be set");
            }
        }

        var ui = new JsonObject();
        foreach (var (name, items) in collections)
            ui[name] = new JsonArray(items.OrderBy(x => x.Order).ThenBy(x => x.Seq).Select(x => (JsonNode?)x.Item).ToArray());

        var state = new JsonObject
        {
            ["screen"] = ScreenName(snap.ScreenTypeName),
            ["run"] = new JsonObject { ["active"] = snap.Run.Active, ["coop"] = snap.Run.Coop, ["floor"] = Math.Max(0, snap.Run.Floor) },
            ["players"] = players,
            ["ui"] = ui,
        };
        return (state, warnings);
    }

    /// <summary>
    /// Godot class name to a snake_case screen id: a leading N prefix and a trailing Screen are dropped
    /// (NMapScreen to map, NMainMenu to main_menu). Null or empty is <c>none</c>.
    /// </summary>
    public static string ScreenName(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName)) return "none";
        var name = typeName;
        if (name.Length > 1 && name[0] == 'N' && char.IsUpper(name[1])) name = name[1..];
        if (name.Length > "Screen".Length && name.EndsWith("Screen", StringComparison.Ordinal)) name = name[..^"Screen".Length];
        var sb = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch) && i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))) sb.Append('_');
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static JsonObject PlayerNode(int index, PlayerSnapshot p)
    {
        var potions = new JsonArray();
        foreach (var slot in p.PotionSlots) potions.Add(slot is null ? null : new JsonObject { ["id"] = Truncate(slot, MaxStringLength) });
        return new JsonObject
        {
            ["index"] = index,
            // steam ids exceed 2^53 and would lose precision as a json number in node; keep them exact as strings
            ["id"] = p.NetId <= MaxSafeInteger ? JsonValue.Create((long)p.NetId) : JsonValue.Create(p.NetId.ToString()),
            ["character"] = p.Character is null ? null : Truncate(p.Character, MaxStringLength),
            ["gold"] = Math.Max(0, p.Gold),
            ["deck_size"] = Math.Max(0, p.DeckSize),
            ["potion_slots"] = p.PotionSlots.Count,
            ["potions"] = potions,
            // mod-owned (draw-the-spire); null until a mod publishes them through a player contribution
            ["drawing_color"] = null,
            ["cursor"] = null,
            ["local"] = p.Local,
        };
    }

    /// <summary>Writes sanitized props into <paramref name="target"/>, expanding dotted keys.</summary>
    private static void ApplyProps(JsonObject target, IReadOnlyDictionary<string, object?> props, string where, HashSet<string>? reserved, List<string> warnings)
    {
        var count = 0;
        foreach (var (key, raw) in props.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (++count > MaxPropsPerNode) { warnings.Add($"{where}: more than {MaxPropsPerNode} props; the rest were dropped"); break; }
            if (key.Length > 64 || !KeyPattern().IsMatch(key)) { warnings.Add($"{where}: key '{Truncate(key, 40)}' dropped (use lowercase a-z0-9_ segments joined by dots)"); continue; }
            var segments = key.Split('.');
            if (segments.Length > 4) { warnings.Add($"{where}.{key}: deeper than 4 segments, dropped"); continue; }
            if (reserved is not null && reserved.Contains(segments[0])) { warnings.Add($"{where}.{key}: '{segments[0]}' is a vanilla field and cannot be overridden"); continue; }
            if (!TryConvert(raw, out var value, out var truncated)) { warnings.Add($"{where}.{key}: unsupported value type {raw?.GetType().Name}, dropped"); continue; }
            if (truncated) warnings.Add($"{where}.{key}: string truncated to {MaxStringLength} chars");
            if (!TrySet(target, segments, value)) warnings.Add($"{where}.{key}: conflicts with another key's shape, dropped");
        }
    }

    /// <summary>Walks or creates objects (name segments) and arrays (numeric segments) and sets the leaf.</summary>
    private static bool TrySet(JsonNode root, string[] segments, JsonNode? value)
    {
        JsonNode current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var last = i == segments.Length - 1;
            var seg = segments[i];
            var nextIsIndex = !last && IsIndex(segments[i + 1], out _);
            if (IsIndex(seg, out var idx))
            {
                if (current is not JsonArray arr) return false;
                while (arr.Count <= idx) arr.Add(null);
                if (last) { arr[idx] = value; return true; }
                arr[idx] ??= nextIsIndex ? new JsonArray() : new JsonObject();
                current = arr[idx]!;
            }
            else
            {
                if (current is not JsonObject obj) return false;
                if (last)
                {
                    // a leaf may replace a null placeholder but never an existing container
                    if (obj[seg] is JsonObject or JsonArray) return false;
                    obj[seg] = value;
                    return true;
                }
                var child = obj[seg];
                if (child is null) obj[seg] = child = nextIsIndex ? new JsonArray() : new JsonObject();
                current = child;
            }
            if (!last && (nextIsIndex ? current is not JsonArray : current is not JsonObject)) return false;
        }
        return false;
    }

    private static bool IsIndex(string seg, out int idx) => int.TryParse(seg, out idx) && idx is >= 0 and <= MaxArrayIndex && seg == idx.ToString();

    /// <summary>Accepts json primitives only; strings are truncated, non-finite doubles rejected.</summary>
    private static bool TryConvert(object? raw, out JsonNode? value, out bool truncated)
    {
        truncated = false;
        value = null;
        switch (raw)
        {
            case null: return true;
            case string s:
                truncated = s.Length > MaxStringLength;
                value = JsonValue.Create(Truncate(s, MaxStringLength));
                return true;
            case bool b: value = JsonValue.Create(b); return true;
            case int or long or short or byte or sbyte or ushort or uint:
                value = JsonValue.Create(Convert.ToInt64(raw)); return true;
            case ulong u when u <= long.MaxValue: value = JsonValue.Create((long)u); return true;
            case float or double:
                var d = Convert.ToDouble(raw);
                if (!double.IsFinite(d)) return false;
                value = JsonValue.Create(d); return true;
            default: return false;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    [GeneratedRegex("^[a-z0-9_]+(\\.[a-z0-9_]+)*$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[a-z0-9_]{1,32}$")]
    private static partial Regex CollectionPattern();
}
