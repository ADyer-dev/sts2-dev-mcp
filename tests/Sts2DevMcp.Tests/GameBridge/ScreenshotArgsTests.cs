using Sts2DevBridge.Core;
using Sts2DevMcp.Services.GameBridge;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>server-side boundary validation of game_screenshot arguments.</summary>
public class ScreenshotArgsTests
{
    private static ScreenshotRegion R(int x, int y, int w, int h) => new() { X = x, Y = y, W = w, H = h };

    [Fact]
    public void Defaults_are_full_frame_reference_space()
    {
        var req = ScreenshotArgs.ToRequest(null, null, null);
        Assert.Null(req.Region);
        Assert.Equal(RegionSpace.Reference, req.Space);
    }

    [Fact]
    public void Harness_region_maps_to_a_reference_request()
    {
        var req = ScreenshotArgs.ToRequest(R(760, 340, 400, 400), "reference", null);
        Assert.Equal(new PixelRect(760, 340, 400, 400), req.Region);
    }

    [Fact]
    public void Node_only_request_is_accepted()
    {
        Assert.Equal("TopBar", ScreenshotArgs.ToRequest(null, null, "TopBar").Node);
    }

    [Theory]
    [InlineData(-1, 0, 10, 10, null)]
    [InlineData(0, 0, 0, 10, null)]
    [InlineData(1900, 0, 40, 10, null)]
    [InlineData(0, 0, 10, 10, "screen")]
    [InlineData(0, 0, 9000, 10, "pixels")]
    public void Bad_regions_are_invalid_argument(int x, int y, int w, int h, string? space)
    {
        var ex = Assert.Throws<GameBridgeException>(() => ScreenshotArgs.ToRequest(R(x, y, w, h), space, null));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Fact]
    public void Region_and_node_together_are_invalid_argument()
    {
        var ex = Assert.Throws<GameBridgeException>(() => ScreenshotArgs.ToRequest(R(0, 0, 10, 10), null, "TopBar"));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/root/a b")]
    [InlineData("a\nb")]
    public void Bad_node_selectors_are_invalid_argument(string node)
    {
        var ex = Assert.Throws<GameBridgeException>(() => ScreenshotArgs.ToRequest(null, null, node));
        Assert.Equal(GameBridgeErrors.InvalidArgument, ex.Code);
    }
}
