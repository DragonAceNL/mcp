using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using Romulans.Studio;
using Romulans.Studio.Data;
using Romulans.Studio.Media;

namespace Studio.Mcp;

/// <summary>
/// The analyzer: cuts every video into shots automatically, fingerprints and describes them (Dragon Ace, 2026-12-13).
/// Runs as its own background process (GPU: ffmpeg decode, SigLIP worker, Ollama Qwen2.5-VL).
/// </summary>
[McpServerToolType]
public sealed class AnalyzeTools(StudioServices s)
{
    [McpServerTool(Name = "studio_auto_status")]
    [Description("The automation (CIG sync + analyzer running by themselves): running or not, paused and why, allowed hours, daily CIG check time, last log lines.")]
    public string AutoStatus(int log_lines = 10)
    {
        var a = AutomationSettings.Load(s.Settings);
        var sb = new StringBuilder();
        sb.AppendLine(AutoRunner.IsRunning() ? "Automation is RUNNING." : "Automation is NOT running (the scheduled task starts it at login and every hour).");
        sb.AppendLine($"Analyzer {(AnalyzerRunner.IsRunning() ? "running" : "not running")}, CIG sync {(CigRunner.IsRunning() ? "running" : "not running")}.");
        sb.AppendLine(new PauseGate(s.Settings).Reason() is { } why ? $"PAUSED: {why}." : "Not paused.");
        sb.AppendLine($"Allowed hours {a.Hours}; pauses while {string.Join(", ", a.PauseWhileRunning)} runs; CIG check daily at {a.CigCheckAt}; paused by hand: {(a.Paused ? "yes" : "no")}; AI descriptions: {(a.Describe ? "on" : "off")}.");
        var log = AutoRunner.LogFile(s.Settings);
        if (File.Exists(log)) foreach (var l in File.ReadLines(log).TakeLast(Math.Clamp(log_lines, 1, 100))) sb.AppendLine("  " + l);
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "studio_auto_settings")]
    [Description("Change the automation: pause/resume by hand, allowed hours (\"HH:mm-HH:mm\", may pass midnight; \"00:00-24:00\" = always), the daily CIG check time, which programs pause it (default StarCitizen), and whether shots get AI descriptions (describe=false: videos are still cut into shots, descriptions wait for a better method). Only what is given changes.")]
    public string AutoSettings(bool? paused = null, string? hours = null, string? cig_check_at = null,
        [Description("Comma-separated process names without .exe")] string? pause_while_running = null, bool? describe = null)
    {
        var a = AutomationSettings.Load(s.Settings);
        a = a with
        {
            Paused = paused ?? a.Paused,
            Describe = describe ?? a.Describe,
            Hours = hours ?? a.Hours,
            CigCheckAt = cig_check_at ?? a.CigCheckAt,
            PauseWhileRunning = pause_while_running is null ? a.PauseWhileRunning
                : pause_while_running.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n).ToList(),
        };
        try { a.Save(s.Settings); }
        catch (InvalidOperationException e) { throw new ModelContextProtocol.McpException(e.Message); }
        return AutoStatus(3);
    }

    [McpServerTool(Name = "studio_analyze_status")]
    [Description("Automatic shots: is the analyzer running, videos done/open/failed, shots per kind, how many are checked, and the last log lines.")]
    public async Task<string> Status(int log_lines = 15, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine(AnalyzerRunner.IsRunning() ? "Analyzer is RUNNING." : "Analyzer is not running.");
        await using (var c = s.Db())
        {
            var videos = await c.MediaFiles.Where(m => m.Kind == MediaKind.Video && !m.Missing).GroupBy(m => m.AnalysisState)
                .Select(g => new { g.Key, N = g.Count(), H = g.Sum(m => m.DurationSec) / 3600 }).ToListAsync(ct);
            sb.AppendLine("Videos: " + string.Join(", ", videos.OrderBy(v => v.Key).Select(v => $"{v.Key switch { JobState.None => "waiting", JobState.Running => "busy", _ => v.Key.ToString().ToLowerInvariant() }} {v.N} ({v.H:0} h)")));
            var shots = await c.Segments.GroupBy(x => new { x.Kind, x.Status }).Select(g => new { g.Key.Kind, g.Key.Status, N = g.Count() }).ToListAsync(ct);
            foreach (var k in shots.GroupBy(x => x.Kind).OrderBy(g => g.Key))
                sb.AppendLine($"  {k.Key,-9} {k.Sum(x => x.N),7} shots: " + string.Join(", ", k.OrderBy(x => x.Status).Select(x => $"{x.Status.ToString().ToLowerInvariant()} {x.N}")));
            foreach (var f in await c.MediaFiles.Where(m => m.AnalysisState == JobState.Failed).OrderByDescending(m => m.UpdatedUtc).Take(5).Select(m => new { m.Id, m.Title, m.AnalysisError }).ToListAsync(ct))
                sb.AppendLine($"  failed #{f.Id} {f.Title}: {f.AnalysisError}");
        }
        var log = AnalyzerRunner.LogFile(s.Settings);
        if (File.Exists(log))
        {
            sb.AppendLine($"Log ({log}):");
            foreach (var l in File.ReadLines(log).TakeLast(Math.Clamp(log_lines, 1, 200))) sb.AppendLine("  " + l);
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "studio_analyze_start")]
    [Description("Start the analyzer in the background (own process; keeps running and picks up new downloads/recordings until stopped). Needs the Ollama app running.")]
    public string Start([Description("Stop after this many videos (default: all, keep watching).")] int? max = null,
        [Description("Stop when nothing is left instead of watching for new files.")] bool once = false)
    {
        if (AnalyzerRunner.IsRunning()) return "The analyzer is already running; see studio_analyze_status.";
        var p = RunnerLauncher.Start(s.Settings, "analyze", (max is { } m ? $"--max {m}" : "") + (once ? " --once" : ""));
        return $"Analyzer started (pid {p}). Follow it with studio_analyze_status; log: {AnalyzerRunner.LogFile(s.Settings)}";
    }

    [McpServerTool(Name = "studio_analyze_stop")]
    [Description("Ask the analyzer to stop after the current video.")]
    public string Stop()
    {
        if (!AnalyzerRunner.IsRunning()) return "The analyzer is not running.";
        File.WriteAllText(AnalyzerRunner.StopFile(s.Settings), DateTime.UtcNow.ToString("o"));
        return "Stop requested.";
    }

    [McpServerTool(Name = "studio_redescribe")]
    [Description("Describe automatic shots again with the current method (more frames from the video, Star Citizen terms, on-screen text, the old description as a hint) — e.g. when a description misses key details. Checked shots are never changed. Shows old and new.")]
    public async Task<string> Redescribe([Description("Comma-separated shot (segment) ids, max 30.")] string ids, CancellationToken ct = default)
    {
        var list = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).Take(30).ToList();
        var before = new Dictionary<int, string>();
        await using (var c = s.Db())
            foreach (var x in await c.Segments.Where(x => list.Contains(x.Id)).ToListAsync(ct)) before[x.Id] = $"{x.Title} | {x.Description}";
        var ships = await ShipNames.LoadAsync(s.Settings, ct);
        var log = new List<string>();
        var n = await s.Analyzer.RedescribeAsync(list.Count, ships, log.Add, ct, list);
        var sb = new StringBuilder($"{n} of {list.Count} described again.\n");
        await using (var c = s.Db())
            foreach (var x in await c.Segments.Where(x => list.Contains(x.Id)).OrderBy(x => x.Id).ToListAsync(ct))
                sb.AppendLine($"#{x.Id} [{x.Status}]\n  before: {before.GetValueOrDefault(x.Id)}\n  now:    {x.Title} | {x.Description} | tags: {x.Tags}");
        foreach (var l in log) sb.AppendLine(l);
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "studio_analyze_again")]
    [Description("Put videos back in the analyzer's queue (failed ones, or one video by id, e.g. after a better model). Its automatic shots are redone; checked pieces stay.")]
    public async Task<string> Again(int? media_id = null, bool failed = false, CancellationToken ct = default)
    {
        await using var c = s.Db();
        var q = c.MediaFiles.AsQueryable();
        if (media_id is { } id) q = q.Where(m => m.Id == id);
        else if (failed) q = q.Where(m => m.AnalysisState == JobState.Failed);
        else return "Give media_id or failed=true.";
        var n = await q.ExecuteUpdateAsync(x => x.SetProperty(m => m.AnalysisState, JobState.None).SetProperty(m => m.AnalysisError, (string?)null), ct);
        return $"{n} video(s) queued again.";
    }
}
