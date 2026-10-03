using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>the shared gate for every state-mutating bridge route: env opt-in plus mp-test mirror only.</summary>
public class ActionGateTests
{
    private const string Local = @"C:\Users\me\AppData\Local";
    private static readonly string Mirror = Path.Combine(Local, "sts2-mp-test", "game");
    private static readonly string MirrorExe = Path.Combine(Mirror, "SlayTheSpire2.exe");

    /// <summary>a probe where only the mirror stamp exists.</summary>
    private static bool StampOnly(string path) => path == Path.Combine(Mirror, ActionGate.MirrorStampFile);

    [Fact]
    public void Allows_when_env_is_1_and_the_game_runs_from_the_stamped_mirror()
    {
        var d = ActionGate.Evaluate("1", MirrorExe, Local, StampOnly);
        Assert.True(d.Allowed, d.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData(" 1")]
    [InlineData("yes")]
    public void Refuses_without_the_exact_env_opt_in(string? env)
    {
        var d = ActionGate.Evaluate(env, MirrorExe, Local, StampOnly);
        Assert.False(d.Allowed);
        Assert.Contains(ActionGate.EnvVar, d.Reason);
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\sts2-mp-test\SlayTheSpire2.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\sts2-mp-test\game-evil\SlayTheSpire2.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\sts2-mp-test\game\..\..\Steam\SlayTheSpire2.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void Refuses_a_game_outside_the_mirror(string? exe)
    {
        var d = ActionGate.Evaluate("1", exe, Local, StampOnly);
        Assert.False(d.Allowed);
        Assert.Contains("mp-test mirror", d.Reason);
    }

    [Fact]
    public void Path_compare_ignores_case_and_separator_style()
    {
        var exe = @"c:/users/ME/appdata/local/STS2-MP-TEST/game/SlayTheSpire2.exe";
        var d = ActionGate.Evaluate("1", exe, Local, p => p.Equals(Path.Combine(Mirror, ActionGate.MirrorStampFile), StringComparison.OrdinalIgnoreCase));
        Assert.True(d.Allowed, d.Reason);
    }

    [Fact]
    public void Refuses_a_mirror_folder_without_the_mp_test_stamp()
    {
        var d = ActionGate.Evaluate("1", MirrorExe, Local, _ => false);
        Assert.False(d.Allowed);
        Assert.Contains(ActionGate.MirrorStampFile, d.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Refuses_when_localappdata_is_unknown(string? local)
    {
        Assert.False(ActionGate.Evaluate("1", MirrorExe, local, StampOnly).Allowed);
    }

    [Fact]
    public void A_throwing_probe_refuses_instead_of_escaping()
    {
        var d = ActionGate.Evaluate("1", MirrorExe, Local, _ => throw new UnauthorizedAccessException());
        Assert.False(d.Allowed);
    }

    [Fact]
    public void Disabled_decision_carries_a_reason()
    {
        Assert.False(ActionGateDecision.Disabled("x").Allowed);
        Assert.Equal("x", ActionGateDecision.Disabled("x").Reason);
    }
}
