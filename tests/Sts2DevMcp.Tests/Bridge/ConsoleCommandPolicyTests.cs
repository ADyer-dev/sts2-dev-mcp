using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>allowlist and argument validation shared by the server boundary and the bridge route.</summary>
public class ConsoleCommandPolicyTests
{
    private static ConsoleCommand Ok(string line, Func<IdKind, string, bool>? known = null)
    {
        Assert.True(ConsoleCommandPolicy.TryParse(line, known, out var cmd, out var err), err);
        return cmd!;
    }

    private static string Bad(string? line, Func<IdKind, string, bool>? known = null)
    {
        Assert.False(ConsoleCommandPolicy.TryParse(line, known, out var cmd, out var err));
        Assert.Null(cmd);
        Assert.False(string.IsNullOrEmpty(err));
        return err;
    }

    /// <summary>catalog with one known id per kind.</summary>
    private static bool Catalog(IdKind kind, string id) => (kind, id) switch
    {
        (IdKind.Potion, "FIRE_POTION") => true,
        (IdKind.Encounter, "AXEBOTS_NORMAL") => true,
        (IdKind.Power, "STRENGTH_POWER") => true,
        (IdKind.Card, "STRIKE_IRONCLAD") => true,
        _ => false,
    };

    [Theory]
    [InlineData("gold 100", "gold 100")]
    [InlineData("  GOLD   250 ", "gold 250")]
    [InlineData("gold -50", "gold -50")]
    [InlineData("gold +5", "gold 5")]
    [InlineData("gold 9999", "gold 9999")]
    [InlineData("gold -9999", "gold -9999")]
    [InlineData("potion fire_potion", "potion FIRE_POTION")]
    [InlineData("potion ENTROPIC_BREW", "potion ENTROPIC_BREW")]
    [InlineData("help", "help")]
    [InlineData("help gold", "help gold")]
    [InlineData("help POTION", "help potion")]
    [InlineData("help fight", "help fight")]
    public void Accepts_allowlisted_commands_and_canonicalizes(string line, string canonical)
    {
        Assert.Equal(canonical, Ok(line).Line);
    }

    [Theory]
    [InlineData("fight axebots_normal", "fight AXEBOTS_NORMAL")]
    [InlineData("FIGHT  AXEBOTS_NORMAL ", "fight AXEBOTS_NORMAL")]
    [InlineData("power strength_power 2 0", "power STRENGTH_POWER 2 0")]
    [InlineData("power STRENGTH_POWER -99 15", "power STRENGTH_POWER -99 15")]
    [InlineData("power STRENGTH_POWER +99 +1", "power STRENGTH_POWER 99 1")]
    [InlineData("power STRENGTH_POWER 007 03", "power STRENGTH_POWER 7 3")]
    [InlineData("block 10", "block 10")]
    [InlineData("block 0", "block 0")]
    [InlineData("block 999 15", "block 999 15")]
    [InlineData("block +5 1", "block 5 1")]
    [InlineData("block -0", "block 0")]
    [InlineData("card strike_ironclad", "card STRIKE_IRONCLAD")]
    [InlineData("card STRIKE_IRONCLAD hand", "card STRIKE_IRONCLAD Hand")]
    [InlineData("card STRIKE_IRONCLAD DRAW", "card STRIKE_IRONCLAD Draw")]
    [InlineData("card STRIKE_IRONCLAD discard", "card STRIKE_IRONCLAD Discard")]
    [InlineData("card STRIKE_IRONCLAD eXhAuSt", "card STRIKE_IRONCLAD Exhaust")]
    public void Accepts_combat_commands_and_canonicalizes(string line, string canonical)
    {
        Assert.Equal(canonical, Ok(line).Line);
        // the same lines pass against a catalog that knows the ids
        Assert.Equal(canonical, Ok(line, Catalog).Line);
    }

