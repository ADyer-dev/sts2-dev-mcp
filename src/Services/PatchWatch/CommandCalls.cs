using System.Text.RegularExpressions;

namespace Sts2DevMcp.Services.PatchWatch;

/// <summary>
/// The game's <c>*Cmd</c> calls in a type's source (<c>PowerCmd.Apply</c>, <c>CreatureCmd.GainBlock</c>). Gameplay
/// effects go through these commands, so two relics that await the same command usually feed the same mod machinery.
/// </summary>
public static partial class CommandCalls
{
    /// <summary>Pattern shared with <c>git grep -o</c>; keep it ERE-compatible.</summary>
    public const string GrepPattern = "[A-Za-z]+Cmd\\.[A-Za-z]+";

    [GeneratedRegex(@"\b([A-Za-z]+Cmd)\.([A-Za-z]+)")]
    private static partial Regex CallRegex();

    /// <summary>Distinct <c>XCmd.Method</c> names in <paramref name="source"/>.</summary>
    public static HashSet<string> Extract(string source) =>
        CallRegex().Matches(source).Select(m => $"{m.Groups[1].Value}.{m.Groups[2].Value}").ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Groups <c>git grep -o &lt;tag&gt;</c> output (<c>tag:folder/path:match</c>) by path. <paramref name="prefix"/> is
    /// the <c>tag:folder/</c> part, dropped so paths are relative to the branch folder.
    /// </summary>
    public static Dictionary<string, IReadOnlySet<string>> ParseGitGrep(string output, string prefix)
    {
        var byPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var raw in output.Replace("\r", "").Split('\n'))
        {
            if (!raw.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = raw[prefix.Length..];
            var colon = rest.LastIndexOf(':');
            if (colon <= 0) continue;
            var path = rest[..colon];
            if (!byPath.TryGetValue(path, out var set)) byPath[path] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(rest[(colon + 1)..].Trim());
        }
        return byPath.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value, StringComparer.Ordinal);
    }
}
