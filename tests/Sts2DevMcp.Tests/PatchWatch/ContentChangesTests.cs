using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>git name-status and ls-tree output mapped to game types.</summary>
public sealed class ContentChangesTests
{
    [Fact]
    public void ParsesAddedModifiedRemovedAndRenamedTypes()
    {
        const string output =
            "A\tsts2/MegaCrit.Sts2.Core.Models.Relics/WhittlingKnife.cs\n" +
            "M\tsts2/MegaCrit.Sts2.Core.Models.Relics/Anchor.cs\n" +
            "D\tsts2/MegaCrit.Sts2.Core.Models.Relics/OldThing.cs\n" +
            "R087\tsts2/MegaCrit.Sts2.Core.Models.Cards/Foo.cs\tsts2/MegaCrit.Sts2.Core.Models.Cards/Bar.cs\n" +
            "M\trelease_info.json\n" +
            "A\tbeta/sts2/MegaCrit.Sts2.Core.Models.Relics/Other.cs\n";

        var changes = ContentChanges.ParseNameStatus(output);

        Assert.Contains(changes, c => c is { TypeName: "WhittlingKnife", Kind: ChangeKind.Added, Namespace: "MegaCrit.Sts2.Core.Models.Relics", Assembly: "sts2" });
        Assert.Contains(changes, c => c is { TypeName: "Anchor", Kind: ChangeKind.Modified });
        Assert.Contains(changes, c => c is { TypeName: "OldThing", Kind: ChangeKind.Removed });
        Assert.Contains(changes, c => c is { TypeName: "Foo", Kind: ChangeKind.Removed });
        Assert.Contains(changes, c => c is { TypeName: "Bar", Kind: ChangeKind.Added });
        Assert.DoesNotContain(changes, c => c.TypeName == "Other");
        Assert.Equal(5, changes.Count);
    }

    [Fact]
    public void GenericFileNamesDropTheArity()
    {
        var changes = ContentChanges.ParseNameStatus("A\tsts2/MegaCrit.Sts2.Core.Localization.DynamicVars/PowerVar`1.cs");
        Assert.Equal("PowerVar", Assert.Single(changes).TypeName);
    }

    [Fact]
    public void IndexResolvesOnlyThroughImportedNamespaces()
    {
        var index = VanillaTypeIndex.FromPaths(
        [
            "sts2/MegaCrit.Sts2.Core.Models.Relics/Anchor.cs",
            "sts2/MegaCrit.Sts2.Core.Models.Cards/Anchor.cs",
            "baselib/BaseLib.Config/ModConfig.cs",
        ]);

        Assert.Equal("MegaCrit.Sts2.Core.Models.Relics", index.Resolve("Anchor", ["MegaCrit.Sts2.Core.Models.Relics"])!.Namespace);
        Assert.Null(index.Resolve("Anchor", ["System"]));
        Assert.Equal("baselib", index.Resolve("ModConfig", ["BaseLib.Config"])!.Assembly);
        Assert.Equal(2, index.Lookup("Anchor").Count);
    }
}
