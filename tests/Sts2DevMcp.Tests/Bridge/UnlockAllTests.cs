using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>unlock-all follows the action gate exactly and logs one line either way.</summary>
public class UnlockAllTests
{
    [Fact]
    public void Enabled_only_when_the_gate_is_open()
    {
        var open = new ActionGateDecision(true, "ok");
        Assert.True(UnlockAll.IsEnabled(open));
        Assert.Equal("Sts2DevBridge unlock-all ENABLED (action gate open)", UnlockAll.LogLine("Sts2DevBridge", open));
    }

    [Fact]
    public void Disabled_gate_disables_it_and_logs_the_reason()
    {
        var closed = ActionGateDecision.Disabled("not the mirror");
        Assert.False(UnlockAll.IsEnabled(closed));
        Assert.Equal("Sts2DevBridge unlock-all disabled: not the mirror", UnlockAll.LogLine("Sts2DevBridge", closed));
    }

    [Fact]
    public void Steam_install_never_qualifies_even_with_the_opt_in()
    {
        var local = Path.Combine(Path.GetTempPath(), "lad");
        var steamExe = Path.Combine(Path.GetTempPath(), "Steam", "steamapps", "common", "Slay the Spire 2", "SlayTheSpire2.exe");
        var gate = ActionGate.Evaluate("1", steamExe, local, _ => true);
        Assert.False(UnlockAll.IsEnabled(gate));
        var mirrorExe = Path.Combine(ActionGate.MirrorDir(local), "SlayTheSpire2.exe");
        Assert.True(UnlockAll.IsEnabled(ActionGate.Evaluate("1", mirrorExe, local, _ => true)));
        Assert.False(UnlockAll.IsEnabled(ActionGate.Evaluate(null, mirrorExe, local, _ => true)));
    }
}
