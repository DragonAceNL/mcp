using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ModelContextProtocol.Server;
using Romulans.Studio;
using Romulans.Studio.Media;

namespace Studio.Mcp;

/// <summary>
/// The CIG sync: a copy of CIG's YouTube channel (all videos, quality per category) and RSI's ship pictures + Fankit in
/// the library (Dragon Ace, 2026-12-13). The download runs as its own background process so it survives VS Code.
/// </summary>
[McpServerToolType]
public sealed class CigTools(StudioServices s)
{
    [McpServerTool(Name = "cig_status")]
    [Description("CIG sync progress per category (videos done/open/failed/skipped, GB, hours), whether it is running, free space per CIG storage folder and the last log lines.")]
    public async Task<string> Status([Description("Log lines to show (default 15).")] int log_lines = 15, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CigRunner.IsRunning() ? "CIG sync is RUNNING." : "CIG sync is not running.");
        if (CigRunner.ThumbnailsRunning()) sb.AppendLine("Thumbnail backfill is RUNNING.");
        var rows = await s.Cig.StatusAsync(ct);
        if (rows.Count == 0) sb.AppendLine("No channel list yet (start the sync).");
        foreach (var r in rows)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {r.Category,-26} {r.Done,4}/{r.Total,-4} done, {r.Open,4} open, {r.Failed,3} failed, {r.Skipped,3} skipped, {r.Bytes / 1e9,7:0.0} GB, {r.Hours,6:0} h");
        if (rows.Count > 0)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {"Total",-26} {rows.Sum(r => r.Done),4}/{rows.Sum(r => r.Total),-4} done, {rows.Sum(r => r.Bytes) / 1e9:0.0} GB");
        await using (var c = s.Db())
            foreach (var root in c.StorageRoots.Where(r => r.Enabled && r.DefaultSource == Romulans.Studio.Data.MediaSource.CigVideo).ToList())
                sb.AppendLine(CultureInfo.InvariantCulture, $"Storage {root.Name} ({root.Path}): {CigSync.FreeBytes(root.Path) / 1e12:0.00} TB free");
        if (File.Exists(s.Cig.LogFile))
        {
            sb.AppendLine($"Log ({s.Cig.LogFile}):");
            foreach (var l in File.ReadLines(s.Cig.LogFile).TakeLast(Math.Clamp(log_lines, 1, 200))) sb.AppendLine("  " + l);
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "cig_sync_start")]
    [Description("Start the CIG sync in the background (own process, keeps running after VS Code closes): refresh the channel list, fetch new ship pictures/Fankit, then download every video not yet in the library. Safe to run again: only new videos are fetched.")]
    public string Start([Description("Stop after this many videos (default: all).")] int? max = null,
        [Description("Skip ship pictures and Fankit.")] bool no_images = false)
    {
        if (CigRunner.IsRunning()) return "CIG sync is already running; see cig_status.";
        var p = RunnerLauncher.Start(s.Settings, "cig-sync", (max is { } m ? $"--max {m}" : "") + (no_images ? " --no-images" : ""));
        return $"CIG sync started (pid {p}). Follow it with cig_status; log: {s.Cig.LogFile}";
    }

    [McpServerTool(Name = "cig_plex_metadata")]
    [Description("WRITE (Plex): give the Plex library with \"CIG videos\" our own metadata: show = folder name, summary, studio, genres, local poster/background; episode = YouTube title (without \"Star Citizen |\" and the show name), publish date, description, local thumbnail, numbered by date. Fields are locked; only changed items are written. Keeps the library on the Personal Media agent (no online matching). Runs after every CIG download by itself.")]
    public async Task<string> PlexMetadata(
        [Description("Only this show folder (e.g. \"Inside Star Citizen\"); default all.")] string? show = null,
        [Description("Write every item even when unchanged (default false).")] bool force = false,
        CancellationToken ct = default) => (await s.Plex.ApplyAsync(show, force, ct)).ToString();

    [McpServerTool(Name = "cig_thumbs_start")]
    [Description("Start the thumbnail backfill in the background (own process): saves each downloaded CIG video's YouTube thumbnail as \"<video name>.jpg\" next to it (Plex poster), one every 1-2 s from i.ytimg.com. Resumable: skips videos that have one. Not affected by the automation's pause. Progress in cig_status' log.")]
    public string StartThumbnails()
    {
        if (CigRunner.ThumbnailsRunning()) return "The thumbnail backfill is already running; see cig_status.";
        var p = RunnerLauncher.Start(s.Settings, "cig-thumbs", "");
        return $"Thumbnail backfill started (pid {p}). Log: {s.Cig.LogFile}";
    }

    [McpServerTool(Name = "cig_sync_stop")]
    [Description("Ask the running CIG sync to stop after the video it is downloading now.")]
    public string Stop()
    {
        if (!CigRunner.IsRunning()) return "CIG sync is not running.";
        Directory.CreateDirectory(Path.GetDirectoryName(s.Cig.StopFile)!);
        File.WriteAllText(s.Cig.StopFile, DateTime.UtcNow.ToString("o"));
        return "Stop requested; it stops after the current video.";
    }
}
