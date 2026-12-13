using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Music.Mcp;

var settings = MusicSettings.FromEnv();
var builder = McpHost.Create(args);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<MediaStore>();
builder.Services.AddHostedService<Collector>();

// `Music.Mcp.dll serve`: only the local collector + listening page (browse Uppbeat while VS Code is closed).
if (!ServeMode.Requested(args))
{
    builder.Services
        .AddMcpServer(o => o.ServerInfo = new() { Name = "music-mcp", Version = "0.1.0" })
        .WithStdioServerTransport()
        .WithTools<MusicTools>();
}

await builder.Build().RunAsync();
