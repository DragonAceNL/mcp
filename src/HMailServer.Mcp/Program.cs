using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using HMailServer.Mcp;

HMailState state = HMailConfig.Resolve();

var builder = McpHost.Create(args);
builder.Services.AddSingleton(state);
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "hmailserver-mcp", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<HMailTools>();

await builder.Build().RunAsync();
