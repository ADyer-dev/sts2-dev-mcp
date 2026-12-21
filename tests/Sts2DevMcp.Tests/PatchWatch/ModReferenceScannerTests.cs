using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>Which vanilla types and harmony targets a mod source file references.</summary>
public sealed class ModReferenceScannerTests
{
    private static readonly VanillaTypeIndex Index = VanillaTypeIndex.FromPaths(
    [
        "main/sts2/MegaCrit.Sts2.Core.Models.Relics/Anchor.cs",
        "main/sts2/MegaCrit.Sts2.Core.Models.Relics/BoomingConch.cs",
        "main/sts2/MegaCrit.Sts2.Core.Models.Relics/Orichalcum.cs",
        "main/sts2/MegaCrit.Sts2.Core.Models.Relics/Lantern.cs",
        "main/sts2/MegaCrit.Sts2.Core.Combat/CombatManager.cs",
        "main/sts2/MegaCrit.Sts2.Core.Commands/CreatureCmd.cs",
        "main/baselib/BaseLib.Config/ModConfig.cs",
    ], "main");

    [Fact]
    public void FindsTypeofNameofAndQualifiedReferences()
    {
        const string source = """
            using MegaCrit.Sts2.Core.Models.Relics;
            namespace SpireQol.Features;
            internal static class Tracked
            {
                // Lantern is mentioned only in this comment
                /* Orichalcum too */
                static readonly Type[] T = [typeof(Anchor), typeof(MegaCrit.Sts2.Core.Combat.CombatManager)];
                static readonly string M = nameof(BoomingConch.AfterSideTurnStart);
                static readonly string S = "Lantern";
            }
            """;

        var refs = ModReferenceScanner.ScanSource("src/Tracked.cs", source, Index, new HashSet<string>());
        var names = refs.Types.Select(t => t.TypeName).ToHashSet();

        Assert.Equal(new HashSet<string> { "Anchor", "CombatManager", "BoomingConch" }, names);
    }

    [Fact]
    public void ModOwnTypesShadowVanillaNames()
    {
        const string source = """
            using BaseLib.Config;
            namespace SpireQol;
            internal sealed class ModConfig { }
            """;
        var refs = ModReferenceScanner.ScanSource("src/ModConfig.cs", source, Index, new HashSet<string> { "ModConfig" });
        Assert.Empty(refs.Types);
    }

    [Fact]
    public void ExtractsHarmonyTargetsIncludingClassLevelType()
    {
        const string source = """
            using HarmonyLib;
            using MegaCrit.Sts2.Core.Combat;
            using MegaCrit.Sts2.Core.Commands;
            [HarmonyPatch(typeof(CombatManager))]
            internal static class P
            {
                [HarmonyPatch(nameof(CombatManager.EndTurn))]
                static void Postfix() { }
            }
            [HarmonyPatch(typeof(CreatureCmd), "GainBlock")]
            internal static class Q { }
            """;
        var refs = ModReferenceScanner.ScanSource("src/P.cs", source, Index, new HashSet<string>());

        Assert.Contains(refs.HarmonyTargets, h => h is { Type.TypeName: "CombatManager", Method: "EndTurn" });
        Assert.Contains(refs.HarmonyTargets, h => h is { Type.TypeName: "CreatureCmd", Method: "GainBlock" });
    }

    [Fact]
    public void ScanSkipsBuildOutputTestsAndWorktrees()
    {
        var root = Directory.CreateTempSubdirectory("modscan").FullName;
        try
        {
            const string body = "using MegaCrit.Sts2.Core.Models.Relics; class X { System.Type t = typeof(Anchor); }";
            foreach (var dir in new[] { "src", "obj", "bin", "tests", "worktrees/x/src" })
            {
                Directory.CreateDirectory(Path.Combine(root, dir));
                File.WriteAllText(Path.Combine(root, dir, "X.cs"), body);
            }
            var files = ModReferenceScanner.Scan(root, Index);
            Assert.Equal("src/X.cs", Assert.Single(files).RelativePath);
        }
        finally { Directory.Delete(root, true); }
    }
}
