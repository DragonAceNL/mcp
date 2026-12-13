using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Obs.Mcp;

public sealed record TimeRange(double Start, double End);
public sealed record SubtitleLine(double Start, double End, string Text);

/// <summary>Pure analysis helpers (ffmpeg filters → numbers) shared by the clip and highlight tools.</summary>
public static partial class Analysis
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"silence_start:\s*(-?[\d.]+)")] private static partial Regex SilenceStartRe();
    [GeneratedRegex(@"silence_end:\s*([\d.]+)")] private static partial Regex SilenceEndRe();
    [GeneratedRegex(@"pts_time:([\d.]+)")] private static partial Regex PtsTimeRe();

    public static async Task<List<TimeRange>> SilencesAsync(Ffmpeg ff, string input, int track, double thresholdDb, double minSilence, CancellationToken ct)
    {
        var log = await ff.RunAsync(["-i", input, "-vn", "-map", $"0:a:{track}",
            "-af", string.Create(Inv, $"silencedetect=noise={thresholdDb:0.#}dB:d={minSilence:0.###}"), "-f", "null", "-"], null, null, ct);
        var result = new List<TimeRange>();
        double? open = null;
        foreach (var line in log.Split('\n'))
        {
            if (SilenceStartRe().Match(line) is { Success: true } s) open = Math.Max(0, double.Parse(s.Groups[1].Value, Inv));
            else if (SilenceEndRe().Match(line) is { Success: true } e && open is not null)
            {
                result.Add(new TimeRange(open.Value, double.Parse(e.Groups[1].Value, Inv)));
                open = null;
            }
        }
        if (open is not null) result.Add(new TimeRange(open.Value, double.MaxValue)); // silent until the end
        return result;
    }

    /// <summary>Complement of the silences, each kept part padded by <paramref name="padding"/> seconds (clamped, merged).</summary>
    public static List<TimeRange> KeepRanges(IReadOnlyList<TimeRange> silences, double duration, double padding)
    {
        var keep = new List<TimeRange>();
        double cursor = 0;
        foreach (var s in silences.OrderBy(s => s.Start))
        {
            var cutStart = s.Start + padding;
            var cutEnd = Math.Min(s.End, duration) - padding;
            if (cutEnd - cutStart < 0.1) continue; // too short once padded
            if (cutStart > cursor) keep.Add(new TimeRange(cursor, cutStart));
            cursor = Math.Max(cursor, cutEnd);
        }
        if (duration - cursor > 0.05) keep.Add(new TimeRange(cursor, duration));
        return keep;
    }

    /// <summary>atempo only accepts 0.5–2 per stage (pitch preserved), so chain stages for larger factors.</summary>
    public static string AtempoChain(double factor)
    {
        var stages = new List<string>();
        var f = factor;
        while (f > 2) { stages.Add("atempo=2"); f /= 2; }
        while (f < 0.5) { stages.Add("atempo=0.5"); f /= 0.5; }
        stages.Add(string.Create(Inv, $"atempo={f:0.#####}"));
        return string.Join(',', stages);
    }

    /// <summary>RMS loudness in dB per second of audio track <paramref name="track"/>.</summary>
    public static async Task<double[]> LoudnessPerSecondAsync(Ffmpeg ff, string input, int track, double duration, IProgress<ModelContextProtocol.ProgressNotificationValue>? progress, CancellationToken ct)
    {
        using var wd = new WorkDir();
        await ff.RunAsync(["-i", input, "-vn", "-map", $"0:a:{track}", "-af",
            "aresample=8000,asetnsamples=n=8000:p=0,astats=metadata=1:reset=1,ametadata=mode=print:key=lavfi.astats.Overall.RMS_level:file=loud.txt",
            "-f", "null", "-"], duration, progress, ct, wd.Path);
        var values = new List<double>();
        foreach (var line in File.ReadLines(wd.File("loud.txt")))
        {
            var i = line.IndexOf("RMS_level=", StringComparison.Ordinal);
            if (i < 0) continue;
            var v = line[(i + 10)..].Trim();
            values.Add(double.TryParse(v, NumberStyles.Float, Inv, out var d) && !double.IsInfinity(d) ? Math.Max(d, -100) : -100);
        }
        return values.ToArray();
    }

    /// <summary>Times of hard scene changes (cuts, big camera moves).</summary>
    public static async Task<List<double>> SceneChangesAsync(Ffmpeg ff, string input, double threshold, double duration, IProgress<ModelContextProtocol.ProgressNotificationValue>? progress, CancellationToken ct)
    {
        using var wd = new WorkDir();
        await ff.RunAsync(["-i", input, "-an", "-map", "0:v:0", "-vf",
            string.Create(Inv, $"fps=10,scale=320:-2,select='gt(scene,{threshold:0.###})',metadata=mode=print:file=scenes.txt"),
            "-f", "null", "-"], duration, progress, ct, wd.Path);
        return File.ReadLines(wd.File("scenes.txt"))
            .Select(l => PtsTimeRe().Match(l)).Where(m => m.Success)
            .Select(m => double.Parse(m.Groups[1].Value, Inv)).ToList();
    }

    public static List<SubtitleLine> ReadSrt(string path)
    {
        var result = new List<SubtitleLine>();
        foreach (var block in File.ReadAllText(path).Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var timing = lines.FirstOrDefault(l => l.Contains("-->"));
            if (timing is null) continue;
            var parts = timing.Split("-->", StringSplitOptions.TrimEntries);
            var text = string.Join(' ', lines.SkipWhile(l => l != timing).Skip(1));
            result.Add(new SubtitleLine(TimeCode.Parse(parts[0].Replace(',', '.')), TimeCode.Parse(parts[1].Replace(',', '.')), text));
        }
        return result;
    }

    public static string WriteSrt(IEnumerable<SubtitleLine> lines)
    {
        var sb = new StringBuilder();
        var i = 1;
        foreach (var l in lines)
            sb.Append(i++).Append('\n').Append(TimeCode.Srt(l.Start)).Append(" --> ").Append(TimeCode.Srt(l.End)).Append('\n').Append(l.Text.Trim()).Append("\n\n");
        return sb.ToString();
    }
}

