using System.Text.Json;
using System.Text.Json.Serialization;

namespace HardwareMonitor.Mcp;

/// <summary>A point-in-time reading of all hardware sensors.</summary>
public sealed class Snapshot
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Host { get; set; } = Environment.MachineName;

    /// <summary>True when the reading was taken by an elevated (Administrator) process.</summary>
    public bool Elevated { get; set; }

    public List<HardwareReading> Hardware { get; set; } = [];
}

public sealed class HardwareReading
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public List<SensorReading> Sensors { get; set; } = [];
}

public sealed class SensorReading
{
    public string Name { get; set; } = "";

    /// <summary>Sensor kind: Temperature, Fan, Control, Load, Voltage, Power, Clock, etc.</summary>
    public string Type { get; set; } = "";
    public float? Value { get; set; }
    public float? Min { get; set; }
    public float? Max { get; set; }
}

/// <summary>Shared location of the cached snapshot written by the elevated monitor.</summary>
public static class SnapshotStore
{
    public static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DragonHW", "sensors.json");

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Write(Snapshot snapshot)
    {
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOptions));
        File.Move(tmp, Path, overwrite: true);
    }

    public static Snapshot? Read()
    {
        if (!File.Exists(Path)) return null;
        try
        {
            return JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(Path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
