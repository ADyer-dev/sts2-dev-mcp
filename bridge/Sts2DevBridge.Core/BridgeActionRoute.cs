using System.Net;
using System.Text.Json.Nodes;

namespace Sts2DevBridge.Core;

/// <summary>
/// A POST route that changes game state, registered with <see cref="BridgeRequestHandler.Map(IBridgeActionRoute)"/>, which runs the Host, token and method checks first and
/// hands over only requests whose path matches <see cref="Path"/>; the route itself must check the
/// <see cref="ActionGate"/> decision before doing anything.
/// </summary>
public interface IBridgeActionRoute
{
    /// <summary>Exact request path, e.g. <c>/console</c>.</summary>
    string Path { get; }

    /// <summary>Handles one authenticated POST. Must not throw.</summary>
    /// <param name="body">Request body (utf-8, at most <see cref="BridgeHttpServer.MaxBodyBytes"/>).</param>
    /// <param name="wait">Main-thread budget from <see cref="BridgeRequestHandler.EffectiveTimeout"/>.</param>
    /// <param name="ct">Server shutdown.</param>
    Task<BridgeResponse> HandleAsync(string body, TimeSpan wait, CancellationToken ct);
}

/// <summary>Json error bodies shared by action routes: <c>{error, message}</c>, same shape as the read route.</summary>
public static class BridgeErrors
{
    /// <summary>One error response.</summary>
    public static BridgeResponse Of(HttpStatusCode status, string code, string message) =>
        new(status, new JsonObject { ["error"] = code, ["message"] = message }.ToJsonString());
}
