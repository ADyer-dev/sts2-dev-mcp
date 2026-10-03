using Sts2DevBridge.Core;

namespace Sts2DevMcp.Tests.Bridge;

/// <summary>maps requested regions to viewport pixels: reference scaling, node rects, snapping and clamping.</summary>
public class RegionResolverTests
{
    private static ScreenGrab Grab(int w, int h, CanvasTransform? t = null, CanvasRect? node = null, string? nodeError = null) =>
        new(w, h, t ?? CanvasTransform.Identity, node, nodeError, () => throw new InvalidOperationException("not read here"));

    private static ScreenshotRequest Req(string? region = null, string? space = null, string? node = null)
    {
        Assert.True(ScreenshotRequest.TryParse(region, space, node, out var req, out var err), err);
        return req!;
    }

    [Fact]
    public void No_region_is_the_whole_viewport()
    {
        var r = RegionResolver.Resolve(Req(), Grab(1920, 1080));
        Assert.Null(r.ErrorCode);
        Assert.Equal(new PixelRect(0, 0, 1920, 1080), r.Rect);
    }

    [Fact]
    public void Reference_region_scales_with_the_stretch_transform()
    {
        // 2560x1440 window: canvas 1920x1080 scaled by 4/3
        var r = RegionResolver.Resolve(Req("0,160,460,560"), Grab(2560, 1440, new CanvasTransform(4.0 / 3, 4.0 / 3, 0, 0)));
        // y 213.33..960 snaps outward to 213..960; exact edges stay put despite float error
        Assert.Equal(new PixelRect(0, 213, 614, 747), r.Rect);
    }

    [Fact]
    public void Reference_region_honors_letterbox_offsets()
    {
        // 1920x1200 window keeping 16:9: 60 px bars top and bottom
        var r = RegionResolver.Resolve(Req("100,100,200,200"), Grab(1920, 1200, new CanvasTransform(1, 1, 0, 60)));
        Assert.Equal(new PixelRect(100, 160, 200, 200), r.Rect);
    }

    [Fact]
    public void Snapping_covers_partial_pixels_outward()
    {
        var r = RegionResolver.Resolve(Req("1,1,1,1"), Grab(960, 540, new CanvasTransform(0.5, 0.5, 0, 0)));
        // canvas 1..2 maps to 0.5..1.0, which touches pixel 0 only
        Assert.Equal(new PixelRect(0, 0, 1, 1), r.Rect);
    }

    [Fact]
    public void Pixel_region_is_clamped_to_the_viewport()
    {
        var r = RegionResolver.Resolve(Req("1200,600,500,500", "pixels"), Grab(1280, 720));
        Assert.Equal(new PixelRect(1200, 600, 80, 120), r.Rect);
    }

    [Fact]
    public void Pixel_region_fully_outside_is_region_outside()
    {
        var r = RegionResolver.Resolve(Req("2000,0,10,10", "pixels"), Grab(1280, 720));
        Assert.Null(r.Rect);
        Assert.Equal(ScreenshotErrorCodes.RegionOutside, r.ErrorCode);
    }

    [Fact]
    public void Node_rect_goes_through_the_transform_and_is_clamped()
    {
        var r = RegionResolver.Resolve(Req(node: "TopBar"), Grab(1920, 1080, new CanvasTransform(1, 1, 0, 0), new CanvasRect(-10, 0, 1940, 80.5)));
        Assert.Equal(new PixelRect(0, 0, 1920, 81), r.Rect);
    }

    [Fact]
    public void Missing_node_is_node_not_found_with_the_source_message()
    {
        var r = RegionResolver.Resolve(Req(node: "TopBar"), Grab(1920, 1080, nodeError: "no node named TopBar"));
        Assert.Equal(ScreenshotErrorCodes.NodeNotFound, r.ErrorCode);
        Assert.Contains("TopBar", r.Message);
    }

    [Fact]
    public void Node_without_a_rect_is_node_not_found()
    {
        var r = RegionResolver.Resolve(Req(node: "TopBar"), Grab(1920, 1080));
        Assert.Equal(ScreenshotErrorCodes.NodeNotFound, r.ErrorCode);
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(1920, 0)]
    [InlineData(-1, -1)]
    public void Zero_size_viewport_is_viewport_empty(int w, int h)
    {
        var r = RegionResolver.Resolve(Req(), Grab(w, h));
        Assert.Equal(ScreenshotErrorCodes.ViewportEmpty, r.ErrorCode);
    }

    [Fact]
    public void Viewport_over_the_max_edge_is_too_large()
    {
        var r = RegionResolver.Resolve(Req(), Grab(ScreenshotProtocol.MaxEdge + 1, 100));
        Assert.Equal(ScreenshotErrorCodes.TooLarge, r.ErrorCode);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(double.NaN, 1)]
    [InlineData(1, double.PositiveInfinity)]
    public void Unusable_transform_fails_reference_and_node_regions(double sx, double sy)
    {
        var r = RegionResolver.Resolve(Req("0,0,10,10"), Grab(1920, 1080, new CanvasTransform(sx, sy, 0, 0)));
        Assert.Equal(ScreenshotErrorCodes.CaptureFailed, r.ErrorCode);
    }

    [Fact]
    public void Unusable_transform_still_allows_pixel_and_full_captures()
    {
        var grab = Grab(100, 100, new CanvasTransform(0, 0, 0, 0));
        Assert.Equal(new PixelRect(0, 0, 100, 100), RegionResolver.Resolve(Req(), grab).Rect);
        Assert.Equal(new PixelRect(1, 1, 5, 5), RegionResolver.Resolve(Req("1,1,5,5", "pixels"), grab).Rect);
    }

    [Fact]
    public void Nan_node_rect_is_region_outside()
    {
        var r = RegionResolver.Resolve(Req(node: "X"), Grab(100, 100, node: new CanvasRect(double.NaN, 0, 10, 10)));
        Assert.Equal(ScreenshotErrorCodes.RegionOutside, r.ErrorCode);
    }
}
