using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>allowlist and argument validation shared by the server boundary and the bridge route.</summary>
public class ConsoleCommandPolicyTests
{
    private static ConsoleCommand Ok(string line, Func<string, bool>? known = null)
    {
        Assert.True(ConsoleCommandPolicy.TryParse(line, known, out var cmd, out var err), err);
        return cmd!;
    }

    private static string Bad(string? line, Func<string, bool>? known = null)
    {
        Assert.False(ConsoleCommandPolicy.TryParse(line, known, out var cmd, out var err));
        Assert.Null(cmd);
        Assert.False(string.IsNullOrEmpty(err));
        return err;
    }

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
    public void Accepts_allowlisted_commands_and_canonicalizes(string line, string canonical)
    {
        Assert.Equal(canonical, Ok(line).Line);
    }

    [Fact]
    public void Exposes_name_and_args()
    {
        var cmd = Ok("potion fire_potion");
        Assert.Equal("potion", cmd.Name);
        Assert.Equal(["FIRE_POTION"], cmd.Args);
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

    [Fact]
    public void Rejects_unknown_potion_ids_when_a_catalog_is_given()
    {
        var known = new HashSet<string> { "FIRE_POTION" };
        Assert.Equal("potion FIRE_POTION", Ok("potion fire_potion", known.Contains).Line);
        Assert.Contains("NOT_A_POTION", Bad("potion not_a_potion", known.Contains));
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
        Bad("help " + new string('a', ConsoleCommandPolicy.MaxLineLength));
    }

    [Fact]
    public void Allowlist_is_exactly_gold_potion_help()
    {
        Assert.Equal(["gold", "help", "potion"], ConsoleCommandPolicy.AllowedCommands.Order().ToArray());
    }
}
