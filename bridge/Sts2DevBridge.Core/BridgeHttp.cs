using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Sts2DevBridge.Core;

/// <summary>Request line, headers and (for POST action routes) the size-capped body of one http/1.1 request.</summary>
public sealed class HttpRequestHead
{
    private readonly Dictionary<string, string> _headers;

    /// <summary>Upper-case method.</summary>
    public string Method { get; }

    /// <summary>Path without the query string.</summary>
    public string Path { get; }

    /// <summary>Request body, empty unless a Content-Length was sent (see <see cref="BridgeHttpServer.MaxBodyBytes"/>).</summary>
    public string Body { get; private init; } = "";

    /// <summary>Copy of this request carrying <paramref name="body"/>.</summary>
    public HttpRequestHead WithBody(string body) => new(Method, Path, _headers) { Body = body };

    private HttpRequestHead(string method, string path, Dictionary<string, string> headers)
    {
        Method = method;
        Path = path;
        _headers = headers;
    }

    /// <summary>Header value by case-insensitive name, or null.</summary>
    public string? Header(string name) => _headers.TryGetValue(name, out var v) ? v : null;

    /// <summary>Parses the text before the blank line. Returns false with a reason for anything malformed.</summary>
    public static bool TryParse(string head, out HttpRequestHead? request, out string error)
    {
        request = null;
        error = "";
        var lines = head.Replace("\r\n", "\n").Split('\n');
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || parts[0].Length == 0 || !parts[1].StartsWith('/'))
        {
            error = "malformed request line";
            return false;
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) { error = "malformed header line"; return false; }
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        var target = parts[1];
        var q = target.IndexOf('?');
        request = new HttpRequestHead(parts[0].ToUpperInvariant(), q < 0 ? target : target[..q], headers);
        return true;
    }
}

/// <summary>Status plus json body.</summary>
public sealed record BridgeResponse(HttpStatusCode Status, string Body);

/// <summary>
/// Authenticates and routes one request through a single route table: <c>GET /state</c> is registered by the
/// constructor, read-only GET routes (e.g. <c>/screenshot</c>) and state-mutating POST action routes (each of which
/// checks the <see cref="ActionGate"/> itself) are added with <see cref="Map(string, Func{HttpRequestHead, CancellationToken, Task{BridgeResponse}})"/>
/// and <see cref="Map(IBridgeActionRoute)"/>. Host and token checks always run first, then the method check, then the route.
/// </summary>
public sealed class BridgeRequestHandler
{
    /// <summary>One table entry: the only method the path accepts and its handler (must not throw).</summary>
    private sealed record Route(string Method, Func<HttpRequestHead, CancellationToken, Task<BridgeResponse>> Handle);

    private readonly byte[] _token;
    private readonly string _instance;
    private readonly int _pid;
    private readonly Func<CancellationToken, Task<GameSnapshot>> _capture;
    private readonly TimeSpan _captureTimeout;
    private readonly Action<Exception>? _onError;

    // filled before the server starts and only read afterwards, so a plain dictionary is safe across connections
    private readonly Dictionary<string, Route> _routes = new(StringComparer.Ordinal);

    /// <summary>Creates the handler with <c>GET /state</c> registered.</summary>
    /// <param name="token">Secret from the discovery file.</param>
    /// <param name="instance">Instance name echoed in the envelope.</param>
    /// <param name="pid">Process id echoed in the envelope.</param>
    /// <param name="capture">Takes a snapshot on the main thread.</param>
    /// <param name="captureTimeout">How long to wait for the main thread before answering 503; also the default action budget.</param>
    /// <param name="onError">Optional logger for unexpected capture failures (details never reach the client).</param>
    public BridgeRequestHandler(
        string token, string instance, int pid, Func<CancellationToken, Task<GameSnapshot>> capture, TimeSpan captureTimeout, Action<Exception>? onError = null)
    {
        _token = Encoding.UTF8.GetBytes(token);
        _instance = instance;
        _pid = pid;
        _capture = capture;
        _captureTimeout = captureTimeout;
        _onError = onError;
        Add(BridgeProtocol.StatePath, new Route("GET", ServeStateAsync));
    }

    /// <summary>
    /// Adds a read-only GET route served after the host, token and method checks (e.g. <c>/screenshot</c>).
    /// The route must not throw; it answers its own errors.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path is already registered (routes never shadow each other).</exception>
    public BridgeRequestHandler Map(string path, Func<HttpRequestHead, CancellationToken, Task<BridgeResponse>> route)
    {
        Add(path, new Route("GET", route));
        return this;
    }

