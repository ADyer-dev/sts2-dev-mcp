using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Sts2DevMcp.Compendium;
using Sts2DevMcp.Services;

// stdio mcp server: stdout is the protocol channel, so every log line goes to stderr
// the startup self check runs first. on failure the server still starts (an exit shows only as CONNECTION_CLOSED)
// and every tool call returns the problem, so the reason reaches the client
var workspace = StartupCheck.Resolve(out var problem);
if (problem is not null) Console.Error.WriteLine($"sts2-dev-mcp: starting degraded: {problem}");

// content root is the server's own folder, not the cwd: the host would otherwise load appsettings*.json from whatever
// repo claude was started in, and a malformed one there killed startup before the handshake
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// workspace stays registered even when discovery failed, so tool schemas still treat it as an injected service;
// the throwing factory is never reached because the block filters run before any handler resolves it
if (workspace is not null) builder.Services.AddSingleton(workspace);
else builder.Services.AddSingleton<Workspace>(_ => throw new McpException(problem!));
builder.Services.AddSingleton<CompendiumStore>();
// background patch watch: re-decompiles after a game update and keeps the per-mod impact report current
if (workspace is not null) builder.Services.AddHostedService<Sts2DevMcp.Services.PatchWatch.PatchWatcher>();
var mcp = builder.Services
    .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "sts2-dev-mcp", Version = Workspace.ServerVersion })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithResourcesFromAssembly();

// degraded mode: tools and resources stay listed, but every call fails with the self check message
if (problem is not null)
    mcp.WithRequestFilters(f => f
        .AddCallToolFilter(StartupCheck.Block<CallToolRequestParams, CallToolResult>(problem))
        .AddReadResourceFilter(StartupCheck.Block<ReadResourceRequestParams, ReadResourceResult>(problem)));

await builder.Build().RunAsync();