[McpServerToolType]
public sealed partial class AnalysisTools(Ffmpeg ff)
{
    [GeneratedRegex(@"\b(oh my god|omg|wow|no+ ?way|let'?s go+|holy|what the|wtf|yes+|nice|insane|clutch|run|help|oh no|haha+|look at that)\b|!", RegexOptions.IgnoreCase)]
    private static partial Regex HypeRe();

    [McpServerTool(Name = "clip_silences")]
    [Description("Find the quiet parts (dead air) in a video's audio: list of silence ranges and how much clip_remove_silence would cut.")]
    public async Task<string> Silences(string input,
        double threshold_db = -35, double min_silence = 0.8, double padding = 0.2, int audio_track = 0, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        if (!m.HasAudio) throw new McpException("No audio track.");
        var s = await Analysis.SilencesAsync(ff, input, Math.Min(audio_track, m.AudioTracks - 1), threshold_db, min_silence, ct);
        var keep = Analysis.KeepRanges(s, m.Duration, padding);
        var kept = keep.Sum(k => k.End - k.Start);
        var rows = s.Take(200).Select(r => $"{TimeCode.Format(r.Start)} – {TimeCode.Format(Math.Min(r.End, m.Duration))}  ({Math.Min(r.End, m.Duration) - r.Start:0.0}s)");
        return $"{s.Count} silences below {threshold_db} dB ≥ {min_silence}s. Jump-cut would go {TimeCode.Format(m.Duration)} → {TimeCode.Format(kept)}.\n" + string.Join('\n', rows);
    }

    [McpServerTool(Name = "clip_scenes")]
    [Description("Detect scene changes / hard cuts / sudden big motion (score threshold 0–1, lower = more sensitive).")]
    public async Task<string> Scenes(string input, double threshold = 0.35,
        IProgress<ModelContextProtocol.ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        var t = await Analysis.SceneChangesAsync(ff, input, threshold, m.Duration, progress, ct);
        return t.Count == 0 ? "No scene changes at this threshold." : $"{t.Count} scene changes:\n" + string.Join('\n', t.Take(300).Select(TimeCode.Format));
    }

