using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tests.Services;

/// <summary>Stale-build detection: stamp parsing and the pure comparison, no github and no real build folder.</summary>
public sealed class ServerBuildTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-server-build-" + Guid.NewGuid().ToString("N"));

    public ServerBuildTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private void WriteStamp(string json) => File.WriteAllText(Path.Combine(_dir, "build.json"), json);

    [Theory]
    [InlineData("local")]
    [InlineData("unknown")]
    public void Compare_untracked_builds_are_never_stale(string running)
    {
        var r = ServerBuild.Compare(running, "build-abc1234", "ahead");
        Assert.False(r.Stale);
        Assert.Equal(running, r.Relation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Compare_missing_latest_is_unknown_not_stale(string? latest)
    {
        var r = ServerBuild.Compare("build-abc1234", latest);
        Assert.False(r.Stale);
        Assert.Equal("unknown", r.Relation);
        Assert.Null(r.LatestBuild);
    }

    [Fact]
    public void Compare_equal_tags_are_up_to_date()
    {
        var r = ServerBuild.Compare("build-abc1234", "build-abc1234\n", "ahead");
        Assert.False(r.Stale);
        Assert.Equal("up-to-date", r.Relation);
    }

    [Fact]
    public void Compare_latest_ahead_of_running_is_stale_and_says_restart()
    {
        var r = ServerBuild.Compare("build-abc1234", "build-def5678", "ahead\n");
        Assert.True(r.Stale);
        Assert.Equal("behind", r.Relation);
        Assert.Contains("restart Claude Code", r.Detail);
    }

    [Fact]
    public void Compare_running_newer_than_latest_never_advises_a_downgrade()
    {
        // a re-run of an older commit's workflow makes that older build the latest release
        var r = ServerBuild.Compare("build-def5678", "build-abc1234", "behind");
        Assert.False(r.Stale);
        Assert.Equal("ahead", r.Relation);
        Assert.DoesNotContain("restart Claude Code to load", r.Detail);
    }

    [Fact]
    public void Compare_identical_commits_are_up_to_date()
    {
        var r = ServerBuild.Compare("build-abc1234", "build-abc1235", "identical");
        Assert.False(r.Stale);
        Assert.Equal("up-to-date", r.Relation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("diverged")]
    [InlineData("")]
    public void Compare_differing_tags_without_known_order_only_say_differs(string? status)
    {
        var r = ServerBuild.Compare("build-abc1234", "build-def5678", status);
        Assert.False(r.Stale);
        Assert.Equal("differs", r.Relation);
        Assert.Contains("differs from the latest release", r.Detail);
    }

    [Fact]
    public void RunningTag_reads_the_stamp()
    {
        WriteStamp("""{"tag":"build-abc1234","sha":"abc1234def5678abc1234def5678abc1234def56","builtAt":"2026-10-03T00:00:00Z"}""");
        Assert.Equal("build-abc1234", ServerBuild.RunningTag(_dir));
        Assert.Equal("abc1234def5678abc1234def5678abc1234def56", ServerBuild.ReadStamp(_dir).Sha);
    }

    [Fact]
    public void RunningTag_without_a_stamp_is_local()
    {
        Assert.Equal("local", ServerBuild.RunningTag(_dir));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"tag":5}""")]
    [InlineData("""{"tag":""}""")]
    [InlineData("""{"sha":"abc1234"}""")]
    public void RunningTag_malformed_stamp_is_unknown(string json)
    {
        WriteStamp(json);
        Assert.Equal("unknown", ServerBuild.RunningTag(_dir));
    }

    [Fact]
    public void ReadStamp_drops_a_sha_that_is_not_hex()
    {
        // the sha is spliced into an api path, so only hex survives
        WriteStamp("""{"tag":"build-abc1234","sha":"../../evil"}""");
        var s = ServerBuild.ReadStamp(_dir);
        Assert.Equal("build-abc1234", s.Tag);
        Assert.Null(s.Sha);
    }
}
