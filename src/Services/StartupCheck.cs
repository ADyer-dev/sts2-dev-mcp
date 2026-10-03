using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Sts2DevMcp.Services;

/// <summary>
/// Self check run before the mcp transport starts. A crash before the handshake reaches the client only as
/// CONNECTION_CLOSED, so a failed check never exits: the server starts degraded and every tool call returns the
/// problem as an <see cref="McpException"/>. The same line also goes to stderr (never stdout, the protocol stream).
/// </summary>
public static class StartupCheck
{
    /// <summary>
    /// Resolves the workspace from <c>STS2MODS_ROOT</c> or discovery and checks it with <see cref="Run(string)"/>.
    /// Returns the workspace when discovery succeeded (even if the check failed, so tools keep their services), and
    /// sets <paramref name="problem"/> to an actionable message, or null when the server can start normally.
    /// </summary>
    public static Workspace? Resolve(out string? problem)
    {
        Workspace ws;
        try { ws = Workspace.Discover(); }
        catch (Exception ex)
        {
            problem = $"{ex.Message} Fix: run `powershell -File scripts/install.ps1` from the sts2-dev-mcp checkout (it pins {Workspace.RootEnvVar}), " +
                      $"or set {Workspace.RootEnvVar} in the MCP server registration (`claude mcp get sts2-dev-mcp`). cwd was {Directory.GetCurrentDirectory()}.";
            return null;
        }
        problem = Run(ws.Root);
        return ws;
    }

    /// <summary>
    /// Checks a workspace root for the folders the server cannot work without. Only <c>sts2-mod-boilerplate</c> is
    /// required: a missing <c>decompiled</c> is reported by the ref tools, and <c>ref_refresh_decompiled</c> must stay
    /// reachable to rebuild it. Returns null when the root is usable, otherwise a one-paragraph message naming the fix.
    /// </summary>
    public static string? Run(string root)
    {
        var boilerplate = Path.Combine(root, "sts2-mod-boilerplate");
        if (Directory.Exists(boilerplate)) return null;
        return $"workspace root {root} (from {Workspace.RootEnvVar} or discovery) is missing {boilerplate}. " +
               $"Fix: point {Workspace.RootEnvVar} at the folder that holds sts2-mod-boilerplate and decompiled, or re-run scripts/install.ps1.";
    }

    /// <summary>
    /// Request filter for degraded mode: replaces the handler so every request fails with
    /// <paramref name="problem"/>. For tools/call the sdk turns the <see cref="McpException"/> into an error result
    /// whose text the client shows; the real handler (and any service it would resolve) never runs.
    /// </summary>
    public static McpRequestFilter<TParams, TResult> Block<TParams, TResult>(string problem) =>
        _ => (_, _) => throw new McpException($"sts2-dev-mcp started degraded: {problem}");
}
