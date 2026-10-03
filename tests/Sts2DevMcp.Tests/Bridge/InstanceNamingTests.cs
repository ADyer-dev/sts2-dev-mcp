using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>instance names come from the fastmp switches mp-test.ps1 passes to each copy.</summary>
public class InstanceNamingTests
{
    [Theory]
    [InlineData(new[] { "--force-steam", "off", "--fastmp", "host_standard", "--log-file", "x" }, "host")]
    [InlineData(new[] { "--fastmp", "load" }, "host")]
    [InlineData(new[] { "--force-steam", "off", "--fastmp", "join", "--clientId", "1000" }, "client1")]
    [InlineData(new[] { "--fastmp", "join", "--clientId", "3000" }, "client3")]
    [InlineData(new[] { "--fastmp", "join", "--clientId", "1234" }, "client-1234")]
    [InlineData(new[] { "--fastmp", "join" }, "client")]
    [InlineData(new string[0], "solo")]
    [InlineData(new[] { "--log-file", "x" }, "solo")]
    public void FromArgs_maps_fastmp_switches(string[] args, string expected)
    {
        Assert.Equal(expected, InstanceNaming.FromArgs(args));
    }

    [Theory]
    [InlineData("auto", true)]
    [InlineData("host", true)]
    [InlineData("client2", true)]
    [InlineData("solo", true)]
    [InlineData("12345", true)]
    [InlineData("client-1234", true)]
    [InlineData("", false)]
    [InlineData("../etc", false)]
    [InlineData("HOST; rm", false)]
    public void IsValidSelector_accepts_names_and_pids_only(string selector, bool ok)
    {
        Assert.Equal(ok, InstanceNaming.IsValidSelector(selector));
    }
}
