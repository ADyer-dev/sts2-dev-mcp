namespace Sts2DevBridge.Core;

/// <summary>Rectangle in canvas units (the game's 2d coordinate space before window stretch).</summary>
/// <param name="X">Left edge.</param>
/// <param name="Y">Top edge.</param>
/// <param name="W">Width.</param>
/// <param name="H">Height.</param>
public readonly record struct CanvasRect(double X, double Y, double W, double H);

/// <summary>Axis-aligned canvas-to-pixel mapping: <c>pixel = canvas * scale + offset</c> (godot's stretch transform).</summary>
/// <param name="ScaleX">Horizontal scale.</param>
/// <param name="ScaleY">Vertical scale.</param>
/// <param name="OffsetX">Horizontal offset in pixels (letterbox bars).</param>
/// <param name="OffsetY">Vertical offset in pixels.</param>
public readonly record struct CanvasTransform(double ScaleX, double ScaleY, double OffsetX, double OffsetY)
{
    /// <summary>Canvas equals pixels.</summary>
    public static CanvasTransform Identity => new(1, 1, 0, 0);

    /// <summary>Finite, positive scales and finite offsets.</summary>
    public bool IsUsable => double.IsFinite(ScaleX) && double.IsFinite(ScaleY) && ScaleX > 0 && ScaleY > 0
        && double.IsFinite(OffsetX) && double.IsFinite(OffsetY);

    /// <summary>Maps a canvas rect to pixel space.</summary>
    public CanvasRect Apply(CanvasRect r) => new(r.X * ScaleX + OffsetX, r.Y * ScaleY + OffsetY, r.W * ScaleX, r.H * ScaleY);
}

/// <summary>Tightly packed 8-bit pixels, row-major, top row first.</summary>
/// <param name="Width">Columns.</param>
/// <param name="Height">Rows.</param>
/// <param name="Channels">3 (rgb) or 4 (rgba).</param>
/// <param name="Pixels">Width * Height * Channels bytes.</param>
public sealed record RawFrame(int Width, int Height, int Channels, byte[] Pixels);

/// <summary>
/// What the main thread hands back for one screenshot: viewport size, stretch transform, the node rect when one was
/// asked for, and a pixel reader that runs off the main thread (conversion and copy are the slow part).
/// </summary>
/// <param name="Width">Viewport image width in pixels; 0 when minimized or not rendered yet.</param>
/// <param name="Height">Viewport image height in pixels.</param>
/// <param name="CanvasToPixels">Canvas-to-pixel mapping used for reference regions and node rects.</param>
/// <param name="NodeRect">Requested node's rect in canvas units, or null.</param>
/// <param name="NodeError">Why the node could not be used (missing, not a Control, hidden), or null.</param>
/// <param name="ReadPixels">Returns the full viewport frame; called once on a worker thread.</param>
public sealed record ScreenGrab(int Width, int Height, CanvasTransform CanvasToPixels, CanvasRect? NodeRect, string? NodeError, Func<RawFrame> ReadPixels);

/// <summary>Reads the live viewport. Must only be called on the game's main thread.</summary>
public interface IScreenSource
{
    /// <summary>Grabs the current frame handle and geometry; resolves <paramref name="node"/> when given. Never mutates the game.</summary>
    ScreenGrab Grab(string? node);
}

/// <summary>Outcome of <see cref="RegionResolver.Resolve"/>: a pixel rect or an error code with a message.</summary>
/// <param name="Rect">Clamped crop in viewport pixels, or null on error.</param>
/// <param name="ErrorCode">One of <see cref="ScreenshotErrorCodes"/>, or null.</param>
/// <param name="Message">Actionable detail for errors.</param>
public sealed record RegionResult(PixelRect? Rect, string? ErrorCode, string? Message)
{
    /// <summary>Error result.</summary>
    public static RegionResult Fail(string code, string message) => new(null, code, message);
}

/// <summary>Turns a request plus a grab into a crop rect inside the viewport, or a stable error.</summary>
public static class RegionResolver
{
    // float error from scale factors like 4/3 must not grow a rect by a whole pixel
    private const double SnapEpsilon = 1e-6;

    /// <summary>Resolves the crop: node rect or reference region through the transform, pixel region as-is, else full frame.</summary>
    public static RegionResult Resolve(ScreenshotRequest req, ScreenGrab grab)
    {
        if (grab.Width <= 0 || grab.Height <= 0)
            return RegionResult.Fail(ScreenshotErrorCodes.ViewportEmpty, "the game viewport has no pixels (window minimized or still booting); restore the window and retry");
        if (grab.Width > ScreenshotProtocol.MaxEdge || grab.Height > ScreenshotProtocol.MaxEdge)
            return RegionResult.Fail(ScreenshotErrorCodes.TooLarge, $"viewport {grab.Width}x{grab.Height} exceeds {ScreenshotProtocol.MaxEdge} px; use a smaller window");

        CanvasRect px;
        if (req.Node is not null)
        {
            if (grab.NodeError is not null || grab.NodeRect is null)
                return RegionResult.Fail(ScreenshotErrorCodes.NodeNotFound, grab.NodeError ?? $"node '{req.Node}' has no rect");
            if (!grab.CanvasToPixels.IsUsable) return Unmappable();
            px = grab.CanvasToPixels.Apply(grab.NodeRect.Value);
        }
        else if (req.Region is { } r)
        {
            var asCanvas = new CanvasRect(r.X, r.Y, r.W, r.H);
            if (req.Space == RegionSpace.Pixels) px = asCanvas;
            else if (!grab.CanvasToPixels.IsUsable) return Unmappable();
            else px = grab.CanvasToPixels.Apply(asCanvas);
        }
        else
        {
            return new RegionResult(new PixelRect(0, 0, grab.Width, grab.Height), null, null);
        }
        return Clamp(px, grab.Width, grab.Height);
    }

    /// <summary>Snaps outward to whole pixels and intersects with the viewport.</summary>
    private static RegionResult Clamp(CanvasRect r, int width, int height)
    {
        if (!double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.W) || !double.IsFinite(r.H))
            return Outside();
        var x0 = Math.Max(0, Math.Floor(r.X + SnapEpsilon));
        var y0 = Math.Max(0, Math.Floor(r.Y + SnapEpsilon));
        var x1 = Math.Min(width, Math.Ceiling(r.X + r.W - SnapEpsilon));
        var y1 = Math.Min(height, Math.Ceiling(r.Y + r.H - SnapEpsilon));
        if (x1 <= x0 || y1 <= y0) return Outside();
        return new RegionResult(new PixelRect((int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0)), null, null);

        RegionResult Outside() => RegionResult.Fail(ScreenshotErrorCodes.RegionOutside, $"region does not overlap the {width}x{height} viewport");
    }

    private static RegionResult Unmappable() =>
        RegionResult.Fail(ScreenshotErrorCodes.CaptureFailed, "the window stretch transform is unusable; retry, or pass space=pixels");
}