    /// <summary>
    /// Adds a state-mutating POST route served after the host, token and method checks; the route receives the
    /// size-capped body and the main-thread budget from <see cref="EffectiveTimeout"/>, and checks the gate itself.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path is already registered (routes never shadow each other).</exception>
    public BridgeRequestHandler Map(IBridgeActionRoute action)
    {
        Add(action.Path, new Route("POST",
            (req, ct) => action.HandleAsync(req.Body, EffectiveTimeout(req.Header(BridgeProtocol.TimeoutHeader), _captureTimeout), ct)));
        return this;
    }

    /// <summary>Registers one path; a duplicate is a wiring bug, so it fails at startup instead of silently replacing.</summary>
    private void Add(string path, Route route)
    {
        if (!_routes.TryAdd(path, route)) throw new InvalidOperationException($"bridge route {path} is already registered");
    }

    /// <summary>
    /// Main-thread wait for one request: the caller's header value clamped to the protocol range, or
    /// <paramref name="fallback"/> when absent or not a number.
    /// </summary>
    public static TimeSpan EffectiveTimeout(string? header, TimeSpan fallback) =>
        int.TryParse(header, out var ms)
            ? TimeSpan.FromMilliseconds(Math.Clamp(ms, BridgeProtocol.MinCaptureTimeoutMs, BridgeProtocol.MaxCaptureTimeoutMs))
            : fallback;

    /// <summary>Produces the response for one parsed request.</summary>
    public async Task<BridgeResponse> HandleAsync(HttpRequestHead req, CancellationToken ct)
    {
        // a browser page can reach 127.0.0.1 through dns rebinding; it cannot fake the host header
        if (!IsLoopbackHost(req.Header("Host"))) return Error(HttpStatusCode.Forbidden, "forbidden_host", "only 127.0.0.1 or localhost hosts are served");
        var presented = Encoding.UTF8.GetBytes(req.Header(BridgeProtocol.TokenHeader) ?? "");
        if (!CryptographicOperations.FixedTimeEquals(presented, _token))
            return Error(HttpStatusCode.Unauthorized, "unauthorized", $"missing or wrong {BridgeProtocol.TokenHeader}; read it from the discovery file");
        if (!_routes.TryGetValue(req.Path, out var route))
        {
            // unknown path: a non-GET is refused as a method first, matching the original read-only bridge
            return req.Method == "GET"
                ? Error(HttpStatusCode.NotFound, "not_found", $"no route {req.Path}; served: {string.Join(", ", _routes.Keys)}")
                : Error(HttpStatusCode.MethodNotAllowed, "method_not_allowed", $"no route {req.Path}; reads use GET, actions use POST");
        }
        if (req.Method != route.Method)
        {
            var why = route.Method == "POST" ? "changes game state" : "is read-only";
            return Error(HttpStatusCode.MethodNotAllowed, "method_not_allowed", $"{req.Path} {why}; use {route.Method}");
        }
        return await route.Handle(req, ct);
    }

    /// <summary>Serves <c>GET /state</c>: main-thread snapshot within the request budget, wrapped in the envelope.</summary>
    private async Task<BridgeResponse> ServeStateAsync(HttpRequestHead req, CancellationToken ct)
    {
        GameSnapshot snap;
        var wait = EffectiveTimeout(req.Header(BridgeProtocol.TimeoutHeader), _captureTimeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            snap = await _capture(cts.Token).WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
            cts.Cancel();
            return Error(HttpStatusCode.ServiceUnavailable, "capture_timeout", $"the game main thread did not answer within {wait.TotalMilliseconds:0}ms (loading or paused?)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _onError?.Invoke(ex);
            return Error(HttpStatusCode.InternalServerError, "capture_failed", "reading game state failed; see the game log for Sts2DevBridge errors");
        }

        var (state, warnings) = StateSerializer.Serialize(snap);
        var envelope = new JsonObject
        {
            ["protocol"] = BridgeProtocol.Version,
            ["instance"] = _instance,
            ["pid"] = _pid,
            ["captured_utc"] = DateTime.UtcNow.ToString("O"),
            ["state"] = state,
            ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
        };
        return new BridgeResponse(HttpStatusCode.OK, envelope.ToJsonString());
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var name = host.StartsWith('[') ? host[..(host.IndexOf(']') + 1)] : host.Split(':')[0];
        return name is "127.0.0.1" or "localhost" or "[::1]";
    }

    internal static BridgeResponse Error(HttpStatusCode status, string code, string message) =>
        new(status, new JsonObject { ["error"] = code, ["message"] = message }.ToJsonString());
}

/// <summary>
/// Minimal http/1.1 listener on 127.0.0.1 with an ephemeral port, so each game copy gets its own port and nothing
/// off this machine can connect. Raw sockets instead of HttpListener: http.sys needs a url acl for non-admin users.
/// One request per connection, bounded head size, read timeout and concurrency.
/// </summary>
public sealed class BridgeHttpServer(BridgeRequestHandler handler) : IAsyncDisposable
{
    /// <summary>Largest accepted request head.</summary>
    public const int MaxHeadBytes = 8192;