    [Fact]
    public void Exposes_name_and_args()
    {
        var cmd = Ok("potion fire_potion");
        Assert.Equal("potion", cmd.Name);
        Assert.Equal(["FIRE_POTION"], cmd.Args);
        var power = Ok("power strength_power -3 2");
        Assert.Equal("power", power.Name);
        Assert.Equal(["STRENGTH_POWER", "-3", "2"], power.Args);
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("die")]
    [InlineData("win")]
    [InlineData("getlogs x")]
    [InlineData("dump")]
    [InlineData("clear")]
    [InlineData("exit")]
    [InlineData("unlock all")]
    [InlineData("cloud")]
    [InlineData("travel 1")]
    [InlineData("room shop")]
    [InlineData("act 2")]
    [InlineData("damage 10 1")]
    [InlineData("heal 10")]
    [InlineData("godmode")]
    [InlineData("relic BURNING_BLOOD")]
    [InlineData("remove_card STRIKE_IRONCLAD")]
    public void Rejects_commands_outside_the_allowlist(string line)
    {
        var err = Bad(line);
        Assert.Contains("allowed", err);
        Assert.Contains("gold", err);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_empty_input(string? line) => Bad(line);

    [Theory]
    [InlineData("gold")]
    [InlineData("gold 1 2")]
    [InlineData("gold abc")]
    [InlineData("gold 1.5")]
    [InlineData("gold 10000")]
    [InlineData("gold -10000")]
    [InlineData("gold 99999999999")]
    [InlineData("gold 0x10")]
    [InlineData("gold 1,000")]
    public void Rejects_bad_gold_amounts(string line) => Bad(line);

    [Theory]
    [InlineData("potion")]
    [InlineData("potion A B")]
    [InlineData("potion 1FIRE")]
    [InlineData("potion fire-potion")]
    [InlineData("potion ../x")]
    [InlineData("potion " + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Rejects_malformed_potion_ids(string line) => Bad(line);

    [Theory]
    [InlineData("fight")]
    [InlineData("fight A B")]
    [InlineData("fight 1AXE")]
    [InlineData("fight axe-bots")]
    [InlineData("fight ../x")]
    public void Rejects_bad_fight_args(string line) => Assert.Contains("fight", Bad(line));

    [Theory]
    [InlineData("power")]
    [InlineData("power STRENGTH_POWER")]
    [InlineData("power STRENGTH_POWER 2")]
    [InlineData("power STRENGTH_POWER 2 0 1")]
    [InlineData("power STRENGTH_POWER 100 0")]
    [InlineData("power STRENGTH_POWER -100 0")]
    [InlineData("power STRENGTH_POWER 2 16")]
    [InlineData("power STRENGTH_POWER 2 -1")]
    [InlineData("power STRENGTH_POWER 1.5 0")]
    [InlineData("power STRENGTH_POWER 0x2 0")]
    [InlineData("power STRENGTH_POWER two 0")]
    [InlineData("power strength-power 2 0")]
    [InlineData("power 2 STRENGTH_POWER 0")]
    public void Rejects_bad_power_args(string line) => Assert.Contains("power", Bad(line));

    [Theory]
    [InlineData("block")]
    [InlineData("block -1")]
    [InlineData("block -5 0")]
    [InlineData("block 1000")]
    [InlineData("block 10 16")]
    [InlineData("block 10 -1")]
    [InlineData("block 10 1 2")]
    [InlineData("block 1.5")]
    [InlineData("block 1,000")]
    [InlineData("block ten")]
    [InlineData("block 10 x")]
    public void Rejects_bad_block_args(string line) => Assert.Contains("block", Bad(line));

    [Theory]
    [InlineData("card")]
    [InlineData("card 1STRIKE")]
    [InlineData("card strike-ironclad")]
    [InlineData("card STRIKE_IRONCLAD Hand 2")]
    public void Rejects_bad_card_args(string line) => Assert.Contains("card", Bad(line));

    [Theory]
    [InlineData("card STRIKE_IRONCLAD Deck")]
    [InlineData("card STRIKE_IRONCLAD Play")]
    [InlineData("card STRIKE_IRONCLAD None")]
    [InlineData("card STRIKE_IRONCLAD 2")]
    [InlineData("card STRIKE_IRONCLAD hands")]
    [InlineData("card STRIKE_IRONCLAD ../x")]
    public void Rejects_piles_outside_the_allowlist(string line) => Assert.Contains("pile", Bad(line));

    [Fact]
    public void Rejects_unknown_ids_when_a_catalog_is_given()
    {
        Assert.Equal("potion FIRE_POTION", Ok("potion fire_potion", Catalog).Line);
        Assert.Contains("NOT_A_POTION", Bad("potion not_a_potion", Catalog));

        var fight = Bad("fight nope_encounter", Catalog);
        Assert.Contains("unknown encounter id 'NOPE_ENCOUNTER'", fight);
        Assert.Contains("kind=encounter", fight);
        Assert.Contains("unknown power id 'NOPE_POWER'", Bad("power nope_power 1 0", Catalog));
        Assert.Contains("unknown card id 'NOPE_CARD'", Bad("card nope_card Hand", Catalog));
    }

    [Fact]
    public void Catalog_is_queried_with_the_kind_of_the_command()
    {
        // an id known only under another kind must not pass
        Assert.Contains("encounter", Bad("fight STRENGTH_POWER", Catalog));
        Assert.Contains("power", Bad("power AXEBOTS_NORMAL 1 0", Catalog));
        Assert.Contains("card", Bad("card FIRE_POTION", Catalog));
        Assert.Contains("potion", Bad("potion STRIKE_IRONCLAD", Catalog));

        var seen = new List<(IdKind, string)>();
        Ok("power strength_power 1 0", (k, id) => { seen.Add((k, id)); return true; });
        Assert.Equal([(IdKind.Power, "STRENGTH_POWER")], seen);
    }

    [Fact]
    public void Range_and_pattern_errors_win_over_the_catalog()
    {
        var calls = 0;
        bool Counting(IdKind k, string id) { calls++; return true; }
        Bad("power STRENGTH_POWER 100 0", Counting);
        Bad("card STRIKE_IRONCLAD Deck", Counting);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Throwing_catalog_is_contained()
    {
        Assert.Contains("catalog", Bad("fight AXEBOTS_NORMAL", (_, _) => throw new InvalidOperationException("boom")));
    }

    [Fact]
    public void Id_kind_of_maps_only_id_commands()
    {
        Assert.Equal(IdKind.Potion, ConsoleCommandPolicy.IdKindOf("potion"));
        Assert.Equal(IdKind.Encounter, ConsoleCommandPolicy.IdKindOf("fight"));
        Assert.Equal(IdKind.Power, ConsoleCommandPolicy.IdKindOf("power"));
        Assert.Equal(IdKind.Card, ConsoleCommandPolicy.IdKindOf("card"));
        Assert.Null(ConsoleCommandPolicy.IdKindOf("gold"));
        Assert.Null(ConsoleCommandPolicy.IdKindOf("block"));
        Assert.Null(ConsoleCommandPolicy.IdKindOf("help"));
    }

    [Fact]
    public void Only_card_power_and_block_need_combat()
    {
        Assert.Equal(["block", "card", "power"], ConsoleCommandPolicy.CombatOnlyCommands.Order().ToArray());
        foreach (var name in new[] { "gold", "potion", "fight", "help" })
            Assert.False(ConsoleCommandPolicy.NeedsCombat(name));
        // the runner passes the first token of the canonical line, which is always lower-case
        Assert.True(ConsoleCommandPolicy.NeedsCombat(Ok("CARD strike_ironclad").Name));
        Assert.Equal("card needs a combat in progress; enter one with fight <ENCOUNTER_ID>", ConsoleCommandPolicy.NeedsCombatMessage("card"));
    }

    [Theory]
    [InlineData("help a b")]
    [InlineData("help ../x")]
    public void Rejects_bad_help_args(string line) => Bad(line);

    [Fact]
    public void Rejects_control_characters_and_overlong_lines()
    {
        Bad("gold 1" + (char)10 + "kill");
        Bad("gold" + (char)9 + "1" + (char)0);
        Bad("block 1" + (char)13 + "0");
        Bad("help " + new string('a', ConsoleCommandPolicy.MaxLineLength));
    }

    [Fact]
    public void Long_unknown_pile_is_trimmed_in_the_error()
    {
        var err = Bad("card STRIKE_IRONCLAD " + new string('p', 60));
        Assert.DoesNotContain(new string('p', 40), err);
    }

    [Fact]
    public void Usage_names_every_allowed_command()
    {
        foreach (var name in ConsoleCommandPolicy.AllowedCommands)
            Assert.Contains(name, ConsoleCommandPolicy.Usage);
    }

    [Fact]
    public void Allowlist_is_exactly_the_seven_commands()
    {
        Assert.Equal(["block", "card", "fight", "gold", "help", "potion", "power"], ConsoleCommandPolicy.AllowedCommands.Order().ToArray());
        Assert.Equal(["Hand", "Draw", "Discard", "Exhaust"], ConsoleCommandPolicy.AllowedPiles);
    }
}
