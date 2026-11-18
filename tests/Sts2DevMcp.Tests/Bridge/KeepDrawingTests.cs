using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>keep-drawing (minimize disabled, minimized window restored without focus) follows the action gate exactly.</summary>
public class KeepDrawingTests
{
    [Fact]
    public void Enabled_only_when_the_gate_is_open()
    {
        var open = new ActionGateDecision(true, "ok");
        Assert.True(KeepDrawing.IsEnabled(open));
        Assert.Equal("Sts2DevBridge keep-drawing ENABLED: minimize disabled, a minimized window is restored without focus before a screenshot",
            KeepDrawing.LogLine("Sts2DevBridge", open));
    }

    [Fact]
    public void Disabled_gate_disables_it_and_logs_the_reason()
    {
        var closed = ActionGateDecision.Disabled("not the mirror");
        Assert.False(KeepDrawing.IsEnabled(closed));
        Assert.Equal("Sts2DevBridge keep-drawing disabled: not the mirror", KeepDrawing.LogLine("Sts2DevBridge", closed));
    }

    [Fact]
    public void Steam_install_never_qualifies_even_with_the_opt_in()
    {
        var local = Path.Combine(Path.GetTempPath(), "lad");
        var steamExe = Path.Combine(Path.GetTempPath(), "Steam", "steamapps", "common", "Slay the Spire 2", "SlayTheSpire2.exe");
        Assert.False(KeepDrawing.IsEnabled(ActionGate.Evaluate("1", steamExe, local, _ => true)));
        var mirrorExe = Path.Combine(ActionGate.MirrorDir(local), "SlayTheSpire2.exe");
        Assert.True(KeepDrawing.IsEnabled(ActionGate.Evaluate("1", mirrorExe, local, _ => true)));
    }

    [Fact]
    public void Restored_window_message_asks_for_a_retry()
    {
        Assert.Contains("restored", KeepDrawing.RestoredMessage);
        Assert.Contains("retry", KeepDrawing.RestoredMessage);
    }
}