    /// <summary>Largest accepted request body; action bodies are one short json object.</summary>
    public const int MaxBodyBytes = 4096;

    private const int MaxConcurrent = 4;
    private const int MaxBusyResponders = 8;
    private static readonly TimeSpan BusyReadTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly BridgeResponse BusyResponse = new(HttpStatusCode.TooManyRequests, "{\"error\":\"busy\",\"message\":\"all bridge connections are in use; retry shortly\"}");
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);

    private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(MaxConcurrent);
    private Task? _loop;
    private int _busyResponders;

    /// <summary>Always <see cref="IPAddress.Loopback"/>.</summary>
    public IPAddress BoundAddress => ((IPEndPoint)_listener.LocalEndpoint).Address;

    /// <summary>Binds and starts accepting; returns the port to publish in the discovery file.</summary>
    public int Start()
    {
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
        return ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            System.Net.Sockets.TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (Exception) when (_cts.IsCancellationRequested) { return; }
            catch (System.Net.Sockets.SocketException) { continue; }

            // over the cap: answer 429 so the caller can tell "busy" from "gone", never queue behind a slow client
            if (!_slots.Wait(0)) { RejectBusy(client); continue; }
            _ = Task.Run(async () =>
            {
                try { await ServeAsync(client); }
                catch (Exception) { /* a broken client connection must never take the listener down */ }
                finally { client.Dispose(); _slots.Release(); }
            });
        }
    }

    /// <summary>
    /// Writes the canned 429 on a side task with its own small cap. The request is read first because closing a socket
    /// with unread data resets the connection and the caller would never see the response. Over that cap: plain drop.
    /// </summary>
    private void RejectBusy(System.Net.Sockets.TcpClient client)
    {
        if (Interlocked.Increment(ref _busyResponders) > MaxBusyResponders)
        {
            Interlocked.Decrement(ref _busyResponders);
            client.Dispose();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                cts.CancelAfter(BusyReadTimeout);
                var stream = client.GetStream();
                try { _ = await stream.ReadAsync(new byte[MaxHeadBytes], cts.Token); } catch (OperationCanceledException) { }
                await stream.WriteAsync(Format(BusyResponse), _cts.Token);
            }
            catch (Exception) { /* a broken client must never take the listener down */ }
            finally { client.Dispose(); Interlocked.Decrement(ref _busyResponders); }
        });
    }

    /// <summary>Status line, headers and body of one response as bytes.</summary>
    private static byte[] Format(BridgeResponse res)
    {
        var body = Encoding.UTF8.GetBytes(res.Body);
        var header = $"HTTP/1.1 {(int)res.Status} {res.Status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        return [.. Encoding.ASCII.GetBytes(header), .. body];
    }

    private async Task ServeAsync(System.Net.Sockets.TcpClient client)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(ReadTimeout);
        var stream = client.GetStream();
        var (head, extra) = await ReadHeadAsync(stream, timeout.Token);

        BridgeResponse res;
        if (head is null) res = new BridgeResponse(HttpStatusCode.BadRequest, "{\"error\":\"bad_request\",\"message\":\"request head too large or incomplete\"}");
        else if (!HttpRequestHead.TryParse(head, out var req, out var err)) res = new BridgeResponse(HttpStatusCode.BadRequest, $"{{\"error\":\"bad_request\",\"message\":\"{err}\"}}");
        else
        {
            var (withBody, bodyError) = await HttpBodyReader.ReadAsync(stream, req!, extra, MaxBodyBytes, timeout.Token);
            res = bodyError ?? await handler.HandleAsync(withBody!, _cts.Token);
        }

        await stream.WriteAsync(Format(res), _cts.Token);
    }

    /// <summary>
    /// Reads up to the blank line; null head when it exceeds <see cref="MaxHeadBytes"/> or the client stops early.
    /// Bytes already read past the blank line are returned as the start of the body.
    /// </summary>
    private static async Task<(string? Head, byte[] Extra)> ReadHeadAsync(System.Net.Sockets.NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[MaxHeadBytes];
        var len = 0;
        while (len < buf.Length)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory(len), ct); }
            catch (OperationCanceledException) { return (null, []); }
            if (n == 0) return (null, []);
            len += n;
            var text = Encoding.ASCII.GetString(buf, 0, len);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0) return (text[..end], buf[(end + 4)..len]);
        }
        return (null, []);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        if (_loop is not null) { try { await _loop; } catch { } }
        _cts.Dispose();
    }
}
