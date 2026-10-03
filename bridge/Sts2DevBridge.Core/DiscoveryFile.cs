using System.Security.Cryptography;
using System.Text.Json;

namespace Sts2DevBridge.Core;

/// <summary>
/// What a running bridge publishes so the server can reach it: its pid, loopback port, secret token and instance name.
/// </summary>
/// <param name="Protocol">Must equal <see cref="BridgeProtocol.Version"/>.</param>
/// <param name="Pid">Game process id; also echoed in every response so a reused port is detected.</param>
/// <param name="Port">Ephemeral port on 127.0.0.1.</param>
/// <param name="Token">Per-process random secret, sent back in <see cref="BridgeProtocol.TokenHeader"/>.</param>
/// <param name="Instance">host, client1..3, solo, or client-&lt;id&gt;.</param>
/// <param name="StartedUtc">ISO-8601 start time of the game process (not the listener); readers compare it with the live process to spot a reused pid.</param>
/// <param name="GameVersion">release_info version when known.</param>
public sealed record DiscoveryRecord(int Protocol, int Pid, int Port, string Token, string Instance, string StartedUtc, string? GameVersion);

/// <summary>Reads and writes <c>&lt;pid&gt;.json</c> discovery files.</summary>
public static class DiscoveryFile
{
    /// <summary>snake_case on the wire, matching the state contract.</summary>
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>Path of the file for one pid.</summary>
    public static string PathFor(string dir, int pid) => Path.Combine(dir, pid + ".json");

    /// <summary>Largest gap between a record's started_utc and the process start time that still counts as the same process.</summary>
    public static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Writes atomically (temp file then move) so a reader never sees half a record. The move is retried because a
    /// reader holding the old file open makes it fail with a sharing violation on windows.
    /// </summary>
    public static void Write(string dir, DiscoveryRecord record)
    {
        Directory.CreateDirectory(dir);
        var target = PathFor(dir, record.Pid);
        var tmp = target + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, Json));
        for (var attempt = 1; ; attempt++)
        {
            try { File.Move(tmp, target, overwrite: true); return; }
            catch (IOException) when (attempt < 3) { Thread.Sleep(50); }
        }
    }

    /// <summary>Start time of a process in UTC, or null when it is gone or cannot be inspected (protected process).</summary>
    public static DateTime? ProcessStartUtc(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited ? null : p.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the live process started within <see cref="StartTolerance"/> of the record's started_utc. A reused
    /// pid belongs to a later process and fails this; an unreadable start time or timestamp never matches.
    /// </summary>
    public static bool Matches(DiscoveryRecord record, DateTime? processStartUtc) =>
        processStartUtc is DateTime start
        && DateTime.TryParse(record.StartedUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var started)
        && (start - started.ToUniversalTime()).Duration() <= StartTolerance;

    /// <summary>
    /// Deletes discovery files of dead processes or reused pids. Only <c>&lt;pid&gt;.json</c> files in
    /// <paramref name="dir"/> that parse as a record whose pid equals the file name are touched; anything else stays.
    /// </summary>
    /// <param name="dir">Discovery folder.</param>
    /// <param name="startUtc">Process start probe, null for dead or inaccessible; injectable for tests.</param>
    /// <returns>Number of files deleted.</returns>
    public static int Prune(string dir, Func<int, DateTime?> startUtc)
    {
        if (!Directory.Exists(dir)) return 0;
        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(file), out var pid)) continue;
                var rec = JsonSerializer.Deserialize<DiscoveryRecord>(File.ReadAllText(file), Json);
                if (rec is null || rec.Pid != pid || Matches(rec, startUtc(pid))) continue;
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* leave it for the next start */ }
        }
        return deleted;
    }

    /// <summary>Best-effort removal on shutdown; a leftover file is pruned by the server's liveness check.</summary>
    public static void Delete(string dir, int pid)
    {
        try { File.Delete(PathFor(dir, pid)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Every well-formed record in <paramref name="dir"/>. Corrupt or incomplete files are listed in
    /// <paramref name="skipped"/> rather than thrown, so one bad file never hides the other instances.
    /// </summary>
    public static IReadOnlyList<DiscoveryRecord> ReadAll(string dir, out List<string> skipped)
    {
        skipped = [];
        var list = new List<DiscoveryRecord>();
        if (!Directory.Exists(dir)) return list;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var rec = JsonSerializer.Deserialize<DiscoveryRecord>(File.ReadAllText(file), Json);
                if (rec is null || rec.Pid <= 0 || rec.Port is <= 0 or > 65535 || string.IsNullOrEmpty(rec.Token) || string.IsNullOrEmpty(rec.Instance))
                {
                    skipped.Add(Path.GetFileName(file) + ": incomplete record");
                    continue;
                }
                list.Add(rec);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                skipped.Add(Path.GetFileName(file) + ": " + ex.GetType().Name);
            }
        }
        return list;
    }

    /// <summary>32 random bytes as lowercase hex.</summary>
    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
