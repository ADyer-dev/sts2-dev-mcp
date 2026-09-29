using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Sts2DevMcp.Compendium;
using Sts2DevMcp.Services;

// stdio mcp server: stdout is the protocol channel, so every log line goes to stderr
// the startup self check runs first: a bad workspace exits with a readable stderr message instead of an unhandled
// exception, which the client only shows as CONNECTION_CLOSED
var workspace = StartupCheck.Run(out var problem);
if (workspace is null)
{
    Console.Error.WriteLine($"sts2-dev-mcp: cannot start: {problem}");
    return StartupCheck.ExitConfig;
}

// content root is the server's own folder, not the cwd: the host would otherwise load appsettings*.json from whatever
// repo claude was started in, and a malformed one there killed startup before the handshake
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddSingleton(workspace);
builder.Services.AddSingleton<CompendiumStore>();
builder.Services
    .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "sts2-dev-mcp", Version = Workspace.ServerVersion })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithResourcesFromAssembly();

await builder.Build().RunAsync();
return 0;
