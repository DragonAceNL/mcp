using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Plex.Mcp;

var builder = McpHost.Create(args);
builder.Services.AddSingleton(_ => PlexClient.FromEnv());
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "plex-mcp", Version = "0.1.0" };
    })
    .WithStdioServerTransport()
    .WithTools<PlexTools>();

await builder.Build().RunAsync();
