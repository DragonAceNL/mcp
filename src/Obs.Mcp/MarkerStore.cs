using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Obs.Mcp;

public sealed record Marker(double Seconds, string Label, DateTime Utc);

/// <summary>
/// "Mark this moment" bookmarks for the running recording. They are written next to the video as
/// <c>&lt;name&gt;.markers.json</c> (same base name, so they survive OBS remuxing .mkv → .mp4). Markers set before
/// the output path is known (recording started before this server connected) are kept in a pending file and written
/// when OBS reports the recording stopped.
/// </summary>
public sealed class MarkerStore
{
    private readonly object _gate = new();
    private readonly string _pendingFile;
    private List<Marker> _markers = [];

    public MarkerStore(ObsSettings settings)
    {
        _pendingFile = Path.Combine(settings.DataDir, "markers-pending.json");
        try
        {
            if (File.Exists(_pendingFile))
            {
                var p = JsonSerializer.Deserialize<Pending>(File.ReadAllText(_pendingFile));
                if (p is not null) { CurrentRecording = p.Recording; _markers = p.Markers; }
            }
        }
        catch { /* a corrupt pending file only loses unsaved markers */ }
    }

    public string? CurrentRecording { get; private set; }
    public string? LastRecording { get; private set; }
    public string? LastReplay { get; set; }

    public static string SidecarFor(string video)
        => Path.Combine(Path.GetDirectoryName(video) ?? ".", Path.GetFileNameWithoutExtension(video) + ".markers.json");

    public static IReadOnlyList<Marker> Read(string video)
    {
        var f = SidecarFor(video);
        if (!File.Exists(f)) return [];
        return JsonSerializer.Deserialize<List<Marker>>(File.ReadAllText(f)) ?? [];
    }

    public int Add(double seconds, string label)
    {
        lock (_gate)
        {
            _markers.Add(new Marker(Math.Round(seconds, 2), label, DateTime.UtcNow));
            Save();
            return _markers.Count;
        }
    }

    public void OnRecordState(string state, string? outputPath)
    {
        lock (_gate)
        {
            if (state == "OBS_WEBSOCKET_OUTPUT_STARTED")
            {
                CurrentRecording = outputPath;
                _markers = [];
                Save();
            }
            else if (state == "OBS_WEBSOCKET_OUTPUT_STOPPED")
            {
                var path = outputPath ?? CurrentRecording;
                if (path is not null) LastRecording = path;
                CurrentRecording = path;
                Save();
                CurrentRecording = null;
                _markers = [];
                File.Delete(_pendingFile);
            }
        }
    }

    private void Save()
    {
        if (CurrentRecording is not null && _markers.Count > 0)
        {
            var sidecar = SidecarFor(CurrentRecording);
            var existing = File.Exists(sidecar) ? Read(CurrentRecording) : [];
            var merged = existing.Concat(_markers).DistinctBy(m => (m.Seconds, m.Label)).OrderBy(m => m.Seconds).ToList();
            File.WriteAllText(sidecar, JsonSerializer.Serialize(merged, Indented));
        }
        File.WriteAllText(_pendingFile, JsonSerializer.Serialize(new Pending(CurrentRecording, _markers)));
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private sealed record Pending(string? Recording, List<Marker> Markers);
}

/// <summary>Keeps a connection to OBS whenever it runs, so recording/replay events (paths, markers) are never missed.</summary>
public sealed class ObsWatcher(ObsClient obs, MarkerStore markers) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        obs.EventReceived += (type, data) =>
        {
            switch (type)
            {
                case "RecordStateChanged":
                    markers.OnRecordState(data.GetProperty("outputState").GetString()!,
                        data.TryGetProperty("outputPath", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null);
                    break;
                case "ReplayBufferSaved":
                    markers.LastReplay = data.GetProperty("savedReplayPath").GetString();
                    break;
            }
        };
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!obs.IsConnected)
            {
                try { await obs.EnsureConnectedAsync(stoppingToken); }
                catch (Exception) when (!stoppingToken.IsCancellationRequested) { }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}
