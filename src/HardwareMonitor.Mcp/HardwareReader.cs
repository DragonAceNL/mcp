using System.Security.Principal;
using LibreHardwareMonitor.Hardware;

namespace HardwareMonitor.Mcp;

/// <summary>
/// Reads motherboard / CPU / GPU sensors via LibreHardwareMonitor. The underlying
/// Ring0 kernel driver requires Administrator; without it most temperatures and all
/// fan RPMs are unavailable, which is why live reads only happen in the elevated
/// monitor process and everything else consumes the cached JSON snapshot.
/// </summary>
public sealed class HardwareReader : IDisposable
{
    private readonly Computer _computer;
    private readonly UpdateVisitor _visitor = new();

    public HardwareReader()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = true,
            IsMemoryEnabled = true,
        };
        _computer.Open();
    }

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public Snapshot Read()
    {
        _computer.Accept(_visitor);
        var snapshot = new Snapshot
        {
            Timestamp = DateTimeOffset.UtcNow,
            Elevated = IsElevated(),
        };

        foreach (var hardware in _computer.Hardware)
            AddHardware(hardware, snapshot);

        return snapshot;
    }

    private static void AddHardware(IHardware hardware, Snapshot snapshot)
    {
        var reading = new HardwareReading
        {
            Name = hardware.Name,
            Type = hardware.HardwareType.ToString(),
        };
        foreach (var sensor in hardware.Sensors)
        {
            reading.Sensors.Add(new SensorReading
            {
                Name = sensor.Name,
                Type = sensor.SensorType.ToString(),
                Value = sensor.Value,
                Min = sensor.Min,
                Max = sensor.Max,
            });
        }
        if (reading.Sensors.Count > 0)
            snapshot.Hardware.Add(reading);

        foreach (var sub in hardware.SubHardware)
            AddHardware(sub, snapshot);
    }

    public void Dispose() => _computer.Close();

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
                sub.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}
