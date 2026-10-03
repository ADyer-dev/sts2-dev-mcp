using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sts2DevBridge.Core;

/// <summary>Run control actions. The wire names are snake_case (see <see cref="RunActionRequest.Wire"/>).</summary>
public enum RunAction
{
    /// <summary>Pick this copy's character on the character select screen.</summary>
    SelectCharacter,

    /// <summary>Co-op client: mark the local player ready (the embark button).</summary>
    Ready,

    /// <summary>Host or solo: optionally pick a character and seed, then embark; the run begins once everyone is ready.</summary>
    StartRun,

    /// <summary>Host or solo: abandon the run in progress (ends on the game over screen).</summary>
    AbandonRun,

    /// <summary>Any copy, any screen: exit the game through its own quit path.</summary>
    Quit,
}

/// <summary>
/// One validated run control request. The same rules run in the server (before any connection) and in the bridge
/// (before any main-thread work), so neither side trusts the other's input.
/// </summary>
/// <param name="Action">The action.</param>
/// <param name="Character">Character model entry (e.g. IRONCLAD); required for select_character, optional for start_run.</param>
/// <param name="Seed">Run seed, start_run only.</param>
public sealed partial record RunActionRequest(RunAction Action, string? Character, string? Seed)
{
    /// <summary>Longest accepted request body.</summary>
    public const int MaxBodyLength = 256;

    private static readonly (RunAction Action, string Wire)[] Names =
    [
        (RunAction.SelectCharacter, "select_character"),
        (RunAction.Ready, "ready"),
        (RunAction.StartRun, "start_run"),
        (RunAction.AbandonRun, "abandon_run"),
        (RunAction.Quit, "quit"),
    ];

    /// <summary>Comma-separated wire names, for error messages and tool descriptions.</summary>
    public static string WireNames => string.Join(", ", Names.Select(n => n.Wire));

    /// <summary>Wire name of <paramref name="action"/>.</summary>
    public static string Wire(RunAction action) => Names.First(n => n.Action == action).Wire;

    /// <summary>Validates raw arguments into a request. Returns false with the offending field named.</summary>
    public static bool TryCreate(string? action, string? character, string? seed, out RunActionRequest? request, out string error)
    {
        request = null;
        error = "";
        var match = Names.Where(n => n.Wire == action).ToList();
        if (match.Count != 1) { error = $"action must be one of {WireNames}"; return false; }
        var act = match[0].Action;

        if (character is not null && !CharacterPattern().IsMatch(character))
        {
            error = "character must be a character id like IRONCLAD (A-Z, 0-9, _; up to 32 chars)";
            return false;
        }
        if (act == RunAction.SelectCharacter && character is null) { error = "character is required for select_character"; return false; }
        if (act is RunAction.Ready or RunAction.AbandonRun or RunAction.Quit && character is not null) { error = $"character is not allowed for {Wire(act)}"; return false; }

        if (seed is not null && !SeedPattern().IsMatch(seed)) { error = "seed must be 1-20 letters or digits"; return false; }
        if (act != RunAction.StartRun && seed is not null) { error = $"seed is only allowed for start_run, not {Wire(act)}"; return false; }

        request = new RunActionRequest(act, character, seed);
        return true;
    }

    /// <summary>
    /// Parses the json body <c>{"action": .., "character"?: .., "seed"?: ..}</c>: string values only, no other keys,
    /// at most <see cref="MaxBodyLength"/> chars, then the same rules as <see cref="TryCreate"/>.
    /// </summary>
    public static bool TryParseJson(string body, out RunActionRequest? request, out string error)
    {
        request = null;
        if (body.Length > MaxBodyLength) { error = $"body is too long (max {MaxBodyLength} chars)"; return false; }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (JsonNode.Parse(body) is not JsonObject obj) { error = "body must be a json object"; return false; }
            foreach (var (key, node) in obj)
            {
                if (key is not ("action" or "character" or "seed")) { error = $"unknown key '{Truncate(key)}'; allowed: action, character, seed"; return false; }
                if (node is null) continue;
                if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String) { error = $"{key} must be a string"; return false; }
                values[key] = v.GetValue<string>();
            }
        }
        // duplicate keys surface as ArgumentException while enumerating
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            error = "body is not valid json (or repeats a key)";
            return false;
        }
        return TryCreate(values.GetValueOrDefault("action"), values.GetValueOrDefault("character"), values.GetValueOrDefault("seed"), out request, out error);
    }

    /// <summary>Json body for this request; only present values are included.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["action"] = Wire(Action) };
        if (Character is not null) o["character"] = Character;
        if (Seed is not null) o["seed"] = Seed;
        return o;
    }

    private static string Truncate(string s) => s.Length <= 32 ? s : s[..32];

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,31}$")]
    private static partial Regex CharacterPattern();

    [GeneratedRegex("^[A-Za-z0-9]{1,20}$")]
    private static partial Regex SeedPattern();
}
