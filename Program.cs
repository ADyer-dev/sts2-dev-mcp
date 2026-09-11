using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Sts2DevMcp.Compendium;
using Sts2DevMcp.Services;

// stdio mcp server: stdout is the protocol channel, so every log line goes to stderr
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddSingleton(Workspace.Discover());
builder.Services.AddSingleton<CompendiumStore>();
builder.Services
    .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "sts2-dev-mcp", Version = Workspace.ServerVersion })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithResourcesFromAssembly();

await builder.Build().RunAsync();
