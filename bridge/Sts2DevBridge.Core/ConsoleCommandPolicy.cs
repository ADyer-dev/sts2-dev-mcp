using System.Globalization;
using System.Text.RegularExpressions;

namespace Sts2DevBridge.Core;

/// <summary>Game catalogs a console argument id can be checked against.</summary>
public enum IdKind
{
    /// <summary>Potion ids (<c>ModelDb.AllPotions</c>).</summary>
    Potion,

    /// <summary>Encounter ids (<c>ModelDb.AllEncounters</c>).</summary>
    Encounter,

    /// <summary>Power ids (<c>ModelDb.AllPowers</c>).</summary>
    Power,

    /// <summary>Card ids (<c>ModelDb.AllCards</c>).</summary>
    Card,
}

/// <summary>A dev-console command that passed <see cref="ConsoleCommandPolicy"/>.</summary>
/// <param name="Name">Lower-case command name; never one of <see cref="ConsoleCommandPolicy.DeniedCommands"/>.</param>
/// <param name="Args">
/// Arguments. For <see cref="ConsoleCommandPolicy.ValidatedCommands"/> they are canonical (integers in invariant form,
/// ids upper-case, pile names as the PileType enum, help names lower-case); for every other command they are the
/// caller's tokens unchanged, because each game command parses its own arguments.
/// </param>
public sealed record ConsoleCommand(string Name, IReadOnlyList<string> Args)
{
    /// <summary>The exact line handed to the game console: name and args joined by single spaces.</summary>
    public string Line => Args.Count == 0 ? Name : $"{Name} {string.Join(' ', Args)}";
}

