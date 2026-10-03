using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Sts2DevMcp.Services;

namespace Sts2DevMcp.Tests;

/// <summary>
/// StartupCheck against throwaway roots: takes the root as a parameter, so no test touches STS2MODS_ROOT.
/// </summary>
public sealed class StartupCheckTests : IDisposable
{
    // fresh root per test, with a space in the name to cover paths with spaces
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sts2 startup check " + Guid.NewGuid().ToString("N"));

    public StartupCheckTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Ok_WhenBoilerplateAndDecompiledExist()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sts2-mod-boilerplate"));
        Directory.CreateDirectory(Path.Combine(_root, "decompiled"));
        Assert.Null(StartupCheck.Run(_root));
    }

    [Fact]
    public void Ok_WhenDecompiledMissing()
    {
        // ref_refresh_decompiled must stay reachable to rebuild it
        Directory.CreateDirectory(Path.Combine(_root, "sts2-mod-boilerplate"));
        Assert.Null(StartupCheck.Run(_root));
    }

    [Fact]
    public void Problem_WhenBoilerplateMissing()
    {
        Directory.CreateDirectory(Path.Combine(_root, "decompiled"));
        var problem = StartupCheck.Run(_root);
        Assert.NotNull(problem);
        Assert.Contains("sts2-mod-boilerplate", problem);
        Assert.Contains(Workspace.RootEnvVar, problem);
        Assert.Contains(_root, problem);
    }

    [Fact]
    public async Task Block_ThrowsMcpExceptionWithProblem_AndSkipsHandler()
    {
        var reached = false;
        var filter = StartupCheck.Block<CallToolRequestParams, CallToolResult>("root is gone. Fix: x");
        var handler = filter((_, _) => { reached = true; return ValueTask.FromResult(new CallToolResult()); });

        // the block handler ignores the request, so no server context is needed
        var ex = await Assert.ThrowsAsync<McpException>(async () => await handler(null!, CancellationToken.None));
        Assert.Contains("root is gone. Fix: x", ex.Message);
        Assert.False(reached);
    }
}
