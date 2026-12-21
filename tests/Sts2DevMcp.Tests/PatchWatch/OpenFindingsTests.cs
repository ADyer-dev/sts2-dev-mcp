using Sts2DevMcp.Services;
using Sts2DevMcp.Services.PatchWatch;
using Sts2DevMcp.Tools;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>
/// Raising a mod's min_game_version must not hide what the port skipped: findings stay until handled or dismissed.
/// Game: v0.111.0 (live), v0.113.0 adds WhittlingKnife and changes the patched Hub.Run, v0.115.0 adds Twine.
/// </summary>
public sealed class OpenFindingsTests : IDisposable
{
    private readonly PatchWatchFixture _fx = new();

    public OpenFindingsTests()
    {
        _fx.WriteVersion("main", "v0.111.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"), ("Hub", "void Run() {}"));
        _fx.Commit("main-v0.111.0");
        _fx.WriteVersion("public-beta", "v0.113.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"), ("WhittlingKnife", "d"), ("Hub", "void Run(int x) {}"));
        _fx.Commit("public-beta-v0.113.0");
        _fx.WriteVersion("public-beta", "v0.115.0", ("Twine", "e"));
        _fx.Commit("public-beta-v0.115.0");
    }

    public void Dispose() => _fx.Dispose();

    [Fact]
    public async Task ASkippedTypeStaysFlaggedAfterTheVersionIsRaised()
    {
        var repo = PortedMod("0.111.0", "0.115.0");

        var impact = await Analyze(repo);

        Assert.Equal(impact.FromTag, impact.ToTag);
        Assert.Equal([("v0.113.0", "WhittlingKnife"), ("v0.115.0", "Twine")], ListFindings(impact));
    }

    [Fact]
    public async Task AModThatStartedLaterIsNotAskedAboutOlderTypes()
    {
        var impact = await Analyze(PortedMod("0.113.0", "0.115.0"));
        Assert.Equal([("v0.115.0", "Twine")], ListFindings(impact));
    }

    [Fact]
    public async Task ATypeInAnyListOfTheModIsHandled()
    {
        var repo = PortedMod("0.111.0", "0.115.0");
        _fx.WriteList(repo, "OtherList.cs", "Anchor", "Lantern", "Pear", "WhittlingKnife", "Twine");
        Assert.Empty(ListFindings(await Analyze(repo)));
    }

    [Fact]
    public async Task ALaterVersionKeepsTheIdOfAnOpenFinding()
    {
        var repo = PortedMod("0.111.0", "0.113.0");
        var toward115 = await Analyze(repo);
        _fx.WriteManifest(repo, "0.115.0");
        var after115 = await Analyze(repo);
        Assert.Equal(IdFor(toward115, "WhittlingKnife"), IdFor(after115, "WhittlingKnife"));
    }

    [Fact]
    public async Task DismissedTypesAndFindingsStaySilentUntilRestored()
    {
        var repo = PortedMod("0.111.0", "0.115.0");
        await Report();
        var twine = IdFor(await Analyze(repo), "Twine");

        await PatchTools.PatchDismiss(_fx.Ws, repo, findingIds: [twine], types: ["WhittlingKnife"]);
        Assert.Empty(ListFindings(await Analyze(repo)));
        // the report the alert hook reads follows at once, not at the next pass
        Assert.All(PatchWatchRunner.ReadReport(_fx.Ws)!.Mods, m => Assert.Empty(ListFindings(m)));

        await PatchTools.PatchDismiss(_fx.Ws, repo, findingIds: [twine], types: ["WhittlingKnife"], restore: true);
        Assert.Equal(2, ListFindings(await Analyze(repo)).Count);
    }

    [Fact]
    public async Task DismissingAnUnknownNameIsAnError()
    {
        var repo = PortedMod("0.111.0", "0.115.0");
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => PatchTools.PatchDismiss(_fx.Ws, repo, types: ["WhitlingKnife"]));
    }

    [Fact]
    public async Task ASkippedHarmonyFindingStaysUntilThePatchFileChanges()
    {
        var repo = _fx.Mod("0.111.0");
        WritePatch(repo, "");
        await Report();
        Assert.Contains(HarmonyFindings(await Analyze(repo)), f => f.Details.Contains("Hub.Run"));

        _fx.WriteManifest(repo, "0.115.0");
        await Report();
        await Report();
        var open = Assert.Single(HarmonyFindings(await Analyze(repo)));

        WritePatch(repo, "// checked against the new signature");
        Assert.Empty(HarmonyFindings(await Analyze(repo)));

        // another checkout of the old file (a branch switch) is not lost for good
        WritePatch(repo, "");
        await PatchTools.PatchDismiss(_fx.Ws, repo, findingIds: [open.Id]);
        Assert.Empty(HarmonyFindings(await Analyze(repo)));
    }

    [Fact]
    public async Task AHarmonyPatchFixedDuringThePortIsNotCarriedOver()
    {
        var repo = _fx.Mod("0.111.0");
        WritePatch(repo, "");
        await Report();
        Assert.Single(HarmonyFindings(await Analyze(repo)));
        WritePatch(repo, "// fixed");
        await Report();
        _fx.WriteManifest(repo, "0.115.0");
        Assert.Empty(HarmonyFindings(await Analyze(repo)));
    }

    [Fact]
    public async Task ExplicitTagsReportOnlyThatRange()
    {
        var impact = await PatchImpactService.AnalyzeModAsync(_fx.Ws, PortedMod("0.111.0", "0.115.0"),
            new ImpactRequest(FromTag: "public-beta-v0.113.0", ToTag: "public-beta-v0.115.0", SiblingThreshold: 3), CancellationToken.None);
        Assert.Equal([("v0.115.0", "Twine")], ListFindings(impact));
    }

    private Task<ModImpact> Analyze(string repo) =>
        PatchImpactService.AnalyzeModAsync(_fx.Ws, repo, new ImpactRequest(SiblingThreshold: 3), CancellationToken.None);

    /// <summary>One watch pass without the game install, network or issue parts.</summary>
    private async Task Report()
    {
        File.WriteAllText(PatchWatchPaths.ConfigPath(_fx.Ws), "{\"siblingThreshold\":3}");
        var report = await PatchImpactService.BuildReportAsync(_fx.Ws, new PatchWatchConfig { SiblingThreshold = 3 }, [], [],
            ["main", "public-beta"], CancellationToken.None);
        PatchWatchRunner.WriteReport(_fx.Ws, report);
    }

    /// <summary>A mod with a list whose git history starts at one game version and is now ported to another.</summary>
    private string PortedMod(string first, string now)
    {
        var repo = _fx.Mod(first);
        _fx.CommitMod(repo);
        _fx.WriteManifest(repo, now);
        return repo;
    }

    private static void WritePatch(string repo, string comment) => File.WriteAllText(Path.Combine(repo, "HubPatch.cs"),
        $"using HarmonyLib;\nusing {PatchWatchFixture.Relics};\n{comment}\n[HarmonyPatch(typeof(Hub), \"Run\")] class HubPatch {{ }}");

    private static List<(string, string)> ListFindings(ModImpact impact) => impact.Findings
        .Where(f => f.Kind == FindingKinds.NewInEnumeratedNamespace)
        .SelectMany(f => f.NewTypes.Select(n => (f.Version, n.TypeName))).ToList();

    private static List<Finding> HarmonyFindings(ModImpact impact) =>
        impact.Findings.Where(f => f.Kind == FindingKinds.HarmonyTargetChanged).ToList();

    private static string IdFor(ModImpact impact, string type) =>
        Assert.Single(impact.Findings, f => f.NewTypes.Any(n => n.TypeName == type)).Id;
}
