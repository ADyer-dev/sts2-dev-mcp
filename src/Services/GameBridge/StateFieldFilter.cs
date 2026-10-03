using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Keeps only the requested subtrees of a validated state. Paths are dot-separated object keys (<c>screen</c>,
/// <c>run.floor</c>, <c>ui.player_panels</c>); array indexing is not supported, so <c>players</c> returns every player.
/// </summary>
public static partial class StateFieldFilter
{
    /// <summary>Returns <paramref name="state"/> unchanged for no fields, otherwise a new object with only those paths.</summary>
    /// <exception cref="GameBridgeException">invalid_argument for a malformed or unknown path.</exception>
    public static JsonObject Apply(JsonObject state, IReadOnlyList<string>? fields)
    {
        if (fields is null || fields.Count == 0) return state;
        var result = new JsonObject();
        foreach (var field in fields)
        {
            if (field is null || !PathPattern().IsMatch(field))
                throw Bad($"field '{field}' is malformed; use dot-separated keys like run.floor (no array indexes)", state);

            var segments = field.Split('.');
            JsonNode? source = state;
            foreach (var seg in segments)
            {
                if (source is not JsonObject obj || !obj.ContainsKey(seg))
                    throw Bad($"field '{field}' does not exist in the state", state);
                source = obj[seg];
            }

            // parents exist as objects in the source (checked above), so any existing parent here is an object too;
            // overlapping paths copy identical values, so their order does not matter
            var target = result;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (target[segments[i]] is not JsonObject next) target[segments[i]] = next = new JsonObject();
                target = next;
            }
            target[segments[^1]] = source?.DeepClone();
        }
        return result;
    }

    private static GameBridgeException Bad(string message, JsonObject state) =>
        new(GameBridgeErrors.InvalidArgument, $"{message}; top-level keys: {string.Join(", ", state.Select(kv => kv.Key))}");

    [GeneratedRegex("^[a-z0-9_]{1,64}(\\.[a-z0-9_]{1,64}){0,4}$")]
    private static partial Regex PathPattern();
}
