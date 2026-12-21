using Sts2DevMcp.Services;
using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>
/// Acceptance check against the real workspace: replaying spire-qol's v0.111.0 -> v0.113.0 port must flag Whittling
/// Knife for the relic tracker. Returns early on machines without the decompiled tags or the mod repo.
/// </summary>
[Trait("Category", "Workspace")]
public sealed class RealWorkspaceImpactTests
{
    [Fact]
    public async Task QolPortTo0113FlagsWhittlingKnifeForTheRelicTracker()
    {
        Workspace ws;
        try { ws = Workspace.Discover(); } catch (InvalidOperationException) { return; }
        var qol = Path.Combine(ws.Root, "sts2-spire-qol");
        var tags = await PatchImpactService.ListTagsAsync(ws, CancellationToken.None);
        if (!Directory.Exists(qol) || !tags.Contains("main-v0.111.0") || !tags.Contains("main-v0.113.0")) return;

        var impact = await PatchImpactService.AnalyzeModAsync(ws, qol,
            new ImpactRequest(FromTag: "main-v0.111.0", ToTag: "main-v0.113.0"), CancellationToken.None);

        var finding = Assert.Single(impact.Findings, f =>
            f.Kind == FindingKinds.NewInEnumeratedNamespace && f.File.EndsWith("TrackedRelics.cs", StringComparison.Ordinal) &&
            f.Namespace == "MegaCrit.Sts2.Core.Models.Relics");
        var knife = Assert.Single(finding.NewTypes, n => n.TypeName == "WhittlingKnife");
        Assert.Contains("PowerCmd.Apply", knife.SharedCommands);

        // relevance, not volume: a whole port should produce a short list worth alerting on
        Assert.InRange(new PatchWatchConfig().Relevant(impact).Length, 1, 15);
    }
}
