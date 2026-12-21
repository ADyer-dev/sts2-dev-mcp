using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>Relevance rules: a finding exists only when a change touches something the mod references.</summary>
public sealed class ImpactAnalyzerTests
{
    private const string Relics = "MegaCrit.Sts2.Core.Models.Relics";

    private static VanillaType Relic(string name) => new("sts2", Relics, name, $"sts2/{Relics}/{name}.cs");

    private static TypeChange Change(string name, ChangeKind kind, string ns = Relics) =>
        new("sts2", ns, name, kind, $"sts2/{ns}/{name}.cs");

    private static FileReferences Tracker(params string[] relics) =>
        new("src/TrackedRelics.cs", relics.Select(Relic).ToList(), []);

    private static AnalysisInput Input(IReadOnlyList<TypeChange> changes, IReadOnlyList<FileReferences> files,
        Dictionary<string, IReadOnlySet<string>>? commands = null, IReadOnlyList<PatchNote>? notes = null,
        Dictionary<string, LineDelta>? lines = null, Func<string, string?>? diff = null) =>
        new("SpireQol", "main-v0.111.0", "main-v0.113.0", changes, files,
            commands ?? new Dictionary<string, IReadOnlySet<string>>(), notes ?? [], lines ?? new Dictionary<string, LineDelta>(),
            diff ?? (_ => null), SiblingThreshold: 3);

    [Fact]
    public void NewRelicInANamespaceTheModEnumeratesIsFlaggedAndRankedBySharedCommands()
    {
        var changes = new[] { Change("WhittlingKnife", ChangeKind.Added), Change("Wuppy", ChangeKind.Added) };
        var commands = new Dictionary<string, IReadOnlySet<string>>
        {
            [Relic("WhittlingKnife").Path] = new HashSet<string> { "PowerCmd.Apply" },
            [Relic("Wuppy").Path] = new HashSet<string> { "CardPileCmd.Add" },
            [Relic("ReptileTrinket").Path] = new HashSet<string> { "PowerCmd.Apply" },
            [Relic("Anchor").Path] = new HashSet<string> { "CreatureCmd.GainBlock" },
        };

        var findings = ImpactAnalyzer.Analyze(Input(changes, [Tracker("Anchor", "ReptileTrinket", "Lantern")], commands));

        var f = Assert.Single(findings);
        Assert.Equal(FindingKinds.NewInEnumeratedNamespace, f.Kind);
        Assert.Equal("src/TrackedRelics.cs", f.File);
        Assert.Equal(["WhittlingKnife", "Wuppy"], f.NewTypes.Select(n => n.TypeName));
        Assert.Equal(["PowerCmd.Apply"], f.NewTypes[0].SharedCommands);
        Assert.Equal(["ReptileTrinket"], f.NewTypes[0].SharedWith);
        Assert.Contains("WhittlingKnife", f.Summary);
    }

    [Fact]
    public void FewerReferencesThanTheThresholdIsNotAnEnumeration()
    {
        var findings = ImpactAnalyzer.Analyze(Input([Change("WhittlingKnife", ChangeKind.Added)], [Tracker("Anchor", "Lantern")]));
        Assert.Empty(findings);
    }

    [Fact]
    public void UnrelatedChangesProduceNoFindings()
    {
        var changes = new[] { Change("Bash", ChangeKind.Modified, "MegaCrit.Sts2.Core.Models.Cards"), Change("Lantern", ChangeKind.Modified) };
        var findings = ImpactAnalyzer.Analyze(Input(changes, [Tracker("Anchor")]));
        Assert.Empty(findings);
    }

    [Fact]
    public void RemovedAndChangedReferencedTypesAreFlaggedPerFile()
    {
        var changes = new[] { Change("Anchor", ChangeKind.Removed), Change("Lantern", ChangeKind.Modified), Change("Pear", ChangeKind.Modified) };
        var lines = new Dictionary<string, LineDelta> { [Relic("Lantern").Path] = new(3, 1), [Relic("Pear").Path] = new(0, 0) };

        var findings = ImpactAnalyzer.Analyze(Input(changes, [Tracker("Anchor", "Lantern", "Pear")], lines: lines));

        Assert.Contains(findings, f => f.Kind == FindingKinds.ReferencedTypeRemoved && f.Severity == "high" && f.Types.SequenceEqual(["Anchor"]));
        var changed = Assert.Single(findings, f => f.Kind == FindingKinds.ReferencedTypeChanged);
        // whitespace-only change (0/0 with -w) is decompiler noise
        Assert.Equal(["Lantern"], changed.Types);
    }

