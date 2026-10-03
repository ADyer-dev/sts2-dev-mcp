using System.Globalization;
using System.Text.RegularExpressions;

namespace Sts2DevBridge.Core;

/// <summary>A dev-console command that passed <see cref="ConsoleCommandPolicy"/>.</summary>
/// <param name="Name">Lower-case command name from <see cref="ConsoleCommandPolicy.AllowedCommands"/>.</param>
/// <param name="Args">Canonical arguments (gold as a plain integer, potion ids upper-case, help names lower-case).</param>
public sealed record ConsoleCommand(string Name, IReadOnlyList<string> Args)
{
    /// <summary>The exact line handed to the game console: name and args joined by single spaces.</summary>
    public string Line => Args.Count == 0 ? Name : $"{Name} {string.Join(' ', Args)}";
}

/// <summary>
/// Allowlist and argument rules for <c>game_console</c>. The server applies them at its boundary and the bridge
/// applies them again before touching the game, so a caller that skips the server gains nothing.
/// Verified against the decompiled DevConsole: <c>gold &lt;amount:int&gt;</c> (GoldConsoleCmd, networked),
/// <c>potion &lt;id&gt;</c> (PotionConsoleCmd, upper snake case, networked) and <c>help [cmd]</c> (built into
/// DevConsole, read-only, local). Anything else is rejected.
/// </summary>
public static partial class ConsoleCommandPolicy
{
    /// <summary>Commands the bridge will run.</summary>
    public static readonly IReadOnlySet<string> AllowedCommands = new HashSet<string>(StringComparer.Ordinal) { "gold", "potion", "help" };

    /// <summary>Longest accepted input line.</summary>
    public const int MaxLineLength = 128;

    /// <summary>Gold delta range; the game accepts any int, a dev test never needs more.</summary>
    public const int MinGold = -9999, MaxGold = 9999;

    /// <summary>
    /// Parses and validates one console line. Never throws.
    /// </summary>
    /// <param name="line">Raw input such as <c>gold 100</c>.</param>
    /// <param name="isKnownPotion">Optional catalog check for potion ids (the bridge passes the game's ids); null skips it.</param>
    /// <param name="command">The canonical command when valid.</param>
    /// <param name="error">An actionable reason when invalid.</param>
    public static bool TryParse(string? line, Func<string, bool>? isKnownPotion, out ConsoleCommand? command, out string error)
    {
        command = null;
        error = "";
        if (string.IsNullOrWhiteSpace(line)) { error = "command is empty; " + Usage; return false; }
        if (line.Length > MaxLineLength) { error = $"command is longer than {MaxLineLength} characters"; return false; }
        // the game splits on ' ' only and logs the line; control characters would smuggle extra lines into both
        foreach (var ch in line)
            if (char.IsControl(ch)) { error = "command contains control characters; use plain spaces"; return false; }

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = tokens[0].ToLowerInvariant();
        var args = tokens.Skip(1).ToArray();
        if (!AllowedCommands.Contains(name)) { error = $"'{Trim(tokens[0])}' is not allowed; {Usage}"; return false; }

        string[]? canonical = name switch
        {
            "gold" => Gold(args, out error),
            "potion" => Potion(args, isKnownPotion, out error),
            "help" => Help(args, out error),
            _ => null,
        };
        if (canonical is null) return false;
        command = new ConsoleCommand(name, canonical);
        return true;
    }

    /// <summary>One-line summary of the allowed commands, appended to every rejection.</summary>
    public static string Usage => $"allowed: gold <{MinGold}..{MaxGold}>, potion <POTION_ID>, help [command]";

    private static string[]? Gold(string[] args, out string error)
    {
        error = "";
        // AllowLeadingSign only: no hex, thousands separators, decimals or whitespace tricks
        if (args.Length == 1 && int.TryParse(args[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var amount) && amount is >= MinGold and <= MaxGold)
            return [amount.ToString(CultureInfo.InvariantCulture)];
        error = $"gold takes one integer amount in {MinGold}..{MaxGold}, e.g. gold 100";
        return null;
    }

    private static string[]? Potion(string[] args, Func<string, bool>? isKnownPotion, out string error)
    {
        error = "";
        if (args.Length != 1 || !IdPattern().IsMatch(args[0]))
        {
            error = "potion takes one id in upper snake case, e.g. potion FIRE_POTION";
            return null;
        }
        var id = args[0].ToUpperInvariant();
        if (isKnownPotion is not null && !isKnownPotion(id))
        {
            error = $"unknown potion id '{id}'; use an id from compendium_list kind=potion";
            return null;
        }
        return [id];
    }

    private static string[]? Help(string[] args, out string error)
    {
        error = "";
        if (args.Length == 0) return [];
        if (args.Length == 1 && NamePattern().IsMatch(args[0])) return [args[0].ToLowerInvariant()];
        error = "help takes at most one command name, e.g. help gold";
        return null;
    }

    /// <summary>Echoed user input is shortened so an error message stays one readable line.</summary>
    private static string Trim(string s) => s.Length <= 32 ? s : s[..32] + "...";

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,31}$")]
    private static partial Regex NamePattern();
}
