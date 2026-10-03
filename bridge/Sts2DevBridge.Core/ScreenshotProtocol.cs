using System.Globalization;
using System.Text.RegularExpressions;

namespace Sts2DevBridge.Core;

/// <summary>
/// Wire constants of the read-only <c>GET /screenshot</c> route. Parameters travel in headers so the shared request
/// parser (which drops query strings) stays unchanged.
/// </summary>
public static class ScreenshotProtocol
{
    /// <summary>Route path.</summary>
    public const string Path = "/screenshot";

    /// <summary>Optional crop rect as <c>x,y,w,h</c> integers.</summary>
    public const string RegionHeader = "X-Sts2-Bridge-Region";

    /// <summary>Coordinate space of the region: <c>reference</c> (default) or <c>pixels</c>.</summary>
    public const string SpaceHeader = "X-Sts2-Bridge-Space";

    /// <summary>Optional ui node selector whose global rect becomes the crop.</summary>
    public const string NodeHeader = "X-Sts2-Bridge-Node";

    /// <summary>Reference canvas width; the game's ui is laid out at 1920x1080 (NGame.devResolution).</summary>
    public const int ReferenceWidth = 1920;

    /// <summary>Reference canvas height.</summary>
    public const int ReferenceHeight = 1080;

    /// <summary>Largest viewport or region edge in pixels (8K); bigger viewports are refused, not downscaled.</summary>
    public const int MaxEdge = 8192;

    /// <summary>Largest encoded png the bridge sends (base64 in json adds a third on the wire).</summary>
    public const int MaxPngBytes = 32 * 1024 * 1024;

    /// <summary>Longest node selector accepted.</summary>
    public const int MaxNodeSelectorLength = 256;
}

/// <summary>Stable error codes of the screenshot route, shared by the bridge body and the server mapping.</summary>
public static class ScreenshotErrorCodes
{
    /// <summary>Viewport has no pixels (minimized window, boot). Http 409.</summary>
    public const string ViewportEmpty = "viewport_empty";

    /// <summary>Requested node is missing, not a Control, or hidden. Http 422.</summary>
    public const string NodeNotFound = "node_not_found";

    /// <summary>Region does not intersect the viewport. Http 416.</summary>
    public const string RegionOutside = "region_outside";

    /// <summary>Viewport or png over the caps. Http 413.</summary>
    public const string TooLarge = "too_large";

    /// <summary>A game api threw or returned inconsistent data. Http 500.</summary>
    public const string CaptureFailed = "capture_failed";
}

/// <summary>Coordinate space of a requested region.</summary>
public enum RegionSpace
{
    /// <summary>1920x1080 reference canvas units, scaled by the window's stretch transform (the verify harness format).</summary>
    Reference,

    /// <summary>Raw viewport pixels.</summary>
    Pixels,
}

/// <summary>Integer rectangle; for regions in reference units or viewport pixels depending on context.</summary>
/// <param name="X">Left edge.</param>
/// <param name="Y">Top edge.</param>
/// <param name="W">Width.</param>
/// <param name="H">Height.</param>
public readonly record struct PixelRect(int X, int Y, int W, int H)
{
    /// <summary>Header form <c>x,y,w,h</c>.</summary>
    public string ToHeaderValue() => string.Create(CultureInfo.InvariantCulture, $"{X},{Y},{W},{H}");

    /// <summary>Parses the header form; any whitespace, sign other than minus, fraction or overflow fails.</summary>
    public static bool TryParse(string? value, out PixelRect rect)
    {
        rect = default;
        var parts = (value ?? "").Split(',');
        if (parts.Length != 4) return false;
        var n = new int[4];
        for (var i = 0; i < 4; i++)
            if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n[i])) return false;
        rect = new PixelRect(n[0], n[1], n[2], n[3]);
        return true;
    }
}

/// <summary>One validated screenshot request.</summary>
/// <param name="Region">Crop rect in <paramref name="Space"/>, or null.</param>
/// <param name="Space">Region coordinate space.</param>
/// <param name="Node">Node selector, or null. Mutually exclusive with <paramref name="Region"/>.</param>
public sealed partial record ScreenshotRequest(PixelRect? Region, RegionSpace Space, string? Node)
{
    /// <summary>Parses and validates the three header values; absent headers mean full frame in reference space.</summary>
    public static bool TryParse(string? region, string? space, string? node, out ScreenshotRequest? request, out string error)
    {
        request = null;
        RegionSpace s;
        if (string.IsNullOrEmpty(space) || space.Equals("reference", StringComparison.OrdinalIgnoreCase)) s = RegionSpace.Reference;
        else if (space.Equals("pixels", StringComparison.OrdinalIgnoreCase)) s = RegionSpace.Pixels;
        else { error = "space must be reference or pixels"; return false; }

        PixelRect? rect = null;
        if (!string.IsNullOrEmpty(region))
        {
            if (!PixelRect.TryParse(region, out var r)) { error = "region must be x,y,w,h integers"; return false; }
            rect = r;
        }
        var candidate = new ScreenshotRequest(rect, s, string.IsNullOrEmpty(node) ? null : node);
        error = candidate.Validate() ?? "";
        if (error.Length > 0) return false;
        request = candidate;
        return true;
    }

    /// <summary>Range checks shared by the server boundary and the bridge; null when valid, else an actionable message.</summary>
    public string? Validate()
    {
        if (Region is not null && Node is not null) return "pass either region or node, not both";
        if (Node is not null && !IsValidNodeSelector(Node))
            return "node must be a node name ([A-Za-z0-9_@.-], up to 64 chars) or an absolute /root/... path";
        if (Region is not { } r) return null;
        if (r.X < 0 || r.Y < 0) return "region x and y must be >= 0";
        if (r.W <= 0 || r.H <= 0) return "region w and h must be > 0";
        // long math: x + w can overflow int for hostile input
        var (maxW, maxH) = Space == RegionSpace.Reference
            ? (ScreenshotProtocol.ReferenceWidth, ScreenshotProtocol.ReferenceHeight)
            : (ScreenshotProtocol.MaxEdge, ScreenshotProtocol.MaxEdge);
        if ((long)r.X + r.W > maxW || (long)r.Y + r.H > maxH)
            return Space == RegionSpace.Reference
                ? $"region must fit the {maxW}x{maxH} reference canvas"
                : $"region must fit {maxW}x{maxH} pixels";
        return null;
    }

    /// <summary>A bare node name, or an absolute <c>/root/a/b</c> path with no <c>.</c>/<c>..</c> segments.</summary>
    public static bool IsValidNodeSelector(string? selector)
    {
        if (string.IsNullOrEmpty(selector) || selector.Length > ScreenshotProtocol.MaxNodeSelectorLength) return false;
        if (!selector.StartsWith('/')) return IsSegment(selector);
        var parts = selector.Split('/');
        // "/root/x".Split -> ["", "root", "x"]: at least one segment below root
        if (parts.Length < 3 || parts[0].Length != 0 || parts[1] != "root") return false;
        return parts.Skip(2).All(IsSegment);
    }

    private static bool IsSegment(string s) => s is not "." and not ".." && SegmentPattern().IsMatch(s);

    [GeneratedRegex("^[A-Za-z0-9_@.-]{1,64}$")]
    private static partial Regex SegmentPattern();
}
