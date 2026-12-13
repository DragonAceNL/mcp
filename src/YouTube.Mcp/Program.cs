using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using YouTube.Mcp;

// `YouTube.Mcp auth [--reset]` signs in once in the browser and stores the refresh token;
// without arguments the process is the MCP stdio server.
if (args.Length > 0 && args[0] == "auth")
    return await YouTubeClient.FromEnv().AuthorizeInteractiveAsync(reset: args.Contains("--reset"));

var builder = McpHost.Create(args);
builder.Services.AddSingleton(_ => YouTubeClient.FromEnv());
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "youtube-mcp", Version = "0.1.0" };
    })
    .WithStdioServerTransport()
    .WithTools<ChannelTools>()
    .WithTools<VideoTools>()
    .WithTools<PlaylistTools>()
    .WithTools<CommentTools>()
    .WithTools<AnalyticsTools>()
    .WithTools<LiveTools>();

await builder.Build().RunAsync();
return 0;
