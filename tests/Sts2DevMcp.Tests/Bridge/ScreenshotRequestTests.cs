using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>screenshot request headers: region rect, coordinate space and node selector parsing and limits.</summary>
public class ScreenshotRequestTests
{
    [Fact]
    public void PixelRect_round_trips_through_its_header_value()
    {
        var rect = new PixelRect(0, 160, 460, 560);
        Assert.Equal("0,160,460,560", rect.ToHeaderValue());
        Assert.True(PixelRect.TryParse(rect.ToHeaderValue(), out var parsed));
        Assert.Equal(rect, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,2,3")]
    [InlineData("1,2,3,4,5")]
    [InlineData("a,2,3,4")]
    [InlineData("1.5,2,3,4")]
    [InlineData("1, 2,3,4")]
    [InlineData("99999999999,2,3,4")]
    public void PixelRect_rejects_malformed_header_values(string value)
    {
        Assert.False(PixelRect.TryParse(value, out _));
    }

    [Fact]
    public void TryParse_defaults_to_full_frame_in_reference_space()
    {
        Assert.True(ScreenshotRequest.TryParse(null, null, null, out var req, out var err), err);
        Assert.Null(req!.Region);
        Assert.Null(req.Node);
        Assert.Equal(RegionSpace.Reference, req.Space);
    }

    [Fact]
    public void TryParse_reads_region_space_and_node()
    {
        Assert.True(ScreenshotRequest.TryParse("10,20,30,40", "PIXELS", null, out var req, out var err), err);
        Assert.Equal(new PixelRect(10, 20, 30, 40), req!.Region);
        Assert.Equal(RegionSpace.Pixels, req.Space);

        Assert.True(ScreenshotRequest.TryParse(null, null, "/root/Game/TopBar", out req, out err), err);
        Assert.Equal("/root/Game/TopBar", req!.Node);
    }

    [Theory]
    [InlineData("1,2,3,4", "screen", null)]           // unknown space
    [InlineData("1,2,3", null, null)]                 // malformed rect
    [InlineData("1,2,3,4", null, "TopBar")]           // region and node together
    [InlineData(null, null, "../etc")]                // bad selector
    [InlineData("-1,0,10,10", null, null)]            // negative origin
    [InlineData("0,0,0,10", null, null)]              // empty width
    [InlineData("1900,0,40,10", null, null)]          // past the 1920 reference width
    [InlineData("0,1000,10,100", null, null)]         // past the 1080 reference height
    [InlineData("0,0,8193,10", "pixels", null)]       // over the max edge
    [InlineData("8000,0,500,10", "pixels", null)]     // right edge over the max edge
    public void TryParse_rejects_invalid_requests(string? region, string? space, string? node)
    {
        Assert.False(ScreenshotRequest.TryParse(region, space, node, out _, out var err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void Pixel_space_allows_regions_beyond_the_reference_size()
    {
        Assert.True(ScreenshotRequest.TryParse("2000,1200,100,100", "pixels", null, out _, out var err), err);
    }

    [Theory]
    [InlineData("TopBar", true)]
    [InlineData("@Control@123", true)]
    [InlineData("/root/Game/RootSceneContainer/Run", true)]
    [InlineData("/root", false)]
    [InlineData("root/Game", false)]
    [InlineData("/root/Game/../x", false)]
    [InlineData("/root//x", false)]
    [InlineData("Top Bar", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidNodeSelector_accepts_names_and_absolute_paths_only(string? selector, bool ok)
    {
        Assert.Equal(ok, ScreenshotRequest.IsValidNodeSelector(selector));
    }

    [Fact]
    public void IsValidNodeSelector_caps_length()
    {
        var longPath = "/root" + string.Concat(Enumerable.Repeat("/abcdefghij", 30));
        Assert.True(longPath.Length > ScreenshotProtocol.MaxNodeSelectorLength);
        Assert.False(ScreenshotRequest.IsValidNodeSelector(longPath));
    }
}
