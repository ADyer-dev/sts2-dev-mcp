using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>
/// Impact across live and beta against a throwaway decompiled repo. Each branch has its own folder, and a renamed tag
/// can hold its code in a folder with another branch's name, so versions are compared by content, not by path.
/// </summary>
public sealed class CrossBranchImpactTests : IDisposable
{
    private readonly PatchWatchFixture _fx = new();

    public CrossBranchImpactTests()
    {
        _fx.WriteVersion("main", "v0.111.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"));
        _fx.Commit("main-v0.111.0");
        // a beta version decompiled while the beta was still labelled main: folder main, tag public-beta
        _fx.WriteVersion("main", "v0.113.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"), ("WhittlingKnife", "d"));
        _fx.Commit("public-beta-v0.113.0");
        Directory.Delete(Path.Combine(_fx.Ws.DecompiledDir, "main"), true);
        _fx.WriteVersion("main", "v0.111.1", ("Anchor", "a"), ("Lantern", "b2"), ("Pear", "c"));
        _fx.WriteVersion("public-beta", "v0.115.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"), ("WhittlingKnife", "d"), ("Twine", "e"));
        _fx.Commit("public-beta-v0.115.0");
        _fx.Tag("main-v0.111.1");
    }

    public void Dispose() => _fx.Dispose();

    [Fact]
    public async Task LiveToBetaComparesContentAcrossFolders()
    {
        var impact = await Analyze(_fx.Mod("0.111.0"), new ImpactRequest("public-beta"));

        Assert.Equal(("main-v0.111.0", "public-beta-v0.115.0", "public-beta"), (impact.FromTag, impact.ToTag, impact.Branch));
        // one finding per version that added types, oldest first
        Assert.Equal(["v0.113.0", "v0.115.0"], impact.Findings.Select(f => f.Version));
        Assert.Equal(["WhittlingKnife", "Twine"], impact.Findings.SelectMany(f => f.NewTypes).Select(n => n.TypeName));
    }

    [Fact]
    public async Task ARenamedTagIsReadFromTheFolderThatHoldsItsVersion()
    {
        var impact = await Analyze(_fx.Mod("0.113.0"), new ImpactRequest("public-beta"));
        Assert.Equal(["Twine"], Assert.Single(impact.Findings).NewTypes.Select(n => n.TypeName));
    }

    [Fact]
    public async Task WithoutABranchTheNewestVersionIsTheTarget() =>
        Assert.Equal("public-beta-v0.115.0", (await Analyze(_fx.Mod("0.111.0"), new ImpactRequest())).ToTag);

    [Fact]
    public async Task AModAheadOfLiveHasNothingToDoThere()
    {
        var impact = await Analyze(_fx.Mod("0.113.0"), new ImpactRequest("main"));
        Assert.Empty(impact.Findings);
        Assert.Contains("v0.111.1", impact.Note);
    }

    [Fact]
    public async Task TheReportCoversEveryBranch()
    {
        _fx.Mod("0.111.0");
        var report = await PatchImpactService.BuildReportAsync(_fx.Ws, new PatchWatchConfig { SiblingThreshold = 3 }, [], [],
            ["main", "public-beta", "never-decompiled"], CancellationToken.None);

        Assert.Equal(["main", "public-beta"], report.Branches);
        Assert.Equal(["main", "public-beta"], report.Mods.Select(m => m.Branch));
        // live only changed Lantern; the new relics exist on beta alone
        Assert.Equal(FindingKinds.ReferencedTypeChanged, Assert.Single(report.Mods[0].Findings).Kind);
        Assert.Contains(report.Warnings, w => w.Contains("never-decompiled"));
    }

    private Task<ModImpact> Analyze(string repo, ImpactRequest request) =>
        PatchImpactService.AnalyzeModAsync(_fx.Ws, repo, request with { SiblingThreshold = 3 }, CancellationToken.None);
}
