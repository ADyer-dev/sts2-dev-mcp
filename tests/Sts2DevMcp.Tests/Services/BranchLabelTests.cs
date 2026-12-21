using Sts2DevMcp.Services;
using Xunit;

namespace Sts2DevMcp.Tests.Services;

/// <summary>
/// An install's branch name comes from steam's own records. Beta builds report their version tag as the branch in
/// release_info.json, exactly like the live build, so that file alone cannot tell the two apart.
/// </summary>
public sealed class BranchLabelTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sts2-branch-").FullName;
    private static readonly ReleaseInfo SelfNamed = new("v0.115.0", "abc", null, "v0.115.0");

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("\"BetaKey\" \"public-beta\"", "public-beta")]
    [InlineData("\"language\" \"english\"", "public")]
    public void SteamInstall_UsesTheMountedBetaKey(string mounted, string expected)
    {
        var game = Directory.CreateDirectory(Path.Combine(_root, "common", "Slay the Spire 2")).FullName;
        // UserConfig is the branch steam will switch to; MountedConfig is the one on disk
        File.WriteAllText(Path.Combine(_root, "appmanifest_2868840.acf"),
            $"\"AppState\"\n{{\n\"UserConfig\"\n{{\n\"BetaKey\" \"other\"\n}}\n\"MountedConfig\"\n{{\n{mounted}\n}}\n}}");

        Assert.Equal(expected, GamePaths.SteamBranchOf(game));
    }

    [Fact]
    public void FetchedCopy_UsesBranchJson()
    {
        File.WriteAllText(Path.Combine(_root, "branch.json"), "{\"beta\":\"public\"}");
        Assert.Equal("public", GamePaths.SteamBranchOf(_root));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"beta\":5}")]
    public void UnreadableBranchJson_IsUnknown(string json)
    {
        File.WriteAllText(Path.Combine(_root, "branch.json"), json);
        Assert.Null(GamePaths.SteamBranchOf(_root));
    }

    [Fact]
    public void PlainFolder_IsUnknown() => Assert.Null(GamePaths.SteamBranchOf(_root));

    [Theory]
    [InlineData("public", "main")]
    [InlineData("public-beta", "public-beta")]
    [InlineData("odd/name", "odd_name")]
    [InlineData(null, "main")]
    public void BranchFolder_PrefersSteamsAnswer(string? steamBranch, string expected) =>
        Assert.Equal(expected, ReferenceStatusProvider.BranchFolder(SelfNamed, steamBranch));
}
