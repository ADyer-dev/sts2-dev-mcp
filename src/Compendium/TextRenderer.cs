using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sts2DevMcp.Compendium;

/// <summary>
/// Renders the game's SmartFormat description templates ("Deal {Damage:diff()} damage.") to plain text from the static
/// values the extractor found, so a reader gets "Deal 6 damage." without running the game. Covers every format the
/// vanilla tables use: plain vars, diff/inverseDiff/abs/n pass-throughs, energyIcons, starIcons, percentMore/Less,
/// plural, cond, choose, show (upgrade-only text) and bool branches. A placeholder whose value is unknown at
/// extraction time (runtime-calculated vars, power stack amounts) is left verbatim and reported, never guessed.
/// </summary>
public static partial class TextRenderer
{
    /// <summary>Rendered text plus the placeholder names that stayed unresolved.</summary>
    public sealed record Result(string Text, List<string> Unresolved);

    /// <summary>Resolves a template variable to a decimal, bool or string; null means unknown.</summary>
    public delegate object? Lookup(string name);

    /// <summary>Renders one template; <paramref name="upgraded"/> drives the IfUpgraded and show() branches.</summary>
    public static Result Render(string template, Lookup lookup, bool upgraded)
    {
        var unresolved = new List<string>();
        var text = Fragment(template, lookup, upgraded, null, unresolved, 0);
        return new Result(Collapse(StripTags(text)), unresolved.Distinct().ToList());
    }

    /// <summary>Drops bbcode colour and effect tags; energy and star icons were already turned into words.</summary>
    public static string StripTags(string s) => Tag().Replace(Img().Replace(s, ""), "");

    /// <summary>Squeezes doubled spaces left behind by empty branches and trims the ends.</summary>
    private static string Collapse(string s) => Spaces().Replace(s.Replace("\r", "").Replace('\n', ' '), " ").Replace(" .", ".").Replace(" ,", ",").Trim();

    [GeneratedRegex(@"\[img\][^\[]*\[/img\]")] private static partial Regex Img();
    [GeneratedRegex(@"\[/?[A-Za-z_]+(?:=[^\]]*)?\]")] private static partial Regex Tag();
    [GeneratedRegex(@"[ \t]{2,}")] private static partial Regex Spaces();
    [GeneratedRegex(@"^\s*(>=|<=|!=|==|>|<)\s*(-?\d+(?:\.\d+)?)\?(.*)$", RegexOptions.Singleline)] private static partial Regex CondArm();
    [GeneratedRegex(@"^([A-Za-z]+)\(([^)]*)\)(?::(.*))?$", RegexOptions.Singleline)] private static partial Regex NamedWithArgs();
    [GeneratedRegex(@"^(plural|cond|show|choose):(.*)$", RegexOptions.Singleline)] private static partial Regex NamedWithoutArgs();

