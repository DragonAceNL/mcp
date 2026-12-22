using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Romulans.Studio;
using Studio.Mcp;

var services = StudioServices.FromEnvironment();
if (args.Length > 0 && args[0] == "cig-sync")
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    return await Romulans.Studio.Media.CigRunner.RunAsync(services, args[1..], cts.Token);
}
if (args.Length > 0 && args[0] == "cig-thumbs")
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    return await Romulans.Studio.Media.CigRunner.RunThumbnailsAsync(services, cts.Token);
}
if (args.Length > 0 && args[0] == "plex-cig")
{
    // Plex metadata for the CIG videos library: plex-cig [--show <folder>] [--force]
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    var show = args.SkipWhile(a => a != "--show").Skip(1).FirstOrDefault();
    var report = await services.Plex.ApplyAsync(show, args.Contains("--force"), cts.Token);
    Console.WriteLine(report);
    return report.Skipped is null ? 0 : 1;
}
if (args.Length > 0 && args[0] == "transcripts")
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    await services.MigrateAsync(cts.Token);
    var (done, failed) = await services.Analyzer.TranscribeMissingAsync(args.Contains("--whisper"), l => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {l}"), cts.Token);
    return failed > 0 && done == 0 ? 1 : 0;
}
if (args.Length > 0 && args[0] == "auto")
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    return await Romulans.Studio.Media.AutoRunner.RunAsync(services, cts.Token);
}
if (args.Length > 0 && args[0] == "analyze")
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    return await Romulans.Studio.Media.AnalyzerRunner.RunAsync(services, args[1..], cts.Token);
}
try { await services.MigrateAsync(); }
catch (Exception e) { Console.Error.WriteLine($"studio: database not ready: {e.Message}"); }

var builder = McpHost.Create(args);
builder.Services.AddSingleton(services);
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "studio-mcp", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<StudioTools>()
    .WithTools<CigTools>()
    .WithTools<AnalyzeTools>()
    .WithTools<StoryTools>()
    .WithTools<StatementTools>()
    .WithTools<KnowledgeTools>();

await builder.Build().RunAsync();
return 0;
