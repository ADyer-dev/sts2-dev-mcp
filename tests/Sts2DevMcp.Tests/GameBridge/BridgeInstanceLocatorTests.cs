using Sts2DevBridge.Core;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>instance selection across the host and fastmp clients, with stale discovery files ignored.</summary>
public sealed class BridgeInstanceLocatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-locator-test-" + Guid.NewGuid().ToString("N"));
    // pid -> process start time the fake probe reports; absent = dead or inaccessible
    private readonly Dictionary<int, DateTime> _alive = [];

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private BridgeInstanceLocator Locator() => new(_dir, pid => _alive.TryGetValue(pid, out var t) ? t : null);

    private void Add(int pid, string instance, bool alive = true, TimeSpan? startSkew = null)
    {
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: pid, instance: instance));
        if (alive) _alive[pid] = TestPayloads.Started + (startSkew ?? TimeSpan.Zero);
    }

    [Fact]
    public void Select_with_no_files_is_bridge_unavailable_with_install_hint()
    {
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("auto"));
        Assert.Equal(GameBridgeErrors.Unavailable, ex.Code);
        Assert.Contains("Sts2DevBridge", ex.Message);
    }

    [Fact]
    public void Select_auto_picks_the_only_live_instance_and_ignores_stale_ones()
    {
        Add(10, "host");
        Add(11, "host", alive: false);
        Assert.Equal(10, Locator().Select("auto").Pid);
    }

    [Fact]
    public void Select_auto_with_several_instances_is_ambiguous_and_lists_them()
    {
        Add(10, "host");
        Add(20, "client1");
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("auto"));
        Assert.Equal(GameBridgeErrors.Ambiguous, ex.Code);
        Assert.Contains("host", ex.Message);
        Assert.Contains("client1", ex.Message);
    }

    [Fact]
    public void Select_by_name_and_by_pid()
    {
        Add(10, "host");
        Add(20, "client1");
        Add(30, "client2");
        Assert.Equal(20, Locator().Select("client1").Pid);
        Assert.Equal(30, Locator().Select("30").Pid);
        Assert.Equal(10, Locator().Select("HOST").Pid);
    }

    [Fact]
    public void Select_unknown_name_is_unavailable_and_lists_running_ones()
    {
        Add(10, "host");
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("client3"));
        Assert.Equal(GameBridgeErrors.Unavailable, ex.Code);
        Assert.Contains("host", ex.Message);
    }

    [Fact]
    public void Select_duplicate_names_is_ambiguous_and_suggests_pid()
    {
        Add(10, "solo");
        Add(11, "solo");
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("solo"));
        Assert.Equal(GameBridgeErrors.Ambiguous, ex.Code);
        Assert.Contains("pid", ex.Message);
    }

    [Fact]
    public void Select_rejects_invalid_selector()
    {
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("../x"));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Fact]
    public void Live_ignores_records_with_a_foreign_protocol()
    {
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: 10) with { Protocol = 99 });
        _alive[10] = TestPayloads.Started;
        Assert.Empty(Locator().Live());
    }

    [Fact]
    public void Select_ignores_records_whose_pid_was_reused_by_a_newer_process()
    {
        // fakedisc repro: two reused pids made auto ambiguous
        Add(10, "host", startSkew: TimeSpan.FromHours(5));
        Add(20, "client1", startSkew: TimeSpan.FromDays(2));
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("auto"));
        Assert.Equal(GameBridgeErrors.Unavailable, ex.Code);
    }

    [Fact]
    public void Select_auto_picks_the_real_game_when_a_stale_file_has_a_reused_pid()
    {
        Add(10, "host");
        Add(20, "client1", startSkew: TimeSpan.FromHours(5));
        Assert.Equal(10, Locator().Select("auto").Pid);
    }

    [Fact]
    public void Select_by_name_ignores_a_stale_file_with_the_same_instance_name()
    {
        Add(10, "host", startSkew: TimeSpan.FromHours(5));
        Add(20, "host");
        Assert.Equal(20, Locator().Select("host").Pid);
    }

    [Fact]
    public void Select_tolerates_a_few_seconds_of_start_time_skew()
    {
        Add(10, "host", startSkew: TimeSpan.FromSeconds(3));
        Assert.Equal(10, Locator().Select("auto").Pid);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(99)]
    public void Select_with_only_a_foreign_protocol_live_game_says_rebuild_the_bridge(int protocol)
    {
        DiscoveryFile.Write(_dir, TestPayloads.Record(pid: 10) with { Protocol = protocol });
        _alive[10] = TestPayloads.Started;
        var ex = Assert.Throws<GameBridgeException>(() => Locator().Select("auto"));
        Assert.Equal(GameBridgeErrors.InvalidResponse, ex.Code);
        Assert.Contains("rebuild and redeploy the bridge", ex.Message);
    }
}
