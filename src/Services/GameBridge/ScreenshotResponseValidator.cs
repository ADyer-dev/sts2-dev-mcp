using System.Text.Json;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>A screenshot envelope that passed <see cref="ScreenshotResponseValidator"/>.</summary>
/// <param name="Instance">Instance that answered.</param>
/// <param name="CapturedUtc">Capture time reported by the bridge.</param>
/// <param name="ViewportWidth">Full viewport width in pixels.</param>
/// <param name="ViewportHeight">Full viewport height in pixels.</param>
/// <param name="Region">Crop in viewport pixels.</param>
/// <param name="Png">Decoded png bytes; ihdr size equals the region.</param>
public sealed record ScreenshotPayload(string Instance, string CapturedUtc, int ViewportWidth, int ViewportHeight, PixelRect Region, byte[] Png);

/// <summary>Strict check of the bridge's <c>/screenshot</c> envelope; anything off is bridge_invalid_response.</summary>
public static class ScreenshotResponseValidator
{
    /// <summary>Parses and validates <paramref name="body"/> from <paramref name="rec"/>.</summary>
    /// <exception cref="GameBridgeException">bridge_invalid_response naming the first problem.</exception>
    public static ScreenshotPayload Validate(string body, DiscoveryRecord rec, int maxPngBytes)
    {
        JsonObject env;
        try { env = JsonNode.Parse(body) as JsonObject ?? throw Bad("body is not a json object"); }
        catch (JsonException) { throw Bad("body is not json"); }

        if (Int(env, "protocol") != BridgeProtocol.Version)
            throw Bad($"protocol is not {BridgeProtocol.Version}; rebuild and redeploy the bridge from the same sts2-dev-mcp checkout");
        if (Int(env, "pid") != rec.Pid) throw Bad($"pid does not match {rec.Pid} (port reused by another process?)");
        var instance = Str(env, "instance");
        if (!InstanceNaming.IsValidSelector(instance)) throw Bad("instance is not a valid instance name");
        var captured = Str(env, "captured_utc");
        if (captured.Length is 0 or > 64) throw Bad("captured_utc is missing or too long");

        var vw = Int(env["viewport"], "width");
        var vh = Int(env["viewport"], "height");
        if (vw is <= 0 or > ScreenshotProtocol.MaxEdge || vh is <= 0 or > ScreenshotProtocol.MaxEdge) throw Bad("viewport size out of range");
        var reg = env["region"];
        var region = new PixelRect(Int(reg, "x"), Int(reg, "y"), Int(reg, "w"), Int(reg, "h"));
        if (region.X < 0 || region.Y < 0 || region.W <= 0 || region.H <= 0 || (long)region.X + region.W > vw || (long)region.Y + region.H > vh)
            throw Bad("region is not inside the viewport");
        if (Int(env, "width") != region.W || Int(env, "height") != region.H) throw Bad("width/height do not match the region");

        byte[] png;
        try { png = Convert.FromBase64String(Str(env, "png_base64")); }
        catch (FormatException) { throw Bad("png_base64 is not base64"); }
        if (png.Length > maxPngBytes) throw Bad($"png is over {maxPngBytes} bytes");
        if (!PngEncoder.TryReadSize(png, out var pw, out var ph)) throw Bad("png_base64 is not a png");
        if (pw != region.W || ph != region.H) throw Bad($"png is {pw}x{ph}, region is {region.W}x{region.H}");

        return new ScreenshotPayload(instance, captured, vw, vh, region, png);
    }

    private static int Int(JsonNode? obj, string key) =>
        obj is JsonObject o && o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n)
            ? n : throw Bad($"{key} is missing or not an integer");

    private static string Str(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : throw Bad($"{key} is missing or not a string");

    private static GameBridgeException Bad(string why) =>
        new(GameBridgeErrors.InvalidResponse, $"screenshot response outside the contract: {why}");
}
