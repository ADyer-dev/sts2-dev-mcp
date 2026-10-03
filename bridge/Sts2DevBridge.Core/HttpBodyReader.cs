using System.Net;
using System.Text;

namespace Sts2DevBridge.Core;

/// <summary>
/// Reads the body of one request by Content-Length only: chunked transfer is refused, a declared size over the cap is
/// refused before reading a byte, and a body that stops short within the read timeout is a 400. GET requests carry
/// no Content-Length and get an empty body.
/// </summary>
public static class HttpBodyReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The request with its body attached, or the error response to send instead.</summary>
    /// <param name="stream">Connection stream, positioned after the bytes in <paramref name="alreadyRead"/>.</param>
    /// <param name="req">Parsed head.</param>
    /// <param name="alreadyRead">Body bytes that arrived with the head.</param>
    /// <param name="maxBytes">Largest accepted body.</param>
    /// <param name="ct">Read timeout.</param>
    public static async Task<(HttpRequestHead? Request, BridgeResponse? Error)> ReadAsync(
        Stream stream, HttpRequestHead req, byte[] alreadyRead, int maxBytes, CancellationToken ct)
    {
        if (req.Header("Transfer-Encoding") is not null)
            return (null, BadRequest("chunked bodies are not supported; send a Content-Length"));
        var declared = req.Header("Content-Length");
        if (declared is null) return (req, null);
        if (!int.TryParse(declared, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length))
            return (null, BadRequest("Content-Length must be a non-negative integer"));
        if (length > maxBytes)
            return (null, BridgeErrors.Of(HttpStatusCode.RequestEntityTooLarge, "payload_too_large", $"request bodies are capped at {maxBytes} bytes"));

        var buf = new byte[length];
        // a client that pipelines extra bytes past the declared length gets them ignored
        var len = Math.Min(alreadyRead.Length, length);
        Array.Copy(alreadyRead, buf, len);
        while (len < length)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory(len), ct); }
            catch (OperationCanceledException) { n = 0; }
            if (n == 0) return (null, BadRequest("request body ended before Content-Length bytes arrived"));
            len += n;
        }

        try { return (req.WithBody(StrictUtf8.GetString(buf)), null); }
        catch (DecoderFallbackException) { return (null, BadRequest("request body is not valid utf-8")); }
    }

    private static BridgeResponse BadRequest(string message) => BridgeErrors.Of(HttpStatusCode.BadRequest, "bad_request", message);
}
