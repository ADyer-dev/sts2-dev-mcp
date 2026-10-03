using System.Net;
using System.Text;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>Status and body of one bridge answer whose status the caller maps itself.</summary>
/// <param name="Status">Http status.</param>
/// <param name="Body">Utf-8 body, at most the requested cap.</param>
public sealed record BridgeReply(HttpStatusCode Status, string Body);

/// <summary>
/// One authenticated GET against a bridge route, with the transport and shared-status mapping every game tool needs:
/// refused = bridge_unavailable, no answer in time = bridge_timeout, closed early or 429 = bridge_busy,
/// 401 = bridge_unauthorized, body over the cap = bridge_invalid_response. Other statuses are returned to the caller.
/// </summary>
/// <param name="http">Client from <see cref="GameStateService.CreateHttpClient"/> (no proxy, no redirects, loopback connect budget).</param>
public sealed class BridgeFetch(HttpClient http)
{
    /// <summary>Fetches <paramref name="path"/> from <paramref name="rec"/>.</summary>
    /// <param name="rec">Selected instance.</param>
    /// <param name="path">Route path, e.g. <see cref="ScreenshotProtocol.Path"/>.</param>
    /// <param name="headers">Extra request headers (route parameters).</param>
    /// <param name="timeoutMs">Whole-request budget.</param>
    /// <param name="bridgeWaitMs">Main-thread wait sent as <see cref="BridgeProtocol.TimeoutHeader"/>.</param>
    /// <param name="maxBytes">Largest accepted body.</param>
    /// <param name="ct">Caller cancellation.</param>
    /// <exception cref="GameBridgeException">Transport failures and the shared statuses above.</exception>
    public async Task<BridgeReply> GetAsync(DiscoveryRecord rec, string path, IReadOnlyDictionary<string, string> headers,
        int timeoutMs, int bridgeWaitMs, int maxBytes, CancellationToken ct)
    {
        var where = Where(rec);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{rec.Port}{path}");
        req.Headers.Add(BridgeProtocol.TokenHeader, rec.Token);
        req.Headers.Add(BridgeProtocol.TimeoutHeader, bridgeWaitMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (name, value) in headers) req.Headers.Add(name, value);

        try
        {
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            switch (res.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new GameBridgeException(GameBridgeErrors.Unauthorized, $"{where} rejected the token; the discovery file is stale, restart that game copy");
                case HttpStatusCode.TooManyRequests:
                    throw new GameBridgeException(GameBridgeErrors.Busy, $"{where} is busy (connection cap or another capture in progress); retry shortly");
            }
            return new BridgeReply(res.StatusCode, await ReadCappedAsync(res, where, maxBytes, cts.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GameBridgeException(GameBridgeErrors.Timeout, $"{where} did not answer within {timeoutMs}ms");
        }
        catch (HttpRequestException ex)
        {
            if (ex.HttpRequestError == HttpRequestError.ConnectionError)
                throw new GameBridgeException(GameBridgeErrors.Unavailable,
                    $"{where} did not accept a connection ({ex.HttpRequestError}); the game closed or the bridge failed to start. {BridgeInstanceLocator.InstallHint}");
            throw new GameBridgeException(GameBridgeErrors.Busy, $"{where} accepted the connection but closed it without answering ({ex.HttpRequestError}); retry shortly");
        }
        catch (IOException)
        {
            throw new GameBridgeException(GameBridgeErrors.Unavailable, $"{where} dropped the connection mid-response; the game probably closed");
        }
    }

    /// <summary>Human-readable instance location for messages.</summary>
    public static string Where(DiscoveryRecord rec) => $"{rec.Instance} (pid {rec.Pid}) on 127.0.0.1:{rec.Port}";

    /// <summary>Reads at most <paramref name="maxBytes"/> into a growing buffer, so small answers stay cheap.</summary>
    private static async Task<string> ReadCappedAsync(HttpResponseMessage res, string where, int maxBytes, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength > maxBytes) throw TooLarge(where, maxBytes);
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var buf = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buf.Length + n > maxBytes) throw TooLarge(where, maxBytes);
            buf.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length);
    }

    private static GameBridgeException TooLarge(string where, int maxBytes) =>
        new(GameBridgeErrors.InvalidResponse, $"{where} sent more than {maxBytes} bytes");
}
