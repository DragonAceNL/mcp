using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Romulans.Studio;
using Romulans.Studio.Data;
using Romulans.Studio.Media;

namespace Studio.Mcp;

/// <summary>
/// Romulans Studio's footage library for Copilot. Agreed rights (Dragon Ace, 2026-12-13): Copilot may search, look,
/// run the helpers (transcripts, scene changes) and PROPOSE pieces — they stay "suggested" until he accepts them in the
/// app. Accepting, editing and deleting pieces, the final cut and publishing are his.
/// </summary>
[McpServerToolType]
public sealed class StudioTools(StudioServices s)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [McpServerTool(Name = "studio_stats")]
    [Description("Library overview: storage folders, files per kind/source, pieces (accepted/suggested), transcripts and scene detection done.")]
    public Task<string> Stats(CancellationToken ct = default) => s.Library.StatsAsync(ct);

    [McpServerTool(Name = "studio_scan")]
    [Description("Import new files from all storage folders (moved/renamed files are recognised, so their pieces stay).")]
    public async Task<string> Scan(CancellationToken ct = default) => (await s.Scanner.ScanAsync(null, ct)).ToString();

    [McpServerTool(Name = "studio_media_list")]
    [Description("List videos/pictures in the library (newest first): id, title, source, length, pieces, transcript/scenes done.")]
    public async Task<string> MediaList(
        [Description("Words in title, file name, source name, tags, description, patch.")] string? query = null,
        [Description("own | cig | other | unknown")] string? source = null,
        [Description("video | image | audio")] string? kind = null,
        [Description("Only files nobody has marked pieces in.")] bool unmarked_only = false,
        int limit = 50, CancellationToken ct = default)
    {
        var list = await s.Library.MediaListAsync(query, ParseSource(source), ParseKind(kind), unmarked_only, false, limit, ct);
        if (list.Count == 0) return "No files match.";
        return string.Join('\n', list.Select(m =>
            $"#{m.Id} {m.Title} — {SourceName(m.Source)}{(m.SourceName is { } n ? " · " + n : "")}, {(m.Kind == MediaKind.Video ? StudioLibrary.Time(m.DurationSec) : m.Kind.ToString().ToLowerInvariant())}, " +
            $"{m.Segments.Count(x => x.Status == SegmentStatus.Accepted)} pieces{(m.Segments.Any(x => x.Status == SegmentStatus.Suggested) ? $" (+{m.Segments.Count(x => x.Status == SegmentStatus.Suggested)} suggested)" : "")}" +
            $"{(m.TranscriptState == JobState.Done ? ", transcript" : "")}{(m.ScenesState == JobState.Done ? ", scenes" : "")}{(m.Patch is { } p ? ", patch " + p : "")}"));
    }

    [McpServerTool(Name = "studio_media")]
    [Description("One file in detail: info, all its pieces, scene changes, and optionally the transcript (what is said, with times) to find moments to propose.")]
    public async Task<string> Media(int id, bool transcript = false, [Description("Max transcript lines (default 300).")] int max_lines = 300, CancellationToken ct = default)
    {
        var m = await s.Library.MediaAsync(id, ct) ?? throw new McpException($"No file #{id}.");
        var sb = new StringBuilder();
        sb.AppendLine($"#{m.Id} {m.Title}");
        sb.AppendLine($"File: {StudioLibrary.FullPath(m)}{(m.Missing ? " (MISSING)" : "")}");
        sb.AppendLine($"Source: {SourceName(m.Source)}{(m.SourceName is { } n ? " · " + n : "")}{(m.SourceUrl is { } u ? " · " + u : "")}{(m.PublishedOn is { } d ? " · " + d.ToString("yyyy-MM-dd", Inv) : "")}");
        sb.AppendLine($"{m.Kind}, {StudioLibrary.Time(m.DurationSec)}, {m.Width}x{m.Height}, {m.Fps:0.##} fps, {m.AudioTracks} audio track(s), patch {m.Patch ?? "-"}");
        if (m.Tags is not null) sb.AppendLine($"Tags: {m.Tags}");
        if (m.Description is not null) sb.AppendLine($"Description: {m.Description}");
        sb.AppendLine($"Pieces ({m.Segments.Count}):");
        foreach (var p in m.Segments.OrderBy(x => x.StartSec)) sb.AppendLine("  " + PieceLine(p));
        var cuts = await s.Library.SceneCutsAsync(id, ct);
        sb.AppendLine(cuts.Count == 0 ? "Scene changes: not detected (studio_detect_scenes)" : $"Scene changes ({cuts.Count}): " + string.Join(", ", cuts.Take(200).Select(c => StudioLibrary.Time(c.TimeSec))));
        if (transcript)
        {
            var lines = await s.Library.TranscriptAsync(id, ct);
            sb.AppendLine(lines.Count == 0 ? "Transcript: none (studio_transcribe)" : $"Transcript ({lines.Count} lines):");
            foreach (var l in lines.Take(Math.Clamp(max_lines, 1, 3000))) sb.AppendLine($"  [{StudioLibrary.Time(l.StartSec)}–{StudioLibrary.Time(l.EndSec)}] {l.Text}");
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "studio_search")]
    [Description("Find shots/pieces for a video. Describe what you need in plain English (\"ship landing on a snowy moon at sunset\"): by default shots are also found by what they LOOK like (image fingerprints of every automatic shot), plus word matches in title, description, tags, ships, place, action, mood, notes or the source video. Ranking: closeness + word match, checked pieces before automatic ones (status auto = cut and described by the analyzer, not checked yet). Talking heads, title cards and dev-tool shots are left out unless all_kinds=true. Also lists where the words are spoken in transcripts.")]
    public async Task<string> Search(
        string? query = null,
        [Description("own | cig | other")] string? source = null,
        string? ship = null, string? place = null, string? action = null,
        [Description("Patch prefix, e.g. 4.5")] string? patch = null,
        string? mood = null,
        [Description("1–5")] int? min_quality = null,
        [Description("true = HUD visible, false = clean")] bool? hud = null,
        [Description("true = original sound usable")] bool? sound = null,
        [Description("accepted | suggested | auto | rejected (default: all but rejected)")] string? status = null,
        double? min_sec = null, double? max_sec = null,
        int limit = 40, bool include_spoken = true,
        [Description("Also search by what shots look like (default true).")] bool meaning = true,
        [Description("Include talking heads, title cards, dev tools/slides.")] bool all_kinds = false,
        CancellationToken ct = default)
    {
        var q = new SegmentQuery
        {
            Text = query, Source = ParseSource(source), Ship = ship, Place = place, Action = action, Patch = patch, Mood = mood,
            MinQuality = min_quality, Hud = hud, Sound = sound, MinSec = min_sec, MaxSec = max_sec, Limit = limit, Meaning = meaning, AllKinds = all_kinds,
            Status = status?.ToLowerInvariant() switch { "accepted" => SegmentStatus.Accepted, "suggested" => SegmentStatus.Suggested, "rejected" => SegmentStatus.Rejected, "auto" => SegmentStatus.Auto, _ => null },
        };
        var hits = await s.Library.SearchAsync(q, ct);
        var sb = new StringBuilder();
        sb.AppendLine(hits.Count == 0 ? "No marked pieces match." : $"{hits.Count} piece(s):");
        foreach (var h in hits) sb.AppendLine($"  {PieceLine(h.Segment)}{(h.Similarity is { } sim ? $" ~{sim:0.00}" : "")}  ← #{h.Media.Id} {h.Media.Title} ({SourceName(h.Media.Source)})");
        if (include_spoken && !string.IsNullOrWhiteSpace(query))
        {
            var spoken = await s.Library.SearchTranscriptsAsync(query, 30, ct);
            if (spoken.Count > 0)
            {
                sb.AppendLine($"Spoken in transcripts ({spoken.Count}):");
                foreach (var t in spoken) sb.AppendLine($"  #{t.Media.Id} {t.Media.Title} at {StudioLibrary.Time(t.Line.StartSec)}: \"{t.Line.Text}\"");
            }
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "studio_piece")]
    [Description("One piece in detail (with its file path, for cutting).")]
    public async Task<string> Piece(int id, CancellationToken ct = default)
    {
        var h = await s.Library.SegmentAsync(id, ct) ?? throw new McpException($"No piece #{id}.");
        var p = h.Segment;
        return string.Join('\n',
            PieceLine(p),
            $"Description: {p.Description ?? "-"}",
            $"Tags: {p.Tags ?? "-"}   Mood: {p.Mood ?? "-"}   Notes: {p.Notes ?? "-"}",
            $"From: #{h.Media.Id} {h.Media.Title} ({SourceName(h.Media.Source)}{(h.Media.SourceName is { } n ? " · " + n : "")})",
            $"File: {h.FullPath}",
            $"Created by {p.CreatedBy} {p.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}, used {p.UseCount}×");
    }

    [McpServerTool(Name = "studio_suggest_piece")]
    [Description("Propose a piece (start–end in a file) with its description. It is saved as SUGGESTED (gold in the app) until Dragon Ace accepts it. Use the transcript, scene changes and studio_frames to pick good start/end points. Use existing names (studio_vocabulary) for ships, places, actions.")]
    public async Task<string> SuggestPiece(
        int media_id,
        [Description("Seconds or [h:]m:ss[.ms]")] string start,
        [Description("Seconds or [h:]m:ss[.ms]")] string end,
        string title, string? description = null, string? ships = null, string? place = null, string? action = null,
        string? tags = null, string? patch = null, string? mood = null, int? quality = null, bool? hud = null, bool? sound = null, string? notes = null,
        CancellationToken ct = default)
    {
        try
        {
            var seg = await s.Library.SaveSegmentAsync(new Segment
            {
                MediaFileId = media_id, StartSec = StudioLibrary.ParseTime(start), EndSec = StudioLibrary.ParseTime(end), Title = title,
                Description = description, Ships = ships, Place = place, Action = action, Tags = tags, Patch = patch, Mood = mood,
                Quality = quality, HudVisible = hud, SoundUsable = sound, Notes = notes, Status = SegmentStatus.Suggested, CreatedBy = "copilot",
            }, ct);
            return $"Suggested piece #{seg.Id}: {PieceLine(seg)} (waiting for Dragon Ace to accept it in Romulans Studio)";
        }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "studio_frames")]
    [Description("Look at a piece or a time range: a contact sheet of evenly spaced frames (returns the image). Give piece_id, or media_id + start + end.")]
    public async Task<IEnumerable<ContentBlock>> Frames(int? piece_id = null, int? media_id = null, string? start = null, string? end = null,
        [Description("Frames (default 8, max 24).")] int count = 8, CancellationToken ct = default)
    {
        string path; double a, b; string label;
        if (piece_id is { } pid)
        {
            var h = await s.Library.SegmentAsync(pid, ct) ?? throw new McpException($"No piece #{pid}.");
            path = h.FullPath; a = h.Segment.StartSec; b = h.Segment.EndSec; label = $"piece #{pid} {h.Segment.Title}";
        }
        else if (media_id is { } mid)
        {
            var m = await s.Library.MediaAsync(mid, ct) ?? throw new McpException($"No file #{mid}.");
            path = StudioLibrary.FullPath(m);
            a = start is null ? 0 : StudioLibrary.ParseTime(start);
            b = end is null ? m.DurationSec : StudioLibrary.ParseTime(end);
            label = $"#{mid} {m.Title}";
        }
        else throw new McpException("Give piece_id, or media_id (+ start/end).");
        var file = Path.Combine(Path.GetTempPath(), $"studio-sheet-{Guid.NewGuid():N}.jpg");
        try
        {
            await s.Ffmpeg.ContactSheetAsync(path, a, b, count, file, ct);
            var bytes = await File.ReadAllBytesAsync(file, ct);
            var n = Math.Clamp(count, 1, 24);
            var times = Enumerable.Range(0, n).Select(i => StudioLibrary.Time(a + (b - a) * (i + 0.5) / n));
            return [new TextContentBlock { Text = $"{label}: frames at {string.Join(", ", times)} (left→right, top→bottom)" }, ImageContentBlock.FromBytes(bytes, "image/jpeg")];
        }
        finally { try { File.Delete(file); } catch { } }
    }

    [McpServerTool(Name = "studio_export_piece")]
    [Description("Cut a piece out as an MP4 (H.264/AAC) for drafts or the obs clip tools; returns the file path.")]
    public async Task<string> ExportPiece(int id, string? output = null, CancellationToken ct = default) =>
        "Saved " + await s.Library.ExportSegmentAsync(id, output, ct);

    [McpServerTool(Name = "studio_transcribe")]
    [Description("Make (or redo) the transcript of a file with Whisper on this PC. Takes a while for long videos (the first run downloads the model).")]
    public async Task<string> Transcribe(int media_id, [Description("auto, en, nl…")] string language = "auto",
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var n = await s.Library.TranscribeAsync(media_id, language, new Progress<double>(p => progress?.Report(new() { Progress = (float)p, Total = 1 })), ct);
        return $"Transcript ready: {n} lines (studio_media id={media_id} transcript=true to read it).";
    }

    [McpServerTool(Name = "studio_detect_scenes")]
    [Description("Find scene changes (cuts, big camera moves) in a video: good start/end points for pieces.")]
    public async Task<string> DetectScenes(int media_id, [Description("0.1–0.6, lower = more (default 0.3)")] double threshold = 0.3,
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var n = await s.Library.DetectScenesAsync(media_id, threshold, new Progress<double>(p => progress?.Report(new() { Progress = (float)p, Total = 1 })), ct);
        return $"{n} scene changes saved.";
    }

    [McpServerTool(Name = "studio_vocabulary")]
    [Description("Names already used in a field, most used first, so new pieces use the same words: ships, place, action, mood, tags, patch, sourcename.")]
    public async Task<string> Vocabulary(string field, int limit = 80, CancellationToken ct = default)
    {
        try
        {
            var v = await s.Library.VocabularyAsync(field, ct);
            return v.Count == 0 ? "Nothing used yet." : string.Join(", ", v.Take(limit).Select(x => $"{x.Value} ({x.Count})"));
        }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "studio_open")]
    [Description("Open Romulans Studio on Dragon Ace's screen at a file (and time or piece), e.g. to show him suggested pieces.")]
    public string Open(int media_id, string? at = null, int? piece_id = null)
    {
        var exe = FindApp() ?? throw new McpException("Romulans Studio is not built (tools\\Studio\\Romulans.Studio).");
        var args = new List<string> { "--open", media_id.ToString(Inv) };
        if (at is not null) args.AddRange(["--at", StudioLibrary.ParseTime(at).ToString("0.###", Inv)]);
        if (piece_id is { } p) args.AddRange(["--piece", p.ToString(Inv)]);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
        return $"Opened Romulans Studio at #{media_id}.";
    }

    public static string AppExe() => FindApp() ?? throw new McpException("Romulans Studio is not built (tools\\Studio\\Romulans.Studio).");

    private static string? FindApp()
    {
        var env = Environment.GetEnvironmentVariable("STUDIO_APP");
        if (env is not null && File.Exists(env)) return env;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Source", "repos", "Romulans", "tools", "Studio", "Romulans.Studio", "bin");
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "RomulansStudio.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    private static string PieceLine(Segment p) =>
        $"#{p.Id} [{StudioLibrary.Time(p.StartSec)}–{StudioLibrary.Time(p.EndSec)}, {p.DurationSec:0.0}s] {p.Title}" +
        (p.Status != SegmentStatus.Accepted ? $" ({p.Status.ToString().ToLowerInvariant()}{(p.Status == SegmentStatus.Suggested ? " by " + p.CreatedBy : "")})" : "") +
        Facts(p);

    private static string Facts(Segment p)
    {
        var f = new[]
        {
            p.Kind is ShotKind.Talking or ShotKind.Title or ShotKind.Dev ? p.Kind.ToString().ToLowerInvariant() : null,
            p.Ships, p.Place, p.Action, p.Mood, p.Patch, p.Quality is { } q ? $"q{q}" : null, p.Score is { } sc && p.Status == SegmentStatus.Auto ? $"auto-score {sc:0.00}" : null,
            p.HudVisible switch { true => "HUD", false => "no HUD", _ => null }, p.SoundUsable switch { true => "sound ok", false => "no sound", _ => null },
        }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        return f.Count == 0 ? "" : " — " + string.Join(" · ", f);
    }

    private static string SourceName(MediaSource s) => s switch
    {
        MediaSource.OwnGameplay => "own gameplay", MediaSource.CigVideo => "CIG video", MediaSource.Other => "other", _ => "source not set",
    };

    private static MediaSource? ParseSource(string? s) => s?.ToLowerInvariant() switch
    {
        "own" or "owngameplay" or "gameplay" => MediaSource.OwnGameplay, "cig" or "cigvideo" => MediaSource.CigVideo,
        "other" => MediaSource.Other, "unknown" => MediaSource.Unknown, null or "" => null,
        _ => throw new McpException("source: own, cig, other or unknown"),
    };

    private static MediaKind? ParseKind(string? k) => k?.ToLowerInvariant() switch
    {
        "video" => MediaKind.Video, "image" or "picture" => MediaKind.Image, "audio" or "sound" => MediaKind.Audio, null or "" => null,
        _ => throw new McpException("kind: video, image or audio"),
    };
}