    [Fact]
    public void TheDefaultThresholdIgnoresAHandfulOfReferences()
    {
        var input = Input([Change("WhittlingKnife", ChangeKind.Added)], [Tracker("Anchor", "Lantern", "Pear", "Sai")]);
        Assert.Empty(ImpactAnalyzer.Analyze(input with { SiblingThreshold = AnalysisInput.DefaultSiblingThreshold }));
    }

    [Fact]
    public void ChangedTypesAcrossFilesAreOneFindingPerModWithFileDetails()
    {
        var files = new[] { Tracker("Lantern") with { RelativePath = "src/A.cs" }, Tracker("Lantern", "Pear") with { RelativePath = "src/B.cs" } };
        var changes = new[] { Change("Lantern", ChangeKind.Modified), Change("Pear", ChangeKind.Modified) };

        var changed = Assert.Single(ImpactAnalyzer.Analyze(Input(changes, files)));

        Assert.Equal(FindingKinds.ReferencedTypeChanged, changed.Kind);
        Assert.Equal(["Lantern", "Pear"], changed.Types);
        Assert.Contains(changed.Details, d => d.StartsWith("Lantern") && d.Contains("src/A.cs") && d.Contains("src/B.cs"));
    }

    [Fact]
    public void HarmonyTargetIsHighWhenThePatchedMethodAppearsInTheDiff()
    {
        var combat = new VanillaType("sts2", "MegaCrit.Sts2.Core.Combat", "CombatManager", "sts2/MegaCrit.Sts2.Core.Combat/CombatManager.cs");
        var file = new FileReferences("src/P.cs", [combat], [new PatchedMember(combat, "EndTurn")]);
        var change = Change("CombatManager", ChangeKind.Modified, "MegaCrit.Sts2.Core.Combat");

        var hit = ImpactAnalyzer.Analyze(Input([change], [file], diff: _ => "-    public void EndTurn()\n+    public void EndTurn(bool force)"));
        var miss = ImpactAnalyzer.Analyze(Input([change], [file], diff: _ => "+    public void Other()"));

        Assert.Equal("high", Assert.Single(hit, f => f.Kind == FindingKinds.HarmonyTargetChanged).Severity);
        // patched method untouched: only the low per-mod "changed" finding remains
        Assert.DoesNotContain(miss, f => f.Kind == FindingKinds.HarmonyTargetChanged);
        Assert.Equal("low", Assert.Single(miss, f => f.Kind == FindingKinds.ReferencedTypeChanged).Severity);
    }

    [Fact]
    public void PatchNotesMentioningAReferencedTypeWithoutASourceChangeAreFlagged()
    {
        var note = new PatchNote("1", "Patch 0.113", "https://example.test/n", DateTimeOffset.UnixEpoch, "Balance: Booming Conch now draws 3 cards.");
        var findings = ImpactAnalyzer.Analyze(Input([], [Tracker("BoomingConch")], notes: [note]));

        var f = Assert.Single(findings);
        Assert.Equal(FindingKinds.PatchNotesMention, f.Kind);
        Assert.Contains("Booming Conch", Assert.Single(f.PatchNotes).Snippet);
    }

    [Fact]
    public void FindingIdsAreStablePerGameVersionWhateverTheBranch()
    {
        var input = Input([Change("WhittlingKnife", ChangeKind.Added)], [Tracker("Anchor", "Lantern", "Pear")]);
        var a = ImpactAnalyzer.Analyze(input).Single().Id;
        var b = ImpactAnalyzer.Analyze(input).Single().Id;
        var c = ImpactAnalyzer.Analyze(input with { ToTag = "main-v0.115.0" }).Single().Id;
        // a version that moves from beta to live is the same finding, so it is not filed twice
        var beta = ImpactAnalyzer.Analyze(input with { ToTag = "public-beta-v0.113.0" }).Single().Id;
        Assert.Equal(a, beta);
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}
