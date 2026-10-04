using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mail.Mcp;

MailState state = MailConfig.Resolve();

var builder = McpHost.Create(args);
builder.Services.AddSingleton(state);
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "mail-mcp", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<MailTools>();

await builder.Build().RunAsync();