    private static string Fragment(string s, Lookup lookup, bool upgraded, object? current, List<string> unresolved, int depth)
    {
        if (depth > 8) return s;
        var sb = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            var open = s.IndexOf('{', i);
            if (open < 0) { sb.Append(s, i, s.Length - i); break; }
            var close = MatchingBrace(s, open);
            if (close < 0) { sb.Append(s, i, s.Length - i); break; }
            sb.Append(s, i, open - i);
            var inner = s[(open + 1)..close];
            var colon = inner.IndexOf(':');
            var name = colon < 0 ? inner : inner[..colon];
            var format = colon < 0 ? null : inner[(colon + 1)..];
            object? value;
            if (name.Length == 0) value = current;
            else if (name == "IfUpgraded") value = upgraded;
            else value = lookup(name);
            if (value is null)
            {
                unresolved.Add(name.Length == 0 ? "{}" : name);
                sb.Append(s, open, close - open + 1);
            }
            else sb.Append(Format(value, format, lookup, upgraded, unresolved, depth));
            i = close + 1;
        }
        return sb.ToString();
    }

    private static string Format(object value, string? format, Lookup lookup, bool upgraded, List<string> unresolved, int depth)
    {
        if (format is null) return Str(value);
        string Sub(string part) => Fragment(part, lookup, upgraded, value, unresolved, depth + 1);

        if (NamedWithArgs().Match(format) is { Success: true } m)
        {
            var arg = m.Groups[2].Value;
            var rest = m.Groups[3].Success ? m.Groups[3].Value : null;
            switch (m.Groups[1].Value)
            {
                case "diff" or "inverseDiff" or "n": return Str(value);
                case "abs": return value is decimal d ? Str(Math.Abs(d)) : Str(value);
                case "energyIcons":
                    // energyIcons(1) on the energyPrefix string draws one icon; on a number it draws that many (or "N" + icon)
                    if (int.TryParse(arg, out var icons)) return icons == 1 ? "Energy" : $"{icons} Energy";
                    return $"{Str(value)} Energy";
                case "starIcons": return value is decimal st && st == 1 ? "1 Star" : $"{Str(value)} Stars";
                case "percentMore": return value is decimal pm ? Str(Math.Round((pm - 1m) * 100m)) : Str(value);
                case "percentLess": return value is decimal pl ? Str(Math.Round((1m - pl) * 100m)) : Str(value);
                case "choose":
                    {
                        // {TargetType:choose(AllEnemies): to ALL enemies|}: the part whose option matches the value, else the extra last part
                        var options = arg.Split('|');
                        var parts = SplitTop(rest ?? "");
                        var idx = Array.IndexOf(options, Str(value));
                        if (idx >= 0 && idx < parts.Count) return Sub(parts[idx]);
                        return parts.Count > options.Length ? Sub(parts[^1]) : "";
                    }
            }
        }
        if (NamedWithoutArgs().Match(format) is { Success: true } n)
        {
            var parts = SplitTop(n.Groups[2].Value);
            switch (n.Groups[1].Value)
            {
                case "plural":
                    {
                        // english rule: two parts are one|other, three are zero|one|other
                        var v = value as decimal? ?? 0m;
                        if (parts.Count >= 3) return Sub(v == 0 ? parts[0] : v == 1 ? parts[1] : parts[2]);
                        return Sub(v == 1 ? parts[0] : parts[^1]);
                    }
                case "show": return upgraded ? Sub(parts[0]) : parts.Count > 1 ? Sub(parts[1]) : "";
                case "cond":
                    {
                        // {Attacks:cond:>1?{Attacks} Attacks are|Attack is}: first satisfied arm wins, a part without an operator is the default
                        foreach (var part in parts)
                        {
                            var arm = CondArm().Match(part);
                            if (!arm.Success) return Sub(part);
                            var rhs = decimal.Parse(arm.Groups[2].Value, NumberStyles.Number, CultureInfo.InvariantCulture);
                            var lhs = value switch { decimal d => d, bool b => b ? 1m : 0m, _ => (decimal?)null };
                            if (lhs is { } l && Compare(arm.Groups[1].Value, l, rhs)) return Sub(arm.Groups[3].Value);
                        }
                        return "";
                    }
            }
        }
        // no named formatter: {Bool:yes|no} picks by truth, {N:one|other} by count
        var alts = SplitTop(format);
        if (alts.Count > 1)
        {
            return value switch
            {
                bool b => Sub(b ? alts[0] : alts[1]),
                decimal v when alts.Count >= 3 => Sub(v == 0 ? alts[0] : v == 1 ? alts[1] : alts[2]),
                decimal v => Sub(v == 1 ? alts[0] : alts[^1]),
                _ => Sub(alts[0]),
            };
        }
        return value is bool only ? (only ? Sub(alts[0]) : "") : Str(value);
    }

    private static bool Compare(string op, decimal a, decimal b) => op switch
    {
        ">" => a > b,
        "<" => a < b,
        ">=" => a >= b,
        "<=" => a <= b,
        "==" => a == b,
        "!=" => a != b,
        _ => false,
    };

    private static string Str(object value) => value switch
    {
        decimal d => (d == decimal.Truncate(d) ? decimal.Truncate(d) : d).ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => value.ToString() ?? "",
    };

    /// <summary>Splits on '|' outside braces, so nested placeholders keep their own alternatives.</summary>
    private static List<string> SplitTop(string s)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}') depth--;
            else if (s[i] == '|' && depth == 0) { parts.Add(s[start..i]); start = i + 1; }
        }
        parts.Add(s[start..]);
        return parts;
    }

    private static int MatchingBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }
}