/// <summary>
/// Deny-list and argument rules for <c>game_console</c>. The server applies them at its boundary and the bridge
/// applies them again before touching the game, so a caller that skips the server gains nothing.
/// <para>
/// Design: a deny-list, not an allowlist. Every command the game registers runs except
/// <see cref="DeniedCommands"/>, so commands added by a game patch work without a bridge release. The bridge could
/// enumerate the registered commands at runtime (DevConsole keeps them in the private <c>_commands</c> dictionary),
/// but it does not need to: DevConsole.ProcessCommand already answers an unregistered name with a plain
/// "does not exist" failure, and the server applies this same policy without any game to ask.
/// </para>
/// <para>
/// DevConsole.ProcessCommand splits the trimmed line on ' ' and reads only the first token as the command name;
/// it has no separators, so the first token is the only position a denied word can take effect. The generic rule
/// still refuses separator and shell characters so a line never carries a second command for any later parser.
/// </para>
/// <para>
/// Strict validators stay on <see cref="ValidatedCommands"/>, verified against the decompiled DevConsole:
/// <c>gold &lt;amount:int&gt;</c> (GoldConsoleCmd), <c>potion &lt;id&gt;</c> (PotionConsoleCmd),
/// <c>fight &lt;id&gt;</c> (FightConsoleCmd), <c>power &lt;id&gt; &lt;amount:int&gt; &lt;target-index:int&gt;</c>
/// (ApplyPowerConsoleCmd), <c>block &lt;amount:int&gt; [target-index:int]</c> (BlockConsoleCmd, refuses negatives),
/// <c>card &lt;id&gt; [pile]</c> (CardConsoleCmd, PileType parsed case-insensitively) and <c>help [cmd]</c>
/// (built into DevConsole, read-only, local). Every other command gets the generic rule: a name of letters, digits
/// and underscores, at most <see cref="MaxArgs"/> args of at most <see cref="MaxArgLength"/> characters from
/// <c>A-Z a-z 0-9 _ . : + -</c>; the game's own command reports usage errors.
/// </para>
/// </summary>
public static partial class ConsoleCommandPolicy
{
    /// <summary>
    /// Commands that are never run because their effect leaves the local test copy: <c>sentry</c> sends data to
    /// Mega Crit's crash server, <c>cloud</c> deletes Steam Cloud saves, <c>leaderboard</c> uploads scores and
    /// <c>achievement</c> grants Steam achievements. Matched case-insensitively against the command name.
    /// </summary>
    public static readonly IReadOnlySet<string> DeniedCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "sentry", "cloud", "leaderboard", "achievement",
    };

    /// <summary>Commands with strict per-command argument validators; every other allowed command is checked generically.</summary>
    public static readonly IReadOnlySet<string> ValidatedCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "gold", "potion", "fight", "power", "block", "card", "help",
    };

    /// <summary>Longest accepted input line.</summary>
    public const int MaxLineLength = 128;

    /// <summary>Most arguments a generically validated command may carry; no game command reads more than four.</summary>
    public const int MaxArgs = 8;

    /// <summary>Longest single argument of a generically validated command.</summary>
    public const int MaxArgLength = 64;

    /// <summary>Gold delta range; the game accepts any int, a dev test never needs more.</summary>
    public const int MinGold = -9999, MaxGold = 9999;

    /// <summary>Power amount range; negative amounts reduce an existing stack.</summary>
    public const int MinPowerAmount = -99, MaxPowerAmount = 99;

    /// <summary>Block amount range; the game refuses negative block.</summary>
    public const int MinBlock = 0, MaxBlock = 999;

    /// <summary>
    /// Creature index range in combat. The index is global, not relative to the issuing player: it indexes
    /// CombatState.Creatures (allies, players in lobby order, then enemies). The game checks the real count.
    /// </summary>
    public const int MinTargetIndex = 0, MaxTargetIndex = 15;

    /// <summary>
    /// Commands the bridge refuses outside combat. CardConsoleCmd checks only for a run, yet every allowed pile is a
    /// combat pile and throws without one (on every peer in co-op); power and block need a combat state too.
    /// UpgradeCardConsoleCmd checks only for a run and then reads the hand pile, which throws out of combat;
    /// DrawConsoleCmd checks only for a run and then draws from the combat draw pile. Commands that refuse cleanly
    /// on their own (damage, kill, win, energy, stars, afflict, enchant) are left to the game.
    /// </summary>
    public static readonly IReadOnlySet<string> CombatOnlyCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "card", "power", "block", "upgrade", "draw",
    };

    /// <summary>True when <paramref name="commandName"/> must only run while a combat is in progress, whatever its args.</summary>
    /// <param name="commandName">Lower-case command name.</param>
    public static bool NeedsCombat(string commandName) => CombatOnlyCommands.Contains(commandName);

    /// <summary>
    /// True when the canonical <paramref name="line"/> must only run while a combat is in progress: every
    /// <see cref="CombatOnlyCommands"/> line, plus <c>heal &lt;amount&gt; &lt;index&gt;</c>, because HealConsoleCmd reads
    /// CombatManager.DebugOnlyGetState().Allies only when an index is given and that state is null out of combat.
    /// </summary>
    /// <param name="line">A <see cref="ConsoleCommand.Line"/> (lower-case name, single spaces).</param>
    public static bool LineNeedsCombat(string line)
    {
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;
        var name = tokens[0].ToLowerInvariant();
        return NeedsCombat(name) || (name == "heal" && tokens.Length >= 3);
    }

    /// <summary>Refusal text for a combat-only command run outside combat.</summary>
    /// <param name="commandName">Lower-case command name.</param>
    public static string NeedsCombatMessage(string commandName) =>
        $"{commandName} needs a combat in progress; enter one with fight <ENCOUNTER_ID>";

    /// <summary>
    /// Piles <c>card</c> may target, as the exact PileType enum names. None, Play and Deck are left out: None and
    /// Play are not real destinations and Deck changes the run outside combat.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedPiles = ["Hand", "Draw", "Discard", "Exhaust"];

    /// <summary>Catalog the command's id argument belongs to, or null for commands without an id.</summary>
    /// <param name="commandName">Lower-case command name.</param>
    public static IdKind? IdKindOf(string commandName) => commandName switch
    {
        "potion" => IdKind.Potion,
        "fight" => IdKind.Encounter,
        "power" => IdKind.Power,
        "card" => IdKind.Card,
        _ => null,
    };

    /// <summary>
    /// Parses and validates one console line. Never throws.
    /// </summary>
    /// <param name="line">Raw input such as <c>gold 100</c>.</param>
    /// <param name="isKnownId">Optional catalog check (kind, upper-case id); the bridge passes the game's ids, null skips it.</param>
    /// <param name="command">The canonical command when valid.</param>
    /// <param name="error">An actionable reason when invalid.</param>
    public static bool TryParse(string? line, Func<IdKind, string, bool>? isKnownId, out ConsoleCommand? command, out string error)
    {
        command = null;
        error = "";
        if (string.IsNullOrWhiteSpace(line)) { error = "command is empty; " + Usage; return false; }
        if (line.Length > MaxLineLength) { error = $"command is longer than {MaxLineLength} characters"; return false; }
        // the game splits on ' ' only and logs the line; control characters would smuggle extra lines into both
        foreach (var ch in line)
        {
            if (char.IsControl(ch)) { error = "command contains control characters; use plain spaces"; return false; }
            // printable ascii only: unicode spaces and look-alikes would change what the game reads as the name
            if (ch > '~') { error = "command contains non-ascii characters; use printable ascii and plain spaces"; return false; }
        }

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = tokens[0].ToLowerInvariant();
        var args = tokens.Skip(1).ToArray();
        if (DeniedCommands.Contains(name))
        {
            error = $"'{name}' is denied: its effect leaves the local test copy (denied: {string.Join(", ", DeniedCommands)})";
            return false;
        }
        if (!ValidatedCommands.Contains(name))
        {
            var generic = Generic(tokens[0], args, out error);
            if (generic is null) return false;
            command = new ConsoleCommand(name, generic);
            return true;
        }

        string[]? canonical;
        try
        {
            canonical = name switch
            {
                "gold" => Gold(args, out error),
                "potion" => SingleId(args, "potion", "POTION_ID", "FIRE_POTION", IdKind.Potion, isKnownId, out error),
                "fight" => SingleId(args, "fight", "ENCOUNTER_ID", "AXEBOTS_NORMAL", IdKind.Encounter, isKnownId, out error),
                "power" => Power(args, isKnownId, out error),
                "block" => Block(args, out error),
                "card" => Card(args, isKnownId, out error),
                "help" => Help(args, out error),
                _ => null,
            };
        }
        catch (Exception)
        {
            // a throwing catalog callback must not escape; treat it as an unverifiable id
            error = "could not check the id against the game catalog; try again";
            return false;
        }
        if (canonical is null) return false;
        command = new ConsoleCommand(name, canonical);
        return true;
    }

    /// <summary>One-line summary of the rules, appended to empty-input and generic-argument rejections.</summary>
    public static string Usage =>
        $"any game command except {string.Join(", ", DeniedCommands)}; strict forms: gold <{MinGold}..{MaxGold}>, " +
        $"potion <POTION_ID>, fight <ENCOUNTER_ID>, " +
        $"power <POWER_ID> <{MinPowerAmount}..{MaxPowerAmount}> <target {MinTargetIndex}..{MaxTargetIndex}>, " +
        $"block <{MinBlock}..{MaxBlock}> [target {MinTargetIndex}..{MaxTargetIndex}], " +
        $"card <CARD_ID> [{string.Join('|', AllowedPiles)}], help [command]; " +
        $"other commands take at most {MaxArgs} args of A-Z a-z 0-9 _ . : + -";

    /// <summary>
    /// Generic rule for commands without a strict validator: name pattern, arg count and a safe character set.
    /// Args are returned unchanged; the game command parses them and reports its own usage errors.
    /// </summary>
    /// <param name="rawName">The first token as typed (pattern-checked, then lower-cased by the caller).</param>
    /// <param name="args">Remaining tokens.</param>
    /// <param name="error">An actionable reason when invalid.</param>
    private static string[]? Generic(string rawName, string[] args, out string error)
    {
        error = "";
        if (!NamePattern().IsMatch(rawName))
        {
            error = $"'{Trim(rawName)}' is not a command name (letters, digits and underscores, starting with a letter); {Usage}";
            return null;
        }
        if (args.Length > MaxArgs)
        {
            error = $"{rawName.ToLowerInvariant()} has {args.Length} args; at most {MaxArgs} are allowed";
            return null;
        }
        foreach (var arg in args)
        {
            if (GenericArgPattern().IsMatch(arg)) continue;
            error = $"argument '{Trim(arg)}' must be 1..{MaxArgLength} characters of A-Z a-z 0-9 _ . : + - (no separators or quotes)";
            return null;
        }
        return args;
    }

    private static string[]? Gold(string[] args, out string error)
    {
        error = "";
        if (args.Length == 1 && TryInt(args[0], MinGold, MaxGold, out var amount))
            return [Format(amount)];
        error = $"gold takes one integer amount in {MinGold}..{MaxGold}, e.g. gold 100";
        return null;
    }

    /// <summary>Commands whose only argument is one catalog id (potion, fight).</summary>
    private static string[]? SingleId(string[] args, string name, string placeholder, string example, IdKind kind,
        Func<IdKind, string, bool>? isKnownId, out string error)
    {
        error = "";
        if (args.Length != 1 || !IdPattern().IsMatch(args[0]))
        {
            error = $"{name} takes one {placeholder} in upper snake case, e.g. {name} {example}";
            return null;
        }
        var id = CheckId(args[0], kind, isKnownId, out error);
        return id is null ? null : [id];
    }

    private static string[]? Power(string[] args, Func<IdKind, string, bool>? isKnownId, out string error)
    {
        error = "";
        if (args.Length != 3 || !IdPattern().IsMatch(args[0])
            || !TryInt(args[1], MinPowerAmount, MaxPowerAmount, out var amount)
            || !TryInt(args[2], MinTargetIndex, MaxTargetIndex, out var target))
        {
            error = $"power takes POWER_ID, an amount in {MinPowerAmount}..{MaxPowerAmount} and a target index in " +
                    $"{MinTargetIndex}..{MaxTargetIndex}, e.g. power STRENGTH_POWER 2 0";
            return null;
        }
        var id = CheckId(args[0], IdKind.Power, isKnownId, out error);
        return id is null ? null : [id, Format(amount), Format(target)];
    }

    private static string[]? Block(string[] args, out string error)
    {
        error = "";
        if (args.Length is >= 1 and <= 2 && TryInt(args[0], MinBlock, MaxBlock, out var amount))
        {
            if (args.Length == 1) return [Format(amount)];
            if (TryInt(args[1], MinTargetIndex, MaxTargetIndex, out var target)) return [Format(amount), Format(target)];
        }
        error = $"block takes an amount in {MinBlock}..{MaxBlock} and an optional target index in " +
                $"{MinTargetIndex}..{MaxTargetIndex}, e.g. block 10 or block 10 1";
        return null;
    }

    private static string[]? Card(string[] args, Func<IdKind, string, bool>? isKnownId, out string error)
    {
        error = "";
        if (args.Length is < 1 or > 2 || !IdPattern().IsMatch(args[0]))
        {
            error = $"card takes one CARD_ID in upper snake case and an optional pile ({string.Join(", ", AllowedPiles)}), e.g. card STRIKE_IRONCLAD hand";
            return null;
        }
        string? pile = null;
        if (args.Length == 2)
        {
            // exact enum names only, matched case-insensitively like the game's TryParseEnum; numbers never match
            pile = AllowedPiles.FirstOrDefault(p => p.Equals(args[1], StringComparison.OrdinalIgnoreCase));
            if (pile is null)
            {
                error = $"unknown pile '{Trim(args[1])}'; use one of {string.Join(", ", AllowedPiles)}";
                return null;
            }
        }
        var id = CheckId(args[0], IdKind.Card, isKnownId, out error);
        if (id is null) return null;
        return pile is null ? [id] : [id, pile];
    }

    private static string[]? Help(string[] args, out string error)
    {
        error = "";
        if (args.Length == 0) return [];
        if (args.Length == 1 && NamePattern().IsMatch(args[0])) return [args[0].ToLowerInvariant()];
        error = "help takes at most one command name, e.g. help gold";
        return null;
    }

    /// <summary>Upper-cases a pattern-checked id and checks it against the catalog when one is given.</summary>
    private static string? CheckId(string raw, IdKind kind, Func<IdKind, string, bool>? isKnownId, out string error)
    {
        error = "";
        var id = raw.ToUpperInvariant();
        if (isKnownId is not null && !isKnownId(kind, id))
        {
            var noun = kind.ToString().ToLowerInvariant();
            error = $"unknown {noun} id '{Trim(id)}'; use an id from compendium_list kind={noun}";
            return null;
        }
        return id;
    }

    /// <summary>AllowLeadingSign only: no hex, thousands separators, decimals or whitespace tricks.</summary>
    private static bool TryInt(string s, int min, int max, out int value) =>
        int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private static string Format(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Echoed user input is shortened so an error message stays one readable line.</summary>
    private static string Trim(string s) => s.Length <= 32 ? s : s[..32] + "...";

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,31}$")]
    private static partial Regex NamePattern();

    /// <summary>One generic argument: ids, signed integers, seeds and dashed keywords such as loc-override.</summary>
    [GeneratedRegex("^[A-Za-z0-9_.:+-]{1,64}$")]
    private static partial Regex GenericArgPattern();
}
