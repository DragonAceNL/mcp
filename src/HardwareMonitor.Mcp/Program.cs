using System.Text.Json;
using HardwareMonitor.Mcp;
using Mcp.Common.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Modes:
//   (default)   run as an MCP stdio server; tools read the cached snapshot
//               (or take a live reading if this process happens to be elevated).
//   --once      take a single live reading, write the cache, print it to stdout.
//   --monitor   loop forever taking live readings into the cache (run as SYSTEM
//               via a scheduled task so the driver has the privileges it needs).

if (args.Contains("--once"))
{
    using var reader = new HardwareReader();
    var snapshot = reader.Read();
    SnapshotStore.Write(snapshot);
    Console.WriteLine(JsonSerializer.Serialize(snapshot, SnapshotStore.JsonOptions));
    if (!HardwareReader.IsElevated())
        Console.Error.WriteLine("WARNING: not elevated — most temperatures and all fan RPMs will be blank.");
    return;
}

if (args.Contains("--monitor"))
{
    var intervalSeconds = 3;
    var idx = Array.IndexOf(args, "--interval");
    if (idx >= 0 && idx + 1 < args.Length && int.TryParse(args[idx + 1], out var parsed) && parsed > 0)
        intervalSeconds = parsed;

    if (!HardwareReader.IsElevated())
        Console.Error.WriteLine("WARNING: monitor is not elevated — readings will be mostly empty.");

    using var reader = new HardwareReader();
    Console.Error.WriteLine($"HardwareMonitor: writing {SnapshotStore.Path} every {intervalSeconds}s.");
    while (true)
    {
        try
        {
            SnapshotStore.Write(reader.Read());
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"HardwareMonitor read failed: {e.Message}");
        }
        await Task.Delay(TimeSpan.FromSeconds(intervalSeconds));
    }
}

var builder = McpHost.Create(args);
builder.Services.AddSingleton<SensorState>();
builder.Services
    .AddMcpServer(o => o.ServerInfo = new() { Name = "hardwaremonitor-mcp", Version = "0.1.0" })
    .WithStdioServerTransport()
    .WithTools<SensorTools>();

await builder.Build().RunAsync();
