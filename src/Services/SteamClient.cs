using System.Diagnostics;
using Microsoft.Win32;

namespace Sts2DevMcp.Services;

/// <summary>State of the local Steam client as far as the Workshop uploader needs it.</summary>
/// <param name="Running">A Steam client process is alive.</param>
/// <param name="LoggedIn">The client reports a logged-in account; the uploader's <c>SteamAPI.InitEx</c> needs this.</param>
/// <param name="ProcessId">Steam's process id when running.</param>
/// <param name="Verified">False when this OS has no probe; callers then treat login as unknown rather than failed.</param>
/// <param name="Detail">Human-readable summary for a prerequisites table.</param>
public sealed record SteamClientState(bool Running, bool LoggedIn, int? ProcessId, bool Verified, string Detail);

/// <summary>
/// Probes the Steam client without the Steamworks SDK. On Windows the client keeps
/// <c>HKCU\Software\Valve\Steam\ActiveProcess</c> current: <c>pid</c> is its process id (0 after a clean exit) and
/// <c>ActiveUser</c> is the logged-in account id (0 when logged out). The pid is cross-checked against a live
/// process named steam so a crash that left stale values does not read as "running".
/// </summary>
public static class SteamClient
{
    public static SteamClientState Probe()
    {
        if (!OperatingSystem.IsWindows())
            return new SteamClientState(false, false, null, false, "steam login state is only probed on windows; the uploader will report it");

        int pid = 0, activeUser = 0;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (key is null) return new SteamClientState(false, false, null, true, "steam is not installed for this user (no ActiveProcess registry key)");
            pid = key.GetValue("pid") is int p ? p : 0;
            activeUser = key.GetValue("ActiveUser") is int u ? u : 0;
        }
        catch (Exception ex)
        {
            return new SteamClientState(false, false, null, true, $"could not read the steam registry key: {ex.Message}");
        }

        var running = pid > 0 && IsSteamProcess(pid);
        if (!running) return new SteamClientState(false, false, null, true, "steam client is not running; start steam and log in");
        if (activeUser == 0) return new SteamClientState(true, false, pid, true, $"steam is running (pid {pid}) but no account is logged in");
        return new SteamClientState(true, true, pid, true, $"steam is running (pid {pid}) and logged in");
    }

    private static bool IsSteamProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }   // no such process
        catch (InvalidOperationException) { return false; }
    }
}
