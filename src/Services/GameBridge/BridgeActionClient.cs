using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sts2DevBridge.Core;

namespace Sts2DevMcp.Services.GameBridge;

/// <summary>
/// Sends one POST to a bridge action route with the token and timeout headers and maps every failure to a stable
/// code. Shared by all state-mutating tools; the read path stays in <see cref="GameStateService"/>.
/// A 200 body is returned only after its protocol and pid match the discovery record.
/// </summary>
/// <param name="http">Client from <see cref="GameStateService.CreateHttpClient"/> (no proxy, no redirects, short connect).</param>
public sealed class BridgeActionClient(HttpClient http)
{
    /// <summary>Largest response body accepted from an action route.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    /// <summary>Posts <paramref name="body"/> to <paramref name="path"/> and returns the validated 200 envelope.</summary>
    /// <param name="rec">Target instance.</param>
    /// <param name="path">Route path such as <c>/console</c>.</param>
    /// <param name="body">Json request body.</param>
    /// <param name="timeoutMs">Whole-request budget; the bridge gets 250 ms less for its main-thread wait.</param>
    /// <param name="ct">Caller cancellation.</param>
    /// <exception cref="GameBridgeException">See <see cref="GameBridgeErrors"/> and <see cref="GameActionErrors"/>.</exception>
    public async Task<JsonObject> PostAsync(DiscoveryRecord rec, string path, JsonObject body, int timeoutMs, CancellationToken ct)
    {
        var where = $"{rec.Instance} (pid {rec.Pid}) on 127.0.0.1:{rec.Port}";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{rec.Port}{path}")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add(BridgeProtocol.TokenHeader, rec.Token);
        req.Headers.Add(BridgeProtocol.TimeoutHeader, Math.Max(BridgeProtocol.MinCaptureTimeoutMs, timeoutMs - 250).ToString());

        try
        {
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var text = await ReadCappedAsync(res, where, cts.Token);
            if (res.StatusCode == HttpStatusCode.OK) return Envelope(text, rec, where);
            throw Map(res.StatusCode, text, path, where);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GameBridgeException(GameBridgeErrors.Timeout, $"{where} did not answer within {timeoutMs}ms; the action may or may not have run, check game_state before retrying");
        }
        catch (HttpRequestException ex)
        {
            if (ex.HttpRequestError == HttpRequestError.ConnectionError)
                throw new GameBridgeException(GameBridgeErrors.Unavailable,
                    $"{where} did not accept a connection ({ex.HttpRequestError}); the game closed or the bridge failed to start. {BridgeInstanceLocator.InstallHint}");
            throw new GameBridgeException(GameBridgeErrors.Busy, $"{where} accepted the connection but closed it without answering ({ex.HttpRequestError}); retry shortly") { ClosedAfterSend = true };
        }
        catch (IOException)
        {
            throw new GameBridgeException(GameBridgeErrors.Unavailable, $"{where} dropped the connection mid-response; the game probably closed") { ClosedAfterSend = true };
        }
    }

    /// <summary>Non-200 status plus the bridge's <c>{error,message}</c> body to one exception.</summary>
    private static GameBridgeException Map(HttpStatusCode status, string text, string path, string where)
    {
        var (code, message) = ErrorBody(text);
        return status switch
        {
            HttpStatusCode.BadRequest when code == "invalid_argument" => new(GameBridgeErrors.InvalidArgument, $"{where} refused the request: {message}"),
            HttpStatusCode.Conflict when code == "invalid_state" => new(GameActionErrors.InvalidState, $"{where} refused the action: {message}"),
            HttpStatusCode.RequestEntityTooLarge => new(GameBridgeErrors.InvalidArgument, $"{where} refused the request body as too large"),
            HttpStatusCode.Unauthorized => new(GameBridgeErrors.Unauthorized, $"{where} rejected the token; the discovery file is stale, restart that game copy"),
            HttpStatusCode.Forbidden when code == ActionGate.DisabledCode => new(GameActionErrors.ActionsDisabled,
                $"{where} has actions disabled: {message}. Enable: set {ActionGate.EnvVar}=1 in the shell that runs mp-test.ps1 and launch through the mp-test mirror"),
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => new(GameBridgeErrors.InvalidResponse,
                $"{where} has no POST {path}; the bridge is older than this server, rebuild and redeploy it from the same sts2-dev-mcp checkout"),
            HttpStatusCode.TooManyRequests => new(GameBridgeErrors.Busy, $"{where} is up but all its connections are in use; retry shortly"),
            HttpStatusCode.InternalServerError => new(GameActionErrors.CommandFailed, $"{where} failed while running the action; check the game log for Sts2DevBridge errors"),
            HttpStatusCode.ServiceUnavailable => new(GameBridgeErrors.Timeout, $"{where} main thread did not answer (loading screen or paused); the action may or may not have run, check game_state before retrying"),
            _ => new(GameBridgeErrors.InvalidResponse, $"{where} answered http {(int)status} {code}; check the game log for Sts2DevBridge errors"),
        };
    }

    /// <summary>Best-effort read of <c>{error, message}</c>; cleaned so bridge text cannot inject control characters.</summary>
    private static (string Code, string Message) ErrorBody(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject o)
                return (Clean(o["error"] is JsonValue e && e.TryGetValue<string>(out var c) ? c : ""),
                        Clean(o["message"] is JsonValue m && m.TryGetValue<string>(out var s) ? s : ""));
        }
        catch (JsonException) { }
        return ("", "");
    }

    /// <summary>Parses a 200 body and checks the protocol and pid against the discovery record.</summary>
    private static JsonObject Envelope(string text, DiscoveryRecord rec, string where)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException) { throw Invalid($"{where} answered with something that is not json"); }
        if (root is not JsonObject env) throw Invalid($"{where} answered with something that is not a json object");
        if (env["protocol"] is not JsonValue p || p.GetValueKind() != JsonValueKind.Number || !p.TryGetValue<int>(out var protocol) || protocol != BridgeProtocol.Version)
            throw Invalid($"{where} speaks a different protocol than this server ({BridgeProtocol.Version}); rebuild and redeploy the bridge from the same sts2-dev-mcp checkout");
        if (env["pid"] is not JsonValue pv || pv.GetValueKind() != JsonValueKind.Number || !pv.TryGetValue<int>(out var pid) || pid != rec.Pid)
            throw Invalid($"bridge pid {env["pid"]} does not match discovery pid {rec.Pid}; another process holds the port, restart the game");
        return env;
    }

    /// <summary>Reads at most <see cref="MaxResponseBytes"/>; larger bodies are a contract violation.</summary>
    private static async Task<string> ReadCappedAsync(HttpResponseMessage res, string where, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength > MaxResponseBytes) throw Invalid($"{where} sent more than {MaxResponseBytes} bytes");
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var buf = new byte[MaxResponseBytes + 1];
        var len = 0;
        int n;
        while (len < buf.Length && (n = await stream.ReadAsync(buf.AsMemory(len), ct)) > 0) len += n;
        if (len > MaxResponseBytes) throw Invalid($"{where} sent more than {MaxResponseBytes} bytes");
        return Encoding.UTF8.GetString(buf, 0, len);
    }

    /// <summary>Strips control characters and caps length at 512 for error text.</summary>
    internal static string Clean(string s, int max = 512)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var ch in s)
        {
            if (char.IsControl(ch)) continue;
            if (sb.Length == max) break;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static GameBridgeException Invalid(string message) => new(GameBridgeErrors.InvalidResponse, message);
}
