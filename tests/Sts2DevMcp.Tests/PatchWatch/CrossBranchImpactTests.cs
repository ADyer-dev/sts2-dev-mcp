using System.Diagnostics;
using Sts2DevMcp.Services;
using Sts2DevMcp.Services.PatchWatch;

namespace Sts2DevMcp.Tests.PatchWatch;

/// <summary>
/// Impact across live and beta against a throwaway decompiled repo. Each branch has its own folder, and a renamed tag
/// can hold its code in a folder with another branch's name, so versions are compared by content, not by path.
/// </summary>
public sealed class CrossBranchImpactTests : IDisposable
{
    private const string Relics = "MegaCrit.Sts2.Core.Models.Relics";
    private readonly string _root = Directory.CreateTempSubdirectory("sts2-cross-").FullName;
    private readonly Workspace _ws;

    public CrossBranchImpactTests()
    {
        _ws = Workspace.At(_root);
        Directory.CreateDirectory(_ws.DecompiledDir);
        Git("init", "-q");

        WriteVersion("main", "v0.111.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"));
        Commit("main-v0.111.0");
        // a beta version decompiled while the beta was still labelled main: folder main, tag public-beta
        WriteVersion("main", "v0.113.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"), ("WhittlingKnife", "d"));
        Commit("public-beta-v0.113.0");
        Directory.Delete(Path.Combine(_ws.DecompiledDir, "main"), true);
        WriteVersion("main", "v0.111.1", ("Anchor", "a"), ("Lantern", "b2"), ("Pear", "c"));
        WriteVersion("public-beta", "v0.115.0", ("Anchor", "a"), ("Lantern", "b"), ("Pear", "c"), ("WhittlingKnife", "d"), ("Twine", "e"));
        Commit("public-beta-v0.115.0");
        Git("tag", "main-v0.111.1");
    }

    public void Dispose()
    {
        // git marks object files read-only
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task LiveToBetaComparesContentAcrossFolders()
    {
        var impact = await Analyze(Mod("0.111.0"), new ImpactRequest("public-beta"));

        Assert.Equal(("main-v0.111.0", "public-beta-v0.115.0", "public-beta"), (impact.FromTag, impact.ToTag, impact.Branch));
        var finding = Assert.Single(impact.Findings);
        Assert.Equal(["Twine", "WhittlingKnife"], finding.NewTypes.Select(n => n.TypeName));
    }

    [Fact]
    public async Task ARenamedTagIsReadFromTheFolderThatHoldsItsVersion()
    {
        var impact = await Analyze(Mod("0.113.0"), new ImpactRequest("public-beta"));
        Assert.Equal(["Twine"], Assert.Single(impact.Findings).NewTypes.Select(n => n.TypeName));
    }

    [Fact]
    public async Task WithoutABranchTheNewestVersionIsTheTarget() =>
        Assert.Equal("public-beta-v0.115.0", (await Analyze(Mod("0.111.0"), new ImpactRequest())).ToTag);

    [Fact]
    public async Task AModAheadOfLiveHasNothingToDoThere()
    {
        var impact = await Analyze(Mod("0.113.0"), new ImpactRequest("main"));
        Assert.Empty(impact.Findings);
        Assert.Contains("v0.111.1", impact.Note);
    }

    [Fact]
    public async Task TheReportCoversEveryBranch()
    {
        Mod("0.111.0");
        var report = await PatchImpactService.BuildReportAsync(_ws, new PatchWatchConfig { SiblingThreshold = 3 }, [], [],
            ["main", "public-beta", "never-decompiled"], CancellationToken.None);

        Assert.Equal(["main", "public-beta"], report.Branches);
        Assert.Equal(["main", "public-beta"], report.Mods.Select(m => m.Branch));
        // live only changed Lantern; the new relics exist on beta alone
        Assert.Equal(FindingKinds.ReferencedTypeChanged, Assert.Single(report.Mods[0].Findings).Kind);
        Assert.Contains(report.Warnings, w => w.Contains("never-decompiled"));
    }

    private Task<ModImpact> Analyze(string repo, ImpactRequest request) =>
        PatchImpactService.AnalyzeModAsync(_ws, repo, request with { SiblingThreshold = 3 }, CancellationToken.None);

    private string Mod(string minGameVersion)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "my-mod")).FullName;
        File.WriteAllText(Path.Combine(dir, "MyMod.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(dir, "MyMod.json"), $"{{\"min_game_version\":\"{minGameVersion}\"}}");
        File.WriteAllText(Path.Combine(dir, "List.cs"),
            $"using {Relics}; class L {{ System.Type[] T = [typeof(Anchor), typeof(Lantern), typeof(Pear)]; }}");
        return dir;
    }

    private void WriteVersion(string folder, string version, params (string Name, string Body)[] relics)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_ws.DecompiledDir, folder, "sts2", Relics)).FullName;
        foreach (var (name, body) in relics) File.WriteAllText(Path.Combine(dir, name + ".cs"), $"class {name} {{ /* {body} */ }}\n");
        File.WriteAllText(Path.Combine(_ws.DecompiledDir, folder, "release_info.json"), $"{{\"version\":\"{version}\"}}");
    }

    private void Commit(string tag)
    {
        Git("add", "-A");
        Git("-c", "user.email=t@localhost", "-c", "user.name=t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", tag);
        Git("tag", tag);
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-C", _ws.DecompiledDir }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {err}");
    }
}
