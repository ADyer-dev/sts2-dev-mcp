using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>Result of <c>game_state</c>.</summary>
/// <param name="Instance">Instance that answered (host, client1..3, solo).</param>
/// <param name="Pid">Its game process id.</param>
/// <param name="CapturedUtc">Snapshot time reported by the bridge.</param>
/// <param name="State">Validated, optionally filtered state in the verify harness contract shape.</param>
/// <param name="Warnings">Values dropped by the bridge or the server.</param>
public sealed record GameStateResult(string Instance, int Pid, string CapturedUtc, JsonObject State, string[] Warnings);

/// <summary>
/// Locates a bridge, fetches <c>GET /state</c> over 127.0.0.1 with its token, validates the body and applies the
/// fields filter. Every failure is a <see cref="GameBridgeException"/> with a stable code.
/// </summary>
/// <param name="locator">Discovery and instance selection.</param>
/// <param name="http">Client from <see cref="CreateHttpClient"/> (no proxy, no redirects).</param>
public sealed class GameStateService(BridgeInstanceLocator locator, HttpClient http)
{
    /// <summary>Largest response body accepted.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>Allowed timeout range in milliseconds.</summary>
    public const int MinTimeoutMs = 100, MaxTimeoutMs = 10_000;

    /// <summary>
    /// Loopback-only client: the system proxy is bypassed (a proxy would see the token), redirects are refused,
    /// and per-call timeouts come from <see cref="GetAsync"/>, not the client.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromSeconds(30),
        ConnectCallback = ConnectLoopbackAsync,
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Budget for the tcp connect alone; a listening loopback socket accepts in well under a millisecond.</summary>
    public static readonly TimeSpan ConnectBudget = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// Connects with <see cref="ConnectBudget"/>. Windows retries SYN for about 2s after a refused loopback connect, so
    /// a stale discovery file would otherwise look like a hung game (timeout) instead of a missing one (unavailable).
    /// A connect that runs out of budget is reported as refused, which the handler wraps in HttpRequestException.
    /// </summary>
    private static async ValueTask<Stream> ConnectLoopbackAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ConnectBudget);
        try
        {
            await socket.ConnectAsync(ctx.DnsEndPoint, budget.Token);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Fetches and validates the state of one instance.</summary>
    /// <param name="instance">auto, host, client1..3, solo or a pid.</param>
    /// <param name="fields">Optional dot paths to keep.</param>
    /// <param name="timeoutMs">Whole-request budget, <see cref="MinTimeoutMs"/>..<see cref="MaxTimeoutMs"/>.</param>
    /// <param name="ct">Caller cancellation.</param>
    /// <exception cref="GameBridgeException">See <see cref="GameBridgeErrors"/>.</exception>
    public async Task<GameStateResult> GetAsync(string instance, IReadOnlyList<string>? fields, int timeoutMs, CancellationToken ct)
    {
        if (timeoutMs is < MinTimeoutMs or > MaxTimeoutMs)
            throw new GameBridgeException(GameBridgeErrors.InvalidArgument, $"timeoutMs must be {MinTimeoutMs}..{MaxTimeoutMs}");

        var record = locator.Select(instance);
        var body = await FetchAsync(record, timeoutMs, ct);
        var validated = GameStateValidator.Validate(body, record);
        var state = StateFieldFilter.Apply(validated.State, fields);
        return new GameStateResult(validated.Instance, record.Pid, validated.CapturedUtc, state, validated.Warnings);
    }

    /// <summary>One GET with the token header; maps transport and status failures to bridge error codes.</summary>
    private async Task<string> FetchAsync(DiscoveryRecord rec, int timeoutMs, CancellationToken ct)
    {
        var where = $"{rec.Instance} (pid {rec.Pid}) on 127.0.0.1:{rec.Port}";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{rec.Port}{BridgeProtocol.StatePath}");
        req.Headers.Add(BridgeProtocol.TokenHeader, rec.Token);
        // tell the bridge how long it may wait for the main thread, leaving room for the response to travel back
        req.Headers.Add(BridgeProtocol.TimeoutHeader, Math.Max(BridgeProtocol.MinCaptureTimeoutMs, timeoutMs - 250).ToString());

        try
        {
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            switch (res.StatusCode)
            {
                case HttpStatusCode.OK:
                    return await ReadCappedAsync(res, where, cts.Token);
                case HttpStatusCode.Unauthorized:
                    throw new GameBridgeException(GameBridgeErrors.Unauthorized, $"{where} rejected the token; the discovery file is stale, restart that game copy");
                case HttpStatusCode.TooManyRequests:
                    throw new GameBridgeException(GameBridgeErrors.Busy, $"{where} is up but all its connections are in use; retry shortly");
                case HttpStatusCode.InternalServerError:
                    throw new GameBridgeException(GameBridgeErrors.CaptureFailed, $"{where} could not read the game state (often during boot or a scene change); retry, and check the game log for Sts2DevBridge errors if it persists");
                case HttpStatusCode.ServiceUnavailable:
                    throw new GameBridgeException(GameBridgeErrors.Timeout, $"{where} is up but its main thread did not answer (loading screen or paused); retry");
                default:
                    throw new GameBridgeException(GameBridgeErrors.InvalidResponse, $"{where} answered http {(int)res.StatusCode}; check the game log for Sts2DevBridge errors");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GameBridgeException(GameBridgeErrors.Timeout, $"{where} did not answer within {timeoutMs}ms");
        }
        catch (HttpRequestException ex)
        {
            // refused (or connect budget spent): the process is gone or the listener never started
            if (ex.HttpRequestError == HttpRequestError.ConnectionError)
                throw new GameBridgeException(GameBridgeErrors.Unavailable,
                    $"{where} did not accept a connection ({ex.HttpRequestError}); the game closed or the bridge failed to start. {BridgeInstanceLocator.InstallHint}");
            // connected, then closed with no response: the bridge dropped it (connection cap), the game is alive
            throw new GameBridgeException(GameBridgeErrors.Busy, $"{where} accepted the connection but closed it without answering ({ex.HttpRequestError}); retry shortly");
        }
        catch (IOException)
        {
            // connection dropped mid-body, typically the game exiting during the read
            throw new GameBridgeException(GameBridgeErrors.Unavailable, $"{where} dropped the connection mid-response; the game probably closed");
        }
    }

    /// <summary>Reads at most <see cref="MaxResponseBytes"/>; larger bodies are a contract violation.</summary>
    private static async Task<string> ReadCappedAsync(HttpResponseMessage res, string where, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength > MaxResponseBytes) throw TooLarge(where);
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var buf = new byte[MaxResponseBytes + 1];
        var len = 0;
        int n;
        while (len < buf.Length && (n = await stream.ReadAsync(buf.AsMemory(len), ct)) > 0) len += n;
        if (len > MaxResponseBytes) throw TooLarge(where);
        return Encoding.UTF8.GetString(buf, 0, len);
    }

    private static GameBridgeException TooLarge(string where) =>
        new(GameBridgeErrors.InvalidResponse, $"{where} sent more than {MaxResponseBytes} bytes");
}
