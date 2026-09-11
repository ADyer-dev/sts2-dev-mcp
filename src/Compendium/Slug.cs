using System.Text.RegularExpressions;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// Ports the game's <c>StringHelper.Slugify</c> so a class name maps to the same model id the game and its
/// localization tables use: <c>LeafSlimeS</c> becomes <c>LEAF_SLIME_S</c>, <c>TheKinBoss</c> becomes <c>THE_KIN_BOSS</c>.
/// The camel-case split is the game's exact regex, including the <c>\G</c> alternation that also splits runs of
/// capitals; a different split would silently miss every localization lookup.
/// </summary>
public static partial class Slug
{
    [GeneratedRegex(@"([A-Za-z0-9]|\G(?!^))([A-Z])")]
    private static partial Regex CamelCase();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[^A-Z0-9_]")]
    private static partial Regex Special();

    /// <summary>Upper snake-case id for a type name, e.g. <c>StrikeIronclad</c> to <c>STRIKE_IRONCLAD</c>.</summary>
    public static string Of(string typeName)
    {
        var split = CamelCase().Replace(typeName.Trim(), "$1_$2");
        var upper = Whitespace().Replace(split.ToUpperInvariant(), "_");
        return Special().Replace(upper, "");
    }

    /// <summary>Lower snake-case stem used by art file names, e.g. <c>strike_ironclad</c>.</summary>
    public static string Lower(string typeName) => Of(typeName).ToLowerInvariant();
}
