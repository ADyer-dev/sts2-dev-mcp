using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>Arguments of <c>game_screenshot</c>.</summary>
/// <param name="Instance">auto, host, client1..3, solo or a pid.</param>
/// <param name="Region">Optional crop.</param>
/// <param name="Space">reference (default, 1920x1080 canvas units) or pixels.</param>
/// <param name="Node">Optional node selector; exclusive with <paramref name="Region"/>.</param>
/// <param name="SaveAs">Optional file name (no extension) inside the screenshot folder.</param>
/// <param name="TimeoutMs">Whole-request budget.</param>
public sealed record GameScreenshotOptions(
    string Instance = "auto", ScreenshotRegion? Region = null, string? Space = null, string? Node = null, string? SaveAs = null, int TimeoutMs = 4000);

/// <summary>Result of <c>game_screenshot</c>; <see cref="Png"/> travels as mcp image content, the rest as json text.</summary>
/// <param name="Instance">Instance that answered.</param>
/// <param name="Pid">Its game process id.</param>
/// <param name="CapturedUtc">Capture time reported by the bridge.</param>
/// <param name="ViewportWidth">Full viewport width in pixels.</param>
/// <param name="ViewportHeight">Full viewport height in pixels.</param>
/// <param name="Region">Crop actually taken, in viewport pixels (after scaling and clamping).</param>
/// <param name="Width">Png width.</param>
/// <param name="Height">Png height.</param>
/// <param name="Bytes">Png size.</param>
/// <param name="Sha256">Lowercase hex sha-256 of the png.</param>
/// <param name="Path">Saved file when saveAs was given, else null.</param>
public sealed record GameScreenshotResult(
    string Instance, int Pid, string CapturedUtc, int ViewportWidth, int ViewportHeight, ScreenshotRegion Region,
    int Width, int Height, int Bytes, string Sha256, string? Path)
{
    /// <summary>Encoded png; excluded from the json metadata.</summary>
    [JsonIgnore]
    public byte[] Png { get; init; } = [];
}

/// <summary>
/// Locates a bridge, fetches <c>GET /screenshot</c> with the region headers, validates the png envelope and
/// optionally saves it through <see cref="ScreenshotStore"/>. Every failure is a <see cref="GameBridgeException"/>.
/// </summary>
/// <param name="locator">Discovery and instance selection.</param>
/// <param name="http">Client from <see cref="GameStateService.CreateHttpClient"/>.</param>
/// <param name="store">Where saveAs files go.</param>
public sealed class GameScreenshotService(BridgeInstanceLocator locator, HttpClient http, ScreenshotStore store)
{
    /// <summary>Largest response body accepted: base64 of the bridge's png cap plus envelope slack.</summary>
    public const int MaxResponseBytes = ScreenshotProtocol.MaxPngBytes / 3 * 4 + 64 * 1024;

    /// <summary>Allowed timeout range in milliseconds.</summary>
    public const int MinTimeoutMs = GameStateService.MinTimeoutMs, MaxTimeoutMs = GameStateService.MaxTimeoutMs;

