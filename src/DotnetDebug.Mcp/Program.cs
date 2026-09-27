using DotnetDebug.Mcp;
using DotnetDebug.Mcp.Debugging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Mcp.Common.Mcp;

var builder = McpHost.Create(args);

builder.Services.AddSingleton(sp =>
    new DebugSessionManager(sp.GetRequiredService<ILoggerFactory>()));

builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "dotnet-debug", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<DebugTools>();

await builder.Build().RunAsync();
