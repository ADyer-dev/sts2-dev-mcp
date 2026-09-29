namespace Sts2DevMcp.Services;

/// <summary>
/// Fail-fast self check run before the mcp transport starts. A crash here reaches the client only as
/// CONNECTION_CLOSED, so the message goes to stderr (never stdout, the protocol stream) and names the fix.
/// </summary>
public static class StartupCheck
{
    /// <summary>Exit code for a startup precondition failure (EX_CONFIG).</summary>
    public const int ExitConfig = 78;

    /// <summary>
    /// Resolves the workspace and verifies the folders every tool group needs. Returns null and sets
    /// <paramref name="problem"/> to a one-paragraph, actionable message when the server cannot start usefully.
    /// </summary>
    public static Workspace? Run(out string? problem)
    {
        problem = null;
        Workspace ws;
        try { ws = Workspace.Discover(); }
        catch (Exception ex)
        {
            problem = $"{ex.Message} Fix: run `powershell -File scripts/install.ps1` from the sts2-dev-mcp checkout (it pins {Workspace.RootEnvVar}), " +
                      $"or set {Workspace.RootEnvVar} in the MCP server registration (`claude mcp get sts2-dev-mcp`). cwd was {Directory.GetCurrentDirectory()}.";
            return null;
        }

        var missing = new[] { ws.BoilerplateDir, ws.DecompiledDir }.Where(d => !Directory.Exists(d)).ToArray();
        if (missing.Length > 0)
        {
            problem = $"workspace root {ws.Root} (from {Workspace.RootEnvVar} or discovery) is missing: {string.Join(", ", missing)}. " +
                      $"Fix: point {Workspace.RootEnvVar} at the folder that holds sts2-mod-boilerplate and decompiled, or re-run scripts/install.ps1.";
            return null;
        }
        return ws;
    }
}
