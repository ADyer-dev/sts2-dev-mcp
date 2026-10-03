using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sts2DevBridge.Core;

/// <summary>
/// Serves <c>GET /screenshot</c> after <see cref="BridgeRequestHandler"/> checked host, token and method: parses the
/// region headers, grabs the frame on the main thread with a timeout, then crops and png-encodes on a worker thread.
/// One capture at a time (frames are tens of MB); a second concurrent request gets 429. Never throws.
/// </summary>
/// <param name="instance">Instance name echoed in the envelope.</param>
/// <param name="pid">Process id echoed in the envelope.</param>
/// <param name="grab">Runs <see cref="IScreenSource.Grab"/> on the main thread for the given node selector.</param>
/// <param name="grabTimeout">Main-thread wait when the request carries no timeout header.</param>
/// <param name="onError">Optional logger for unexpected failures (details never reach the client).</param>
public sealed class ScreenshotHandler(
    string instance, int pid, Func<string?, CancellationToken, Task<ScreenGrab>> grab, TimeSpan grabTimeout, Action<Exception>? onError = null)
{
    // base64 only uses json-safe ascii; the default encoder would escape '+' as + and bloat the body
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly SemaphoreSlim _slot = new(1, 1);

    /// <summary>Encoded png cap; settable for tests.</summary>
    public int MaxPngBytes { get; init; } = ScreenshotProtocol.MaxPngBytes;

    /// <summary>Produces the response for one authenticated GET /screenshot.</summary>
    public async Task<BridgeResponse> HandleAsync(HttpRequestHead req, CancellationToken ct)
    {
        if (!ScreenshotRequest.TryParse(req.Header(ScreenshotProtocol.RegionHeader), req.Header(ScreenshotProtocol.SpaceHeader),
                req.Header(ScreenshotProtocol.NodeHeader), out var request, out var parseError))
            return BridgeRequestHandler.Error(HttpStatusCode.BadRequest, "bad_request", parseError);

        if (!_slot.Wait(0)) return BridgeRequestHandler.Error(HttpStatusCode.TooManyRequests, "busy", "another screenshot is in progress; retry shortly");
        try
        {
            return await CaptureAsync(request!, req, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            onError?.Invoke(ex);
            return Failed();
        }
        finally
        {
            _slot.Release();
        }
    }

    private async Task<BridgeResponse> CaptureAsync(ScreenshotRequest request, HttpRequestHead req, CancellationToken ct)
    {
        var wait = BridgeRequestHandler.EffectiveTimeout(req.Header(BridgeProtocol.TimeoutHeader), grabTimeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ScreenGrab frameGrab;
        try
        {
            frameGrab = await grab(request.Node, cts.Token).WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
            cts.Cancel();
            return BridgeRequestHandler.Error(HttpStatusCode.ServiceUnavailable, "capture_timeout",
                $"the game main thread did not answer within {wait.TotalMilliseconds:0}ms (loading or paused?)");
        }

        var region = RegionResolver.Resolve(request, frameGrab);
        if (region.Rect is not { } rect) return RegionError(region);

        // pixel copy, crop and compression stay off the main thread
        var png = await Task.Run(() =>
        {
            var frame = frameGrab.ReadPixels();
            if (frame.Width != frameGrab.Width || frame.Height != frameGrab.Height)
                throw new InvalidDataException($"frame is {frame.Width}x{frame.Height}, grab said {frameGrab.Width}x{frameGrab.Height}");
            return PngEncoder.Encode(frame, rect);
        }, ct);
        if (png.Length > MaxPngBytes)
            return BridgeRequestHandler.Error(HttpStatusCode.RequestEntityTooLarge, ScreenshotErrorCodes.TooLarge,
                $"png is {png.Length} bytes, over the {MaxPngBytes} byte cap; crop to a smaller region");

        var envelope = new JsonObject
        {
            ["protocol"] = BridgeProtocol.Version,
            ["instance"] = instance,
            ["pid"] = pid,
            ["captured_utc"] = DateTime.UtcNow.ToString("O"),
            ["viewport"] = new JsonObject { ["width"] = frameGrab.Width, ["height"] = frameGrab.Height },
            ["region"] = new JsonObject { ["x"] = rect.X, ["y"] = rect.Y, ["w"] = rect.W, ["h"] = rect.H },
            ["width"] = rect.W,
            ["height"] = rect.H,
            ["png_base64"] = Convert.ToBase64String(png),
        };
        return new BridgeResponse(HttpStatusCode.OK, envelope.ToJsonString(WireJson));
    }

    /// <summary>Maps a resolver error code to its http status.</summary>
    private static BridgeResponse RegionError(RegionResult r) => r.ErrorCode switch
    {
        ScreenshotErrorCodes.ViewportEmpty => BridgeRequestHandler.Error(HttpStatusCode.Conflict, r.ErrorCode, r.Message!),
        ScreenshotErrorCodes.NodeNotFound => BridgeRequestHandler.Error(HttpStatusCode.UnprocessableEntity, r.ErrorCode, r.Message!),
        ScreenshotErrorCodes.RegionOutside => BridgeRequestHandler.Error(HttpStatusCode.RequestedRangeNotSatisfiable, r.ErrorCode, r.Message!),
        ScreenshotErrorCodes.TooLarge => BridgeRequestHandler.Error(HttpStatusCode.RequestEntityTooLarge, r.ErrorCode, r.Message!),
        _ => Failed(),
    };

    private static BridgeResponse Failed() =>
        BridgeRequestHandler.Error(HttpStatusCode.InternalServerError, ScreenshotErrorCodes.CaptureFailed,
            "capturing the viewport failed; see the game log for Sts2DevBridge errors");
}
