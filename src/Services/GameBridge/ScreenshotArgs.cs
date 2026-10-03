using System.ComponentModel;
using System.Text.Json.Serialization;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>Crop rect argument, the verify harness's <c>{x,y,w,h}</c> shape.</summary>
public sealed class ScreenshotRegion
{
    /// <summary>Left edge.</summary>
    [JsonPropertyName("x"), Description("left edge")]
    public int X { get; init; }

    /// <summary>Top edge.</summary>
    [JsonPropertyName("y"), Description("top edge")]
    public int Y { get; init; }

    /// <summary>Width.</summary>
    [JsonPropertyName("w"), Description("width, > 0")]
    public int W { get; init; }

    /// <summary>Height.</summary>
    [JsonPropertyName("h"), Description("height, > 0")]
    public int H { get; init; }
}

/// <summary>Boundary validation of <c>game_screenshot</c> arguments into the shared wire request.</summary>
public static class ScreenshotArgs
{
    /// <summary>Validates region, space and node with the same rules the bridge applies.</summary>
    /// <exception cref="GameBridgeException">invalid_argument with the first problem found.</exception>
    public static ScreenshotRequest ToRequest(ScreenshotRegion? region, string? space, string? node)
    {
        var rect = region is null ? (PixelRect?)null : new PixelRect(region.X, region.Y, region.W, region.H);
        if (!ScreenshotRequest.TryParse(rect?.ToHeaderValue(), space, node, out var req, out var error))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, error);
        return req!;
    }
}
