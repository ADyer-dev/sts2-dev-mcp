using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>per-process discovery files are how the server finds each game copy's port and token.</summary>
public sealed class DiscoveryFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sts2-bridge-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Write_then_ReadAll_round_trips_and_Delete_removes()
    {
        var rec = new DiscoveryRecord(BridgeProtocol.Version, 4242, 51000, "tok", "host", "2026-10-03T00:00:00Z", "v0.111.0");
        DiscoveryFile.Write(_dir, rec);

        var all = DiscoveryFile.ReadAll(_dir, out var skipped);
        Assert.Empty(skipped);
        Assert.Equal(rec, Assert.Single(all));

        DiscoveryFile.Delete(_dir, 4242);
        Assert.Empty(DiscoveryFile.ReadAll(_dir, out _));
    }

    [Fact]
    public void ReadAll_skips_corrupt_and_foreign_files()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "1.json"), "{not json");
        File.WriteAllText(Path.Combine(_dir, "2.json"), "{\"protocol\":1,\"pid\":2}");
        File.WriteAllText(Path.Combine(_dir, "readme.txt"), "ignored");

        var all = DiscoveryFile.ReadAll(_dir, out var skipped);
        Assert.Empty(all);
        Assert.Equal(2, skipped.Count);
    }

    [Fact]
    public void ReadAll_of_missing_dir_is_empty()
    {
        Assert.Empty(DiscoveryFile.ReadAll(_dir, out var skipped));
        Assert.Empty(skipped);
    }

    [Fact]
    public void NewToken_is_long_random_hex()
    {
        var a = DiscoveryFile.NewToken();
        Assert.Equal(64, a.Length);
        Assert.Matches("^[0-9a-f]+$", a);
        Assert.NotEqual(a, DiscoveryFile.NewToken());
    }

    private static readonly DateTime Started = new(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc);

    private static DiscoveryRecord Rec(int pid) => new(BridgeProtocol.Version, pid, 51000, "tok", "host", Started.ToString("O"), null);

    [Fact]
    public void Prune_deletes_dead_and_pid_reused_files_but_keeps_live_ones()
    {
        DiscoveryFile.Write(_dir, Rec(1));
        DiscoveryFile.Write(_dir, Rec(2));
        DiscoveryFile.Write(_dir, Rec(3));

        // 1 live with matching start, 2 dead, 3 reused by a process that started hours later
        var deleted = DiscoveryFile.Prune(_dir, pid => pid switch { 1 => Started, 3 => Started.AddHours(4), _ => null });

        Assert.Equal(2, deleted);
        Assert.Equal(1, Assert.Single(DiscoveryFile.ReadAll(_dir, out _)).Pid);
    }

    [Fact]
    public void Prune_leaves_foreign_and_mismatched_names_alone()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "notes.json"), "{}");
        File.WriteAllText(Path.Combine(_dir, "7.json"), "not json");
        File.WriteAllText(Path.Combine(_dir, "8.txt"), "x");
        // well-formed record in a file whose name does not match its pid
        File.WriteAllText(Path.Combine(_dir, "99.json"), System.Text.Json.JsonSerializer.Serialize(Rec(5), DiscoveryFile.Json));

        Assert.Equal(0, DiscoveryFile.Prune(_dir, _ => null));
        Assert.Equal(4, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void Prune_on_a_missing_folder_is_a_no_op()
    {
        Assert.Equal(0, DiscoveryFile.Prune(_dir, _ => null));
    }

    [Fact]
    public void ProcessStartUtc_reports_this_process_and_null_for_a_missing_pid()
    {
        var own = DiscoveryFile.ProcessStartUtc(Environment.ProcessId);
        Assert.NotNull(own);
        Assert.True(Math.Abs((own!.Value - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds) < 1);
        Assert.Null(DiscoveryFile.ProcessStartUtc(int.MaxValue));
    }

    [Fact]
    public void Matches_compares_started_utc_with_the_process_start_within_a_tolerance()
    {
        Assert.True(DiscoveryFile.Matches(Rec(1), Started.AddSeconds(3)));
        Assert.False(DiscoveryFile.Matches(Rec(1), Started.AddMinutes(1)));
        Assert.False(DiscoveryFile.Matches(Rec(1), null));
        Assert.False(DiscoveryFile.Matches(Rec(1) with { StartedUtc = "garbage" }, Started));
    }
}
