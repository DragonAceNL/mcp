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
