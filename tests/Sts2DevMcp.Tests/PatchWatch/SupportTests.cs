using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>Version tags, patch notes, command extraction, issue text and remote parsing.</summary>
public sealed class SupportTests
{
    private static readonly string[] Tags = ["main-v0.111.0", "main-v0.113.0", "main-v0.113.1", "beta-v0.116.0", "main-v0.114.0", "main-v0.115.0"];

    [Theory]
    [InlineData("0.113.0", "main-v0.113.0")]
    [InlineData("0.112.0", "main-v0.111.0")]
    [InlineData("v0.114.0", "main-v0.114.0")]
    [InlineData("0.100.0", null)]
    public void BaselineIsTheExactOrNewestOlderTag(string min, string? expected) =>
        Assert.Equal(expected, VersionTags.BaselineTag(Tags, "main", min));

    [Fact]
    public void NewestTagIsByVersionNotListOrder() => Assert.Equal("main-v0.115.0", VersionTags.NewestTag(Tags, "main"));

    [Fact]
    public void CommandCallsAreExtracted()
    {
        var calls = CommandCalls.Extract("await PowerCmd.Apply<AimPower>(ctx); await CreatureCmd.GainBlock(c, b, null); Flash();");
        Assert.Equal(new HashSet<string> { "PowerCmd.Apply", "CreatureCmd.GainBlock" }, calls);
    }

    [Fact]
    public void GitGrepOutputGroupsByPath()
    {
        const string output = "main-v0.113.0:main/sts2/A/X.cs:PowerCmd.Apply\nmain-v0.113.0:main/sts2/A/X.cs:CreatureCmd.Heal\nmain-v0.113.0:main/sts2/A/Y.cs:PowerCmd.Apply\n";
        var byPath = CommandCalls.ParseGitGrep(output, "main-v0.113.0");
        Assert.Equal(2, byPath["main/sts2/A/X.cs"].Count);
        Assert.Single(byPath["main/sts2/A/Y.cs"]);
    }

    [Theory]
    [InlineData("WhittlingKnife", "Whittling Knife")]
    [InlineData("MrStruggles", "Mr Struggles")]
    [InlineData("TheAbacus", "The Abacus")]
    public void DisplayNamesSplitPascalCase(string type, string display) => Assert.Equal(display, PatchNotesMatcher.DisplayName(type));

    [Fact]
    public void SteamNewsParsesAnnouncementsAndStripsBbCode()
    {
        const string json = """
            {"appnews":{"appid":2868840,"newsitems":[
              {"gid":"1","title":"Patch 0.113","url":"https://x.test/1","date":1763000000,"feedname":"steam_community_announcements","contents":"[list][*][b]Whittling Knife[/b]: new relic[/list]"},
              {"gid":"2","title":"Review","url":"https://x.test/2","date":1763000001,"feedname":"pcgamer","contents":"Whittling Knife is great"}
            ]}}
            """;
        var notes = SteamNews.Parse(json);
        var note = Assert.Single(notes);
        Assert.DoesNotContain("[b]", note.Contents);
        Assert.Single(PatchNotesMatcher.Mentions("WhittlingKnife", notes));
        Assert.Empty(PatchNotesMatcher.Mentions("Anchor", notes));
    }

    [Fact]
    public void SingleWordNamesMatchOnlyCapitalizedAndLongEnough()
    {
        var notes = new[] { new PatchNote("1", "t", "u", DateTimeOffset.UnixEpoch, "Fixed modded saves. Offering now costs 5 HP. Sai is fine.") };
        Assert.Empty(PatchNotesMatcher.Mentions("Modded", notes));
        Assert.Single(PatchNotesMatcher.Mentions("Offering", notes));
        Assert.Empty(PatchNotesMatcher.Mentions("Sai", notes));
    }

    [Fact]
    public void OneMentionPerTypeEvenWhenManyNotesNameIt()
    {
        var notes = Enumerable.Range(0, 5).Select(i => new PatchNote($"{i}", $"t{i}", $"u{i}", DateTimeOffset.UnixEpoch, "Whittling Knife changed")).ToArray();
        Assert.Single(PatchNotesMatcher.Mentions("WhittlingKnife", notes));
    }

    [Theory]
    [InlineData("https://github.com/ADyer-dev/sts2-spire-qol.git", "ADyer-dev/sts2-spire-qol")]
    [InlineData("git@github.com:ADyer-dev/sts2-spire-qol.git", "ADyer-dev/sts2-spire-qol")]
    [InlineData("https://github.com/ADyer-dev/sts2-spire-qol", "ADyer-dev/sts2-spire-qol")]
    [InlineData("https://gitlab.com/a/b.git", null)]
    public void GitHubRemotesParse(string url, string? slug) => Assert.Equal(slug, IssueComposer.ParseRemote(url)?.Slug);

    [Fact]
    public void IssuesOnlyGoToReposOwnedByTheActiveAccount()
    {
        Assert.True(IssueComposer.OwnedBy(new GitHubRepo("ADyer-dev", "x"), "adyer-dev"));
        Assert.False(IssueComposer.OwnedBy(new GitHubRepo("someone-else", "x"), "ADyer-dev"));
    }

    [Theory]
    [InlineData("high", "medium", true)]
    [InlineData("medium", "medium", true)]
    [InlineData("low", "medium", false)]
    [InlineData("low", "low", true)]
    public void SeverityThreshold(string severity, string min, bool expected) =>
        Assert.Equal(expected, Severity.AtLeast(severity, min));

    [Fact]
    public void IssueBodyCarriesTheDedupMarkerAndPlainBullets()
    {
        var finding = new Finding("abc123def456", FindingKinds.NewInEnumeratedNamespace, "medium", "src/TrackedRelics.cs",
            "MegaCrit.Sts2.Core.Models.Relics", "2 new types", "Add them", [],
            [new NewTypeEvidence("WhittlingKnife", "p", ["PowerCmd.Apply"], ["ReptileTrinket"])], [], []);
        var impact = new ModImpact("SpireQol", "C:/r", "0.111.0", "main-v0.111.0", "main-v0.113.0", "ADyer-dev/sts2-spire-qol", [finding], null);

        var (title, body) = IssueComposer.Compose(impact, finding);

        Assert.Contains("0.113.0", title);
        Assert.Contains(IssueComposer.Marker("abc123def456"), body);
        Assert.Contains("- WhittlingKnife", body);
        Assert.DoesNotContain("**", body);
        Assert.DoesNotContain("\n#", body);
    }
}
