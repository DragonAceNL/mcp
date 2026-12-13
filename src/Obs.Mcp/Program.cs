using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Obs.Mcp;

var settings = ObsConfig.Resolve();

var builder = McpHost.Create(args);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<ObsClient>();
builder.Services.AddSingleton<MarkerStore>();
builder.Services.AddSingleton<Ffmpeg>();
builder.Services.AddSingleton<WhisperService>();
builder.Services.AddSingleton<YouTubeUploader>();
builder.Services.AddHostedService<ObsWatcher>();
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "obs-mcp", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<ObsTools>()
    .WithTools<ClipTools>()
    .WithTools<AnalysisTools>()
    .WithTools<TranscribeTools>()
    .WithTools<UploadTools>();

await builder.Build().RunAsync();
