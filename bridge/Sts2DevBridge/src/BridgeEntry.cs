using Godot;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using Sts2DevBridge.Core;
using Logger = MegaCrit.Sts2.Core.Logging.Logger;

namespace Sts2DevBridge;

/// <summary>
/// Mod entry point: starts the loopback listener and publishes the discovery file for this game process.
/// Game state changes only through the action routes and one harmony patch (<see cref="UnlockAllPatch"/>), all of
/// which <see cref="ActionGate"/> keeps off unless explicitly enabled. Verified in game only.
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

            // mutations stay off unless the env opt-in and the mp-test mirror both hold (see ActionGate)
            var gate = ActionGate.FromEnvironment();
            ApplyUnlockAll(gate);
            ApplyKeepDrawing(gate);
            var actions = ActionRoutes.Create(gate, instance, pid, dispatcher, ex => Logger.Error($"action failed: {ex}"));

            var handler = new BridgeRequestHandler(token, instance, pid,
                ct => dispatcher.InvokeAsync(source.Capture, ct), CaptureTimeout,
                ex => Logger.Error($"state capture failed: {ex}"));
            foreach (var action in actions) handler.Map(action);
            ScreenshotRoute.Register(handler, instance, pid, dispatcher, CaptureTimeout, KeepDrawing.IsEnabled(gate));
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
            Logger.Info($"{ModId} actions {(gate.Allowed ? "ENABLED" : "disabled")}: {gate.Reason}");
        }
        catch (Exception ex)
        {
            Logger.Error($"{ModId} failed to start; game_state will report bridge_unavailable: {ex}");
        }
    }

    /// <summary>
    /// When the gate is open, disables the root window's minimize button so unattended mirror windows keep drawing
    /// (Godot skips rendering a minimized window). Deferred because the root window may not be ready at mod init.
    /// Logs one line either way; a failure is logged and never stops the bridge.
    /// </summary>
    private static void ApplyKeepDrawing(ActionGateDecision gate)
    {
        Logger.Info(KeepDrawing.LogLine(ModId, gate));
        if (!KeepDrawing.IsEnabled(gate)) return;
        Callable.From(() =>
        {
            try
            {
                if (Engine.GetMainLoop() is SceneTree { Root: { } root }) root.MinimizeDisabled = true;
                else Logger.Error($"{ModId} keep-drawing: no root window, minimize stays enabled");
            }
            catch (Exception ex)
            {
                Logger.Error($"{ModId} keep-drawing: could not disable minimize: {ex.Message}");
            }
        }).CallDeferred();
    }

    /// <summary>
    /// Patches unlock-state generation when the gate is open and logs one line either way. Runs before the http
    /// listener so a listener failure cannot skip it; its own failure is logged and never stops the bridge.
    /// </summary>
    private static void ApplyUnlockAll(ActionGateDecision gate)
    {
        try
        {
            if (!UnlockAll.IsEnabled(gate)) { Logger.Info(UnlockAll.LogLine(ModId, gate)); return; }
            if (UnlockAllPatch.Apply(new HarmonyLib.Harmony(ModId), out var error)) Logger.Info(UnlockAll.LogLine(ModId, gate));
            else Logger.Error($"{ModId} unlock-all disabled: {error}");
        }
        catch (Exception ex)
        {
            Logger.Error($"{ModId} unlock-all disabled: patching failed: {ex}");
        }
    }
}