    [McpServerTool(Name = "clip_find_highlights")]
    [Description("Suggest the best moments of a long recording for clips: scores windows on loud peaks (shouting, explosions), your obs_mark markers, scene changes and — when a transcript .srt exists next to the video (clip_transcribe) — excited speech. Returns ranked time ranges with reasons and what was said; check them with clip_frames, then cut with clip_trim/clip_short.")]
    public async Task<string> FindHighlights(string input,
        [Description("How many highlights (default 5).")] int count = 5,
        [Description("Highlight length in seconds (default 30; 15–60 for Shorts).")] double window = 30,
        [Description("Audio track to analyse (0 = OBS track 1).")] int audio_track = 0,
        [Description("Also detect scene changes (slower on long videos).")] bool scenes = false,
        IProgress<ModelContextProtocol.ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        if (!m.HasAudio) throw new McpException("No audio track to analyse.");
        var loud = await Analysis.LoudnessPerSecondAsync(ff, input, Math.Min(audio_track, m.AudioTracks - 1), m.Duration, progress, ct);
        var marks = MarkerStore.Read(input);
        var cuts = scenes ? await Analysis.SceneChangesAsync(ff, input, 0.35, m.Duration, progress, ct) : [];
        var srt = Path.ChangeExtension(input, ".srt");
        var subs = File.Exists(srt) ? Analysis.ReadSrt(srt) : [];

        var sorted = loud.Where(v => v > -90).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return "The audio is silent; no loudness highlights.";
        double median = sorted[sorted.Length / 2], p95 = sorted[(int)(sorted.Length * 0.95)];
        var w = (int)Math.Clamp(window, 5, 600);
        var candidates = new List<(int Start, double Score, string Why)>();
        for (var st = 0; st + Math.Min(w, loud.Length) <= loud.Length; st++)
        {
            var seg = loud.Skip(st).Take(w).ToArray();
            var top = seg.OrderByDescending(v => v).Take(Math.Max(1, seg.Length / 4)).Average();
            var peaks = seg.Count(v => v >= p95);
            var score = Math.Max(0, top - median) / 6 + peaks * 0.4;
            var why = new List<string>();
            if (peaks > 0) why.Add($"{peaks} loud peaks");
            var mk = marks.Where(k => k.Seconds >= st && k.Seconds < st + w).ToList();
            if (mk.Count > 0) { score += 4 * mk.Count; why.Add("marker: " + string.Join(", ", mk.Select(k => k.Label))); }
            var sc = cuts.Count(c => c >= st && c < st + w);
            if (sc > 0) { score += Math.Min(sc, 6) * 0.3; why.Add($"{sc} scene changes"); }
            var hype = subs.Where(l => l.Start >= st && l.Start < st + w).Sum(l => HypeRe().Matches(l.Text).Count);
            if (hype > 0) { score += Math.Min(hype, 8) * 0.8; why.Add($"{hype} excited words"); }
            candidates.Add((st, score, string.Join("; ", why)));
        }
        var picked = new List<(int Start, double Score, string Why)>();
        foreach (var c in candidates.OrderByDescending(c => c.Score))
        {
            if (picked.Count >= Math.Clamp(count, 1, 30)) break;
            if (picked.Any(p => Math.Abs(p.Start - c.Start) < w)) continue;
            picked.Add(c);
        }
        var sb = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFileName(input)} ({TimeCode.Format(m.Duration)}), median loudness {median:0.0} dB, peaks ≥ {p95:0.0} dB, {marks.Count} markers{(subs.Count > 0 ? ", transcript used" : ", no transcript (run clip_transcribe for speech-based scoring)")}\n"));
        var rank = 1;
        foreach (var p in picked)
        {
            var end = Math.Min(p.Start + w, m.Duration);
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"\n#{rank++}  {TimeCode.Format(p.Start)} – {TimeCode.Format(end)}  score {p.Score:0.0}  ({(p.Why.Length > 0 ? p.Why : "loud")})"));
            var said = string.Join(' ', subs.Where(l => l.Start >= p.Start && l.Start < end).Select(l => l.Text));
            if (said.Length > 0) sb.AppendLine("   said: " + (said.Length > 300 ? said[..300] + "…" : said));
        }
        return sb.ToString().TrimEnd();
    }
}