    /// <summary>Captures, validates and optionally saves one screenshot.</summary>
    /// <exception cref="GameBridgeException">See <see cref="GameBridgeErrors"/> and <see cref="GameScreenshotErrors"/>.</exception>
    public async Task<GameScreenshotResult> CaptureAsync(GameScreenshotOptions opts, CancellationToken ct)
    {
        // all argument checks before any discovery or network work
        if (opts.TimeoutMs is < MinTimeoutMs or > MaxTimeoutMs)
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, $"timeoutMs must be {MinTimeoutMs}..{MaxTimeoutMs}");
        var request = ScreenshotArgs.ToRequest(opts.Region, opts.Space, opts.Node);
        if (opts.SaveAs is not null && !ScreenshotStore.IsValidName(opts.SaveAs))
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, "saveAs must be 1-64 lowercase letters, digits or dashes (no extension, no path)");

        var record = locator.Select(opts.Instance);
        var headers = new Dictionary<string, string> { [ScreenshotProtocol.SpaceHeader] = request.Space == RegionSpace.Pixels ? "pixels" : "reference" };
        if (request.Region is { } r) headers[ScreenshotProtocol.RegionHeader] = r.ToHeaderValue();
        if (request.Node is not null) headers[ScreenshotProtocol.NodeHeader] = request.Node;

        // half the budget for the main thread, the rest for encoding and the transfer back
        var bridgeWait = Math.Max(BridgeProtocol.MinCaptureTimeoutMs, opts.TimeoutMs / 2);
        var reply = await new BridgeFetch(http).GetAsync(record, ScreenshotProtocol.Path, headers, opts.TimeoutMs, bridgeWait, MaxResponseBytes, ct);
        if (reply.Status != HttpStatusCode.OK) throw MapStatus(reply, record);

        var payload = ScreenshotResponseValidator.Validate(reply.Body, record, ScreenshotProtocol.MaxPngBytes);
        var path = opts.SaveAs is null ? null : store.Save(opts.SaveAs, payload.Png);
        var reg = payload.Region;
        return new GameScreenshotResult(payload.Instance, record.Pid, payload.CapturedUtc, payload.ViewportWidth, payload.ViewportHeight,
            new ScreenshotRegion { X = reg.X, Y = reg.Y, W = reg.W, H = reg.H }, reg.W, reg.H, payload.Png.Length,
            Convert.ToHexStringLower(SHA256.HashData(payload.Png)), path)
        { Png = payload.Png };
    }

    /// <summary>Maps a non-200 screenshot answer to a stable code; the bridge's own message is kept when it is plain text.</summary>
    private static GameBridgeException MapStatus(BridgeReply reply, DiscoveryRecord rec)
    {
        var where = BridgeFetch.Where(rec);
        var (code, detail) = ReadError(reply.Body);
        return reply.Status switch
        {
            HttpStatusCode.Conflict => new(GameScreenshotErrors.ViewportEmpty, $"{where}: {detail ?? "the viewport has no pixels"}; restore the window and retry"),
            HttpStatusCode.UnprocessableEntity => new(GameScreenshotErrors.NodeNotFound, $"{where}: {detail ?? "node not found"}; check the selector against the current screen"),
            HttpStatusCode.RequestEntityTooLarge => new(GameScreenshotErrors.TooLarge, $"{where}: {detail ?? "screenshot over the size cap"}"),
            HttpStatusCode.RequestedRangeNotSatisfiable => new(GameBridgeErrors.InvalidArgument, $"{where}: {detail ?? "region is outside the viewport"}"),
            HttpStatusCode.BadRequest => new(GameBridgeErrors.InvalidArgument, $"{where} rejected the request: {detail ?? "bad request"}"),
            HttpStatusCode.NotFound when code == "not_found" => new(GameBridgeErrors.InvalidResponse,
                $"{where} has no {ScreenshotProtocol.Path} route; rebuild and redeploy the bridge from the same sts2-dev-mcp checkout"),
            HttpStatusCode.InternalServerError => new(GameBridgeErrors.CaptureFailed, $"{where} could not capture the viewport; retry, and check the game log for Sts2DevBridge errors if it persists"),
            HttpStatusCode.ServiceUnavailable => new(GameBridgeErrors.Timeout, $"{where} is up but its main thread did not answer (loading screen or paused); retry"),
            _ => new(GameBridgeErrors.InvalidResponse, $"{where} answered http {(int)reply.Status}; check the game log for Sts2DevBridge errors"),
        };
    }

    /// <summary>Error code and message from a bridge error body; control characters and long text are dropped.</summary>
    private static (string? Code, string? Message) ReadError(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject o) return (null, null);
            var code = o["error"] is JsonValue c && c.GetValueKind() == JsonValueKind.String ? c.GetValue<string>() : null;
            var msg = o["message"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : null;
            if (msg is not null && (msg.Length > 300 || msg.Any(char.IsControl))) msg = null;
            return (code, msg);
        }
        catch (JsonException) { return (null, null); }
    }
}
