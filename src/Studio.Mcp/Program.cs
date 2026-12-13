using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Romulans.Studio;
using Studio.Mcp;

var services = StudioServices.FromEnvironment();
try { await services.MigrateAsync(); }
catch (Exception e) { Console.Error.WriteLine($"studio: database not ready: {e.Message}"); }

var builder = McpHost.Create(args);
builder.Services.AddSingleton(services);
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "studio-mcp", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<StudioTools>();

await builder.Build().RunAsync();
