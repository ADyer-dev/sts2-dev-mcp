using Godot;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using Sts2DevBridge.Core;
using Logger = MegaCrit.Sts2.Core.Logging.Logger;

namespace Sts2DevBridge;

/// <summary>
/// Mod entry point: starts the loopback listener and publishes the discovery file for this game process.
/// Read-only by design: no harmony patches, no writes to game state. Verified in game only.
/// </summary>
[ModInitializer(nameof(Initialize))]
public static class BridgeEntry
{
    /// <summary>Manifest id.</summary>
    public const string ModId = "Sts2DevBridge";

    // main-thread budget per request; the server's default whole-request timeout is 2000ms
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Game log channel, prefixed with the mod id.</summary>
    public static Logger Logger { get; } = new(ModId, LogType.Generic);

    // kept alive for the process lifetime; the listener stops when the process exits
    private static BridgeHttpServer? _server;

    /// <summary>
    /// Called once by the mod loader. Any failure is logged and swallowed: a broken dev bridge must never stop the
    /// game from starting.
    /// </summary>
    public static void Initialize()
    {
        try
        {
            var pid = System.Environment.ProcessId;
            var instance = InstanceNaming.FromArgs(OS.GetCmdlineArgs());
            var token = DiscoveryFile.NewToken();
            var source = new GameStateSource();
            var dispatcher = new GodotMainThreadDispatcher();

            var handler = new BridgeRequestHandler(token, instance, pid,
                ct => dispatcher.InvokeAsync(source.Capture, ct), CaptureTimeout,
                ex => Logger.Error($"state capture failed: {ex}"));
            ScreenshotRoute.Register(handler, instance, pid, dispatcher, CaptureTimeout);
            _server = new BridgeHttpServer(handler);
            var port = _server.Start();

            var dir = BridgeProtocol.DiscoveryDir();
            // drop files of dead games and reused pids so readers never see them (own folder, own schema only)
            try { DiscoveryFile.Prune(dir, DiscoveryFile.ProcessStartUtc); }
            catch (Exception ex) { Logger.Error($"discovery cleanup failed: {ex.Message}"); }
            // started_utc is the process start time: readers compare it with the live process to detect pid reuse
            var started = DiscoveryFile.ProcessStartUtc(pid) ?? DateTime.UtcNow;
            DiscoveryFile.Write(dir, new DiscoveryRecord(BridgeProtocol.Version, pid, port, token, instance,
                started.ToString("O"), ReleaseInfoManager.Instance.ReleaseInfo?.Version));
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DiscoveryFile.Delete(dir, pid);

            // the token is deliberately not logged: game logs get shared in bug reports
            Logger.Info($"{ModId} serving read-only state for '{instance}' on 127.0.0.1:{port} (discovery: {DiscoveryFile.PathFor(dir, pid)})");
        }
        catch (Exception ex)
        {
            Logger.Error($"{ModId} failed to start; game_state will report bridge_unavailable: {ex}");
        }
    }
}
