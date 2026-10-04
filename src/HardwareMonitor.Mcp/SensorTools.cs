using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HardwareMonitor.Mcp;

[McpServerToolType]
public sealed class SensorTools(SensorState state)
{
    [McpServerTool(Name = "hw_summary")]
    [Description("High-level health: CPU package + hottest core temperature, GPU temperature, every fan RPM and fan-control percentage, plus how old the reading is. The best first call to answer \"is it hot / are the fans justified\".")]
    public string Summary()
    {
        var (snapshot, ageSeconds) = state.Get();
        if (snapshot is null) return NoData();

        var temps = AllSensors(snapshot, "Temperature");
        var fans = AllSensors(snapshot, "Fan");
        var controls = AllSensors(snapshot, "Control");

        return Json(new
        {
            host = snapshot.Host,
            readingAgeSeconds = Math.Round(ageSeconds, 1),
            readingElevated = snapshot.Elevated,
            cpuPackageTempC = temps.FirstOrDefault(t => t.sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)).sensor?.Value,
            cpuHottestCoreTempC = temps.Where(t => t.hw.Contains("Core", StringComparison.OrdinalIgnoreCase) || t.sensor.Name.StartsWith("CPU Core", StringComparison.OrdinalIgnoreCase)).Select(t => t.sensor.Value).Where(v => v is not null).DefaultIfEmpty().Max(),
            gpuTempC = temps.FirstOrDefault(t => t.hw.Contains("GPU", StringComparison.OrdinalIgnoreCase) || t.sensor.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase)).sensor?.Value,
            fans = fans.Select(f => new { hardware = f.hw, name = f.sensor.Name, rpm = f.sensor.Value }),
            fanControlPercent = controls.Select(c => new { hardware = c.hw, name = c.sensor.Name, percent = c.sensor.Value }),
            monitor = MonitorHealth(snapshot, ageSeconds),
        });
    }

    [McpServerTool(Name = "hw_temperatures")]
    [Description("Every temperature sensor (CPU package, per-core, motherboard, VRM, chipset, GPU, storage) in degrees Celsius, with session min/max.")]
    public string Temperatures() => Section("Temperature");

    [McpServerTool(Name = "hw_fans")]
    [Description("Every fan sensor: Fan sensors are RPM, Control sensors are the commanded duty percentage. Use to see whether fans are actually spinning at 100%.")]
    public string Fans()
    {
        var (snapshot, ageSeconds) = state.Get();
        if (snapshot is null) return NoData();
        return Json(new
        {
            readingAgeSeconds = Math.Round(ageSeconds, 1),
            fansRpm = AllSensors(snapshot, "Fan").Select(f => new { hardware = f.hw, name = f.sensor.Name, rpm = f.sensor.Value, min = f.sensor.Min, max = f.sensor.Max }),
            controlPercent = AllSensors(snapshot, "Control").Select(c => new { hardware = c.hw, name = c.sensor.Name, percent = c.sensor.Value }),
            monitor = MonitorHealth(snapshot, ageSeconds),
        });
    }

    [McpServerTool(Name = "hw_raw")]
    [Description("The full sensor snapshot: all hardware and every sensor (temperature, fan, control, load, clock, voltage, power). Use when a specific value isn't in the summary.")]
    public string Raw()
    {
        var (snapshot, ageSeconds) = state.Get();
        if (snapshot is null) return NoData();
        return Json(new { readingAgeSeconds = Math.Round(ageSeconds, 1), monitor = MonitorHealth(snapshot, ageSeconds), snapshot });
    }

    [McpServerTool(Name = "hw_refresh")]
    [Description("Force a fresh live reading. Only works when this MCP process is itself elevated; otherwise it reports the cached snapshot written by the monitor scheduled task.")]
    public string Refresh()
    {
        if (!HardwareReader.IsElevated())
            return Json(new
            {
                refreshed = false,
                reason = "MCP process is not elevated; serving cached snapshot from the monitor task.",
                snapshotPath = SnapshotStore.Path,
            });

        using var reader = new HardwareReader();
        var snapshot = reader.Read();
        SnapshotStore.Write(snapshot);
        return Json(new { refreshed = true, snapshot });
    }

    [McpServerTool(Name = "hw_status")]
    [Description("Reports whether the elevated monitor is running and the snapshot is fresh. If it is not, returns the exact command the user must run (once, elevated) to install the SYSTEM monitor task.")]
    public string Status()
    {
        var (snapshot, ageSeconds) = state.Get();
        var health = MonitorHealth(snapshot, ageSeconds);
        return Json(new
        {
            healthy = health is null,
            readingAgeSeconds = snapshot is null ? (double?)null : Math.Round(ageSeconds, 1),
            readingElevated = snapshot?.Elevated,
            snapshotPath = SnapshotStore.Path,
            monitor = health,
        });
    }

    private string Section(string sensorType)
    {
        var (snapshot, ageSeconds) = state.Get();
        if (snapshot is null) return NoData();
        return Json(new
        {
            readingAgeSeconds = Math.Round(ageSeconds, 1),
            monitor = MonitorHealth(snapshot, ageSeconds),
            sensors = AllSensors(snapshot, sensorType)
                .Select(s => new { hardware = s.hw, name = s.sensor.Name, value = s.sensor.Value, min = s.sensor.Min, max = s.sensor.Max }),
        });
    }

    private static List<(string hw, SensorReading sensor)> AllSensors(Snapshot snapshot, string sensorType)
        => snapshot.Hardware
            .SelectMany(h => h.Sensors
                .Where(s => s.Type.Equals(sensorType, StringComparison.OrdinalIgnoreCase))
                .Select(s => (h.Name, s)))
            .ToList();

    private string NoData() => Json(new
    {
        error = "No sensor snapshot available — the elevated monitor task has never written one.",
        snapshotPath = SnapshotStore.Path,
        fix = InstallCommand,
    });

    // Seconds after which a snapshot is considered stale (monitor likely stopped).
    private const int StaleSeconds = 30;

    private const string InstallCommand =
        "Run ONCE in an elevated (Administrator) PowerShell: " +
        "cd \"C:\\Users\\Dragon Ace\\Source\\repos\\mcp\\src\\HardwareMonitor.Mcp\"; .\\install-task.ps1 " +
        "— this registers a SYSTEM scheduled task so sensors can be read. VS Code must NOT run elevated.";

    /// <summary>Null when the monitor is healthy; otherwise an actionable problem + fix.</summary>
    private static object? MonitorHealth(Snapshot? snapshot, double ageSeconds)
    {
        if (snapshot is null)
            return new { ok = false, problem = "No snapshot has ever been written.", fix = InstallCommand };
        if (!snapshot.Elevated)
            return new { ok = false, problem = "Snapshot came from a non-elevated process: CPU temperatures and fan RPMs are blank because the elevated monitor task is not running.", fix = InstallCommand };
        if (ageSeconds > StaleSeconds)
            return new { ok = false, problem = $"Snapshot is {ageSeconds:N0}s old; the monitor task appears to have stopped.", fix = InstallCommand };
        return null;
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static string Json(object o) => JsonSerializer.Serialize(o, Indented);
}

/// <summary>Serves sensor data: a live read when elevated, otherwise the cached snapshot.</summary>
public sealed class SensorState
{
    public (Snapshot? snapshot, double ageSeconds) Get()
    {
        if (HardwareReader.IsElevated())
        {
            try
            {
                using var reader = new HardwareReader();
                var live = reader.Read();
                SnapshotStore.Write(live);
                return (live, 0);
            }
            catch
            {
                // fall through to cache
            }
        }

        var cached = SnapshotStore.Read();
        if (cached is null) return (null, 0);
        return (cached, (DateTimeOffset.UtcNow - cached.Timestamp).TotalSeconds);
    }
}
