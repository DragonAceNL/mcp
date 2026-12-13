using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Obs.Mcp;

/// <summary>Video editing for YouTube with ffmpeg. Outputs go next to the input as "&lt;name&gt;.&lt;step&gt;.mp4" unless output is given.</summary>
[McpServerToolType]
public sealed class ClipTools(Ffmpeg ff, ObsClient obs, ObsSettings settings)
{
    private static readonly string[] VideoExt = [".mp4", ".mkv", ".mov", ".flv", ".webm", ".ts", ".m4v"];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [McpServerTool(Name = "clip_recordings")]
    [Description("List the newest recordings/replays (OBS record folder by default) with length, size, resolution and marker count.")]
    public async Task<string> Recordings(
        [Description("Folder to list (default: OBS record folder).")] string? folder = null,
        [Description("How many (default 15).")] int count = 15,
        CancellationToken ct = default)
    {
        folder ??= await RecordFolderAsync(ct);
        if (!Directory.Exists(folder)) throw new McpException($"Folder not found: {folder}");
        var files = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => VideoExt.Contains(f.Extension.ToLowerInvariant()))
            .OrderByDescending(f => f.LastWriteTimeUtc).Take(Math.Clamp(count, 1, 200)).ToList();
        if (files.Count == 0) return $"No videos in {folder}.";
        var sb = new StringBuilder($"{folder}\n");
        foreach (var f in files)
        {
            string info;
            try
            {
                var m = await ff.ProbeAsync(f.FullName, ct);
                info = $"{TimeCode.Format(m.Duration),10}  {m.Width}x{m.Height}@{m.Fps:0.#}  {m.AudioTracks} audio";
            }
            catch (McpException) { info = "(still recording or unreadable)"; }
            var marks = MarkerStore.Read(f.FullName).Count;
            sb.AppendLine(string.Create(Inv, $"{f.LastWriteTime:yyyy-MM-dd HH:mm}  {info}  {f.Length / 1048576.0,8:0.0} MB{(marks > 0 ? $"  {marks} markers" : "")}  {f.FullName}"));
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "clip_probe")]
    [Description("Details of a video/audio file: length, container, video codec/size/fps/bitrate, every audio track (OBS can record up to 6), markers.")]
    public async Task<string> Probe(string path, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(path, ct);
        var sb = new StringBuilder();
        var fmt = m.Raw.GetProperty("format");
        sb.AppendLine(string.Create(Inv, $"{path}\nLength {TimeCode.Format(m.Duration)}  ({Str(fmt, "format_long_name")}, {new FileInfo(path).Length / 1048576.0:0.0} MB, {Num(fmt, "bit_rate") / 1000:0} kb/s)"));
        int a = 0;
        foreach (var s in m.Raw.GetProperty("streams").EnumerateArray())
        {
            var type = Str(s, "codec_type");
            var title = s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("title", out var t) ? $" \"{t.GetString()}\"" : "";
            if (type == "video")
                sb.AppendLine(string.Create(Inv, $"Video: {Str(s, "codec_name")} {Str(s, "profile")} {s.GetProperty("width")}x{s.GetProperty("height")} {Str(s, "pix_fmt")} {Str(s, "avg_frame_rate")} fps"));
            else if (type == "audio")
                sb.AppendLine($"Audio track {a++}: {Str(s, "codec_name")} {Str(s, "sample_rate")} Hz {Str(s, "channel_layout")}{title}");
        }
        var marks = MarkerStore.Read(path);
        if (marks.Count > 0) sb.AppendLine("Markers: " + string.Join(", ", marks.Select(k => $"{TimeCode.Format(k.Seconds)} {k.Label}")));
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "clip_markers")]
    [Description("Markers set with obs_mark for a recording, plus ready-to-paste YouTube chapter lines (first chapter must be 0:00).")]
    public string Markers(string path)
    {
        var marks = MarkerStore.Read(path);
        if (marks.Count == 0) return $"No markers for {path} (expected {MarkerStore.SidecarFor(path)}).";
        var lines = marks.Select((m, i) => $"{i + 1}. {TimeCode.Format(m.Seconds)}  {m.Label}  (set {m.Utc.ToLocalTime():HH:mm:ss})");
        var chapters = (marks[0].Seconds > 0 ? ["0:00 Intro"] : Array.Empty<string>()).Concat(marks.Select(m => $"{TimeCode.Chapter(m.Seconds)} {m.Label}"));
        return string.Join('\n', lines) + "\n\nYouTube chapters:\n" + string.Join('\n', chapters);
    }

    [McpServerTool(Name = "clip_frames")]
    [Description("Look at a video: returns one contact-sheet image of evenly spaced frames (or the given times) with timestamps, so Copilot can see what happens and pick cut points.")]
    public async Task<IEnumerable<ContentBlock>> Frames(
        string path,
        [Description("Number of frames (default 12, max 30).")] int count = 12,
        [Description("Start of the range (seconds or mm:ss).")] string? start = null,
        [Description("End of the range.")] string? end = null,
        [Description("Exact times instead, comma-separated: \"0:05, 1:30, 2:10.5\".")] string? times = null,
        [Description("Width of each frame in px (default 480).")] int width = 480,
        CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(path, ct);
        List<double> at;
        if (!string.IsNullOrWhiteSpace(times))
            at = times.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(TimeCode.Parse).Take(30).ToList();
        else
        {
            var s = TimeCode.ParseOpt(start) ?? 0;
            var e = Math.Min(TimeCode.ParseOpt(end) ?? m.Duration, m.Duration);
            var n = Math.Clamp(count, 1, 30);
            at = Enumerable.Range(0, n).Select(i => s + (e - s) * (i + 0.5) / n).ToList();
        }
        using var wd = new WorkDir();
        var font = wd.Font();
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(at.Select(async (t, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var label = wd.WriteText($"t{i:00}.txt", TimeCode.Format(t));
                await ff.RunAsync(["-ss", TimeCode.Arg(t), "-i", path, "-frames:v", "1",
                    "-vf", $"scale={width}:-2,drawtext=fontfile={font}:textfile={label}:expansion=none:fontsize={Math.Max(14, width / 18)}:fontcolor=white:box=1:boxcolor=black@0.6:boxborderw=6:x=8:y=8",
                    "-q:v", "3", $"f{i:00}.jpg"], null, null, ct, wd.Path);
            }
            finally { gate.Release(); }
        }));
        var cols = at.Count <= 4 ? at.Count : at.Count <= 9 ? 3 : 4;
        var rows = (at.Count + cols - 1) / cols;
        await ff.RunAsync(["-start_number", "0", "-i", "f%02d.jpg", "-vf", $"tile={cols}x{rows}:padding=4:color=black", "-frames:v", "1", "-q:v", "3", "sheet.jpg"], null, null, ct, wd.Path);
        var bytes = await File.ReadAllBytesAsync(wd.File("sheet.jpg"), ct);
        return [new TextContentBlock { Text = $"{Path.GetFileName(path)}: {at.Count} frames at {string.Join(", ", at.Select(TimeCode.Format))} (left→right, top→bottom)" },
            ImageContentBlock.FromBytes(bytes, "image/jpeg")];
    }

    [McpServerTool(Name = "clip_trim")]
    [Description("Cut one part out of a video (keeps all audio tracks). Frame-accurate re-encode by default (NVENC); fast=true copies streams instantly but cuts on keyframes (may start a few frames early).")]
    public async Task<string> Trim(
        string input,
        [Description("Start (seconds or [hh:]mm:ss[.ms]).")] string start,
        [Description("End; omit for end of file.")] string? end = null,
        string? output = null,
        bool fast = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        var (s, e) = Range(start, end, m);
        var outFile = OutPath.For(input, output, "trim", fast ? Path.GetExtension(input) : ".mp4");
        var args = new List<string>(Seek(s, e)) { "-i", input, "-map", "0:v:0?", "-map", "0:a?" };
        if (fast) args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
        else { args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(Ffmpeg.AudioArgs); }
        return await Finish(args, outFile, e - s, progress, ct);
    }

    [McpServerTool(Name = "clip_assemble")]
    [Description("Edit: put several parts (of one or more videos) after each other into one video, optionally with crossfades. Different sizes/fps are fitted to the first part. Use it to cut out boring bits (list the parts to keep) or to join clips.")]
    public async Task<string> Assemble(
        [Description("Parts in order: [{\"path\":\"C:\\\\rec.mkv\",\"start\":\"1:10\",\"end\":\"1:45\"}, …]. path defaults to 'input'; start/end optional.")] JsonElement segments,
        [Description("Default file for parts without a path.")] string? input = null,
        string? output = null,
        [Description("Crossfade seconds between parts (0 = hard cut).")] double crossfade = 0,
        [Description("xfade transition: fade, fadeblack, wipeleft, slideleft, circleopen, dissolve, … (default fade).")] string transition = "fade",
        [Description("Audio track to use (0 = OBS track 1).")] int audio_track = 0,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        if (segments.ValueKind != JsonValueKind.Array || segments.GetArrayLength() == 0) throw new McpException("segments must be a non-empty array.");
        var parts = new List<(string Path, double S, double E, MediaInfo M)>();
        var probes = new Dictionary<string, MediaInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var seg in segments.EnumerateArray())
        {
            var p = seg.TryGetProperty("path", out var pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString()! : input ?? throw new McpException("A part has no path and no input was given.");
            if (!probes.TryGetValue(p, out var m)) probes[p] = m = await ff.ProbeAsync(p, ct);
            var (s, e) = Range(seg.TryGetProperty("start", out var st) ? st.ToString() : null, seg.TryGetProperty("end", out var en) ? en.ToString() : null, m);
            if (crossfade > 0 && e - s <= crossfade) throw new McpException($"Part {TimeCode.Format(s)}–{TimeCode.Format(e)} is shorter than the crossfade.");
            parts.Add((p, s, e, m));
        }
        var first = parts[0].M;
        int w = first.Width, h = first.Height; var fps = first.Fps.ToString("0.###", Inv);
        var args = new List<string>();
        var g = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            var (p, s, e, m) = parts[i];
            args.AddRange(Seek(s, e)); args.AddRange(["-i", p]);
            g.Append(Inv, $"[{i}:v:0]scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={fps},format=yuv420p[v{i}];");
            g.Append(m.HasAudio
                ? $"[{i}:a:{Math.Min(audio_track, m.AudioTracks - 1)}]aformat=sample_rates=48000:channel_layouts=stereo[a{i}];"
                : string.Create(Inv, $"anullsrc=r=48000:cl=stereo,atrim=duration={e - s:0.###}[a{i}];"));
        }
        double total;
        if (crossfade <= 0 || parts.Count == 1)
        {
            g.Append(string.Concat(Enumerable.Range(0, parts.Count).Select(i => $"[v{i}][a{i}]"))).Append(Inv, $"concat=n={parts.Count}:v=1:a=1[v][a]");
            total = parts.Sum(x => x.E - x.S);
        }
        else
        {
            double offset = 0; string pv = "v0", pa = "a0";
            for (var i = 1; i < parts.Count; i++)
            {
                offset += parts[i - 1].E - parts[i - 1].S - crossfade;
                var nv = i == parts.Count - 1 ? "v" : $"x{i}"; var na = i == parts.Count - 1 ? "a" : $"y{i}";
                g.Append(Inv, $"[{pv}][v{i}]xfade=transition={transition}:duration={crossfade:0.###}:offset={offset:0.###}[{nv}];[{pa}][a{i}]acrossfade=d={crossfade:0.###}[{na}];");
                pv = nv; pa = na;
            }
            total = parts.Sum(x => x.E - x.S) - crossfade * (parts.Count - 1);
        }
        using var wd = new WorkDir();
        args.AddRange(["-/filter_complex", wd.WriteText("graph.txt", g.ToString().TrimEnd(';')), "-map", "[v]", "-map", "[a]"]);
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(Ffmpeg.AudioArgs);
        return await Finish(args, OutPath.For(input ?? parts[0].Path, output, "edit"), total, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_remove_silence")]
    [Description("Jump-cut: remove the quiet parts (dead air) from a video, keeping a little padding around speech/action. Use clip_silences first to preview what would be cut.")]
    public async Task<string> RemoveSilence(
        string input,
        [Description("Quieter than this counts as silence (dB, default -35).")] double threshold_db = -35,
        [Description("Only cut silences at least this long (s, default 0.8).")] double min_silence = 0.8,
        [Description("Seconds of silence kept on each side of a cut (default 0.2).")] double padding = 0.2,
        [Description("Audio track to listen to (0 = OBS track 1; pick your mic track for talking videos).")] int audio_track = 0,
        string? output = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        if (!m.HasAudio) throw new McpException("The video has no audio to detect silence in.");
        var silences = await Analysis.SilencesAsync(ff, input, Math.Min(audio_track, m.AudioTracks - 1), threshold_db, min_silence, ct);
        var keep = Analysis.KeepRanges(silences, m.Duration, padding);
        var kept = keep.Sum(k => k.End - k.Start);
        if (keep.Count == 0) throw new McpException("Everything is silent at this threshold; try a lower threshold_db.");
        if (m.Duration - kept < 0.5) return $"Nothing to cut: no silences ≥ {min_silence}s below {threshold_db} dB.";
        var expr = string.Join('+', keep.Select(k => string.Create(Inv, $"between(t,{k.Start:0.###},{k.End:0.###})")));
        using var wd = new WorkDir();
        var graph = $"[0:v:0]select='{expr}',setpts=N/FRAME_RATE/TB[v];[0:a:{Math.Min(audio_track, m.AudioTracks - 1)}]aselect='{expr}',asetpts=N/SR/TB[a]";
        var args = new List<string> { "-i", input, "-/filter_complex", wd.WriteText("graph.txt", graph), "-map", "[v]", "-map", "[a]" };
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(Ffmpeg.AudioArgs);
        var result = await Finish(args, OutPath.For(input, output, "jumpcut"), kept, progress, ct, wd);
        return $"{result}\nRemoved {silences.Count} silences, {TimeCode.Format(m.Duration - kept)} shorter ({TimeCode.Format(m.Duration)} → {TimeCode.Format(kept)}).";
    }

    [McpServerTool(Name = "clip_short")]
    [Description("Make a vertical 1080x1920 YouTube Short (max 3 min). Modes: blur (whole frame over a blurred fill — safest), crop (fill, crop to 9:16 around 'focus'), fit (black bars), facecam (webcam area on top, gameplay below). Optional title text and burned-in subtitles.")]
    public async Task<string> Short(
        string input,
        string? start = null,
        string? end = null,
        [Description("blur | crop | fit | facecam")] string mode = "blur",
        [Description("Horizontal focus for crop/facecam gameplay: 0 = left, 0.5 = center, 1 = right.")] double focus = 0.5,
        [Description("facecam mode: webcam rectangle in the source as \"x,y,width,height\" (px).")] string? facecam = null,
        [Description("Title text shown at the top.")] string? title = null,
        [Description("SRT file to burn in as captions (e.g. from clip_transcribe with max_chars=30).")] string? subtitles = null,
        [Description("Audio track (0 = OBS track 1).")] int audio_track = 0,
        string? output = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        var (s, e) = Range(start, end, m);
        var f = Math.Clamp(focus, 0, 1).ToString("0.###", Inv);
        var g = mode.ToLowerInvariant() switch
        {
            "crop" => $"[0:v:0]crop=w=ih*9/16:h=ih:x=(iw-ih*9/16)*{f}:y=0,scale=1080:1920,setsar=1[v0]",
            "fit" => "[0:v:0]scale=1080:1920:force_original_aspect_ratio=decrease,pad=1080:1920:(ow-iw)/2:(oh-ih)/2:black,setsar=1[v0]",
            "blur" => "[0:v:0]split[a][b];[a]scale=270:480:force_original_aspect_ratio=increase,crop=270:480,gblur=sigma=10,eq=brightness=-0.1,scale=1080:1920[bg];[b]scale=1080:-2[fg];[bg][fg]overlay=(W-w)/2:(H-h)/2,setsar=1[v0]",
            "facecam" => FacecamGraph(facecam, f),
            _ => throw new McpException("mode must be blur, crop, fit or facecam."),
        };
        using var wd = new WorkDir();
        var last = "v0";
        if (subtitles is not null)
        {
            wd.CopyIn(Ffmpeg.RequireFile(subtitles), "subs.srt");
            g += $";[{last}]subtitles=subs.srt:force_style='{SubStyle("short", null)}'[v1]"; last = "v1";
        }
        if (!string.IsNullOrWhiteSpace(title))
        {
            var font = wd.Font();
            var tf = wd.WriteText("title.txt", Wrap(title, 22));
            g += $";[{last}]drawtext=fontfile={font}:textfile={tf}:expansion=none:fontsize=76:fontcolor=white:borderw=6:bordercolor=black:line_spacing=10:text_align=C:x=(w-text_w)/2:y=170[v2]"; last = "v2";
        }
        var args = new List<string>(Seek(s, e)) { "-i", input, "-/filter_complex", wd.WriteText("graph.txt", g), "-map", $"[{last}]" };
        if (m.HasAudio) args.AddRange(["-map", $"0:a:{Math.Min(audio_track, m.AudioTracks - 1)}"]);
        args.AddRange(await ff.VideoArgsAsync(ct, quality: 20)); args.AddRange(Ffmpeg.AudioArgs);
        var res = await Finish(args, OutPath.For(input, output, "short"), e - s, progress, ct, wd);
        return e - s > 180 ? res + "\nWarning: longer than 3 minutes, YouTube will treat it as a normal video, not a Short." : res;
    }

    [McpServerTool(Name = "clip_audio")]
    [Description("Fix the sound: pick or mix OBS audio tracks, change volume, reduce background noise, add background music (auto-ducked under your voice), normalise loudness to YouTube's -14 LUFS, or remove audio. Video is copied untouched.")]
    public async Task<string> Audio(
        string input,
        [Description("Tracks to mix, comma-separated (0 = OBS track 1). E.g. \"1,2\" for mic + game when track 1 is the full mix. Default \"0\".")] string tracks = "0",
        [Description("Volume change in dB (e.g. 3 or -4).")] double volume_db = 0,
        [Description("Reduce constant background noise (fans, hiss).")] bool denoise = false,
        [Description("Normalise loudness (YouTube standard).")] bool normalize = true,
        [Description("Target loudness, LUFS (default -14).")] double target_lufs = -14,
        [Description("Background music file (looped to fit).")] string? music = null,
        [Description("Music volume in dB (default -20).")] double music_volume_db = -20,
        [Description("Lower the music while there is sound on the main tracks.")] bool duck = true,
        [Description("Remove all audio.")] bool mute = false,
        string? output = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        var outFile = OutPath.For(input, output, "audio", ".mp4");
        if (mute) return await Finish(["-i", input, "-map", "0:v:0", "-c:v", "copy", "-an"], outFile, m.Duration, progress, ct);
        if (!m.HasAudio && music is null) throw new McpException("The video has no audio tracks.");

        var args = new List<string> { "-i", input };
        var g = new StringBuilder();
        var voice = "voice";
        if (m.HasAudio)
        {
            var ids = tracks.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList();
            if (ids.Any(i => i < 0 || i >= m.AudioTracks)) throw new McpException($"The file has {m.AudioTracks} audio tracks (0–{m.AudioTracks - 1}).");
            g.Append(string.Concat(ids.Select(i => $"[0:a:{i}]")));
            g.Append(ids.Count > 1 ? $"amix=inputs={ids.Count}:normalize=0," : "anull,");
            g.Append(Inv, $"volume={volume_db:0.##}dB");
            if (denoise) g.Append(",afftdn=nf=-25");
            g.Append("[voice];");
        }
        else g.Append(Inv, $"anullsrc=r=48000:cl=stereo,atrim=duration={m.Duration:0.###}[voice];");
        if (music is not null)
        {
            args.AddRange(["-stream_loop", "-1", "-i", Ffmpeg.RequireFile(music)]);
            g.Append(Inv, $"[1:a:0]volume={music_volume_db:0.##}dB,aformat=sample_rates=48000:channel_layouts=stereo[mus];");
            if (duck && m.HasAudio)
                g.Append("[voice]asplit[v1][v2];[mus][v2]sidechaincompress=threshold=0.03:ratio=6:attack=50:release=600[duck];[v1][duck]amix=inputs=2:duration=first:normalize=0[mixed];");
            else
                g.Append("[voice][mus]amix=inputs=2:duration=first:normalize=0[mixed];");
            voice = "mixed";
        }
        g.Append(normalize ? string.Create(Inv, $"[{voice}]loudnorm=I={target_lufs:0.#}:TP=-1.5:LRA=11,aresample=48000[a]") : $"[{voice}]anull[a]");
        using var wd = new WorkDir();
        args.AddRange(["-/filter_complex", wd.WriteText("graph.txt", g.ToString()), "-map", "0:v:0?", "-map", "[a]", "-c:v", "copy", "-shortest"]);
        args.AddRange(Ffmpeg.AudioArgs);
        return await Finish(args, outFile, m.Duration, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_speed")]
    [Description("Speed up or slow down a video (and its audio, pitch preserved). 2 = twice as fast, 0.5 = slow motion.")]
    public async Task<string> Speed(string input, double factor, string? start = null, string? end = null, string? output = null,
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        if (factor is < 0.1 or > 16) throw new McpException("factor must be between 0.1 and 16.");
        var m = await ff.ProbeAsync(input, ct);
        var (s, e) = Range(start, end, m);
        var vf = string.Create(Inv, $"[0:v:0]setpts=PTS/{factor:0.####}[v]");
        var args = new List<string>(Seek(s, e)) { "-i", input };
        using var wd = new WorkDir();
        if (m.HasAudio) vf += $";[0:a:0]{Analysis.AtempoChain(factor)}[a]";
        args.AddRange(["-/filter_complex", wd.WriteText("graph.txt", vf), "-map", "[v]"]);
        if (m.HasAudio) args.AddRange(["-map", "[a]"]);
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(Ffmpeg.AudioArgs);
        return await Finish(args, OutPath.For(input, output, "speed"), (e - s) / factor, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_fade")]
    [Description("Fade in at the start and/or out at the end (picture and sound).")]
    public async Task<string> Fade(string input,
        [Description("Fade-in seconds (0 = none).")] double fade_in = 0.5,
        [Description("Fade-out seconds (0 = none).")] double fade_out = 1,
        [Description("black or white.")] string color = "black",
        string? output = null, IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        var v = new List<string>(); var a = new List<string>();
        if (fade_in > 0) { v.Add(string.Create(Inv, $"fade=t=in:st=0:d={fade_in:0.###}:color={color}")); a.Add(string.Create(Inv, $"afade=t=in:st=0:d={fade_in:0.###}")); }
        if (fade_out > 0)
        {
            var st = Math.Max(0, m.Duration - fade_out);
            v.Add(string.Create(Inv, $"fade=t=out:st={st:0.###}:d={fade_out:0.###}:color={color}")); a.Add(string.Create(Inv, $"afade=t=out:st={st:0.###}:d={fade_out:0.###}"));
        }
        if (v.Count == 0) throw new McpException("Nothing to do: fade_in and fade_out are 0.");
        var args = new List<string> { "-i", input, "-map", "0:v:0", "-vf", string.Join(',', v) };
        if (m.HasAudio) args.AddRange(["-map", "0:a:0", "-af", string.Join(',', a)]);
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(Ffmpeg.AudioArgs);
        return await Finish(args, OutPath.For(input, output, "fade"), m.Duration, progress, ct);
    }

    [McpServerTool(Name = "clip_text")]
    [Description("Put text on the video (title, caption, 'subscribe!', callout), optionally only between start and end.")]
    public async Task<string> Text(string input, string text,
        [Description("Show from (seconds/mm:ss); omit = from the start.")] string? start = null,
        [Description("Show until; omit = to the end.")] string? end = null,
        [Description("top | center | bottom | top-left | top-right | bottom-left | bottom-right")] string position = "bottom",
        [Description("Font size in px at the video's resolution (default: 5% of height).")] int? size = null,
        [Description("Colour name or #RRGGBB.")] string color = "white",
        [Description("Dark box behind the text.")] bool box = true,
        [Description("Path to a .ttf/.otf font (default Arial Bold).")] string? font = null,
        string? output = null, IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        using var wd = new WorkDir();
        var fs = size ?? Math.Max(18, m.Height / 20);
        var draw = $"drawtext=fontfile={wd.Font(font)}:textfile={wd.WriteText("text.txt", text)}:expansion=none:fontsize={fs}:fontcolor={color.Replace("#", "0x")}"
            + (box ? $":box=1:boxcolor=black@0.55:boxborderw={fs / 3}" : $":borderw={Math.Max(2, fs / 16)}:bordercolor=black")
            + ":" + Place(position, "text_w", "text_h", "w", "h") + Enable(start, end);
        var args = new List<string> { "-i", input, "-map", "0:v:0", "-map", "0:a?", "-vf", draw };
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(["-c:a", "copy"]);
        return await Finish(args, OutPath.For(input, output, "text"), m.Duration, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_overlay")]
    [Description("Overlay an image or video (logo, watermark, webcam clip, meme) on the video.")]
    public async Task<string> Overlay(string input,
        [Description("Image (png with transparency works) or video file.")] string overlay,
        [Description("top-left | top-right | bottom-left | bottom-right | center | top | bottom")] string position = "top-right",
        [Description("Overlay width as % of the video width (default 15).")] double width_pct = 15,
        [Description("0–1 (default 1).")] double opacity = 1,
        string? start = null, string? end = null, string? output = null,
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        var px = Math.Max(2, (int)(m.Width * Math.Clamp(width_pct, 1, 100) / 100) / 2 * 2);
        using var wd = new WorkDir();
        var g = string.Create(Inv, $"[1:v]scale={px}:-2,format=rgba,colorchannelmixer=aa={Math.Clamp(opacity, 0, 1):0.##}[ov];[0:v:0][ov]overlay={Place(position, "w", "h", "W", "H")}:eof_action=repeat{Enable(start, end)}[v]");
        var args = new List<string> { "-i", input, "-i", Ffmpeg.RequireFile(overlay), "-/filter_complex", wd.WriteText("graph.txt", g), "-map", "[v]", "-map", "0:a?" };
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(["-c:a", "copy"]);
        return await Finish(args, OutPath.For(input, output, "overlay"), m.Duration, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_subtitles")]
    [Description("Burn subtitles (SRT, e.g. from clip_transcribe) into the picture. For YouTube uploads you can also upload the .srt as captions instead.")]
    public async Task<string> Subtitles(string input,
        [Description("SRT file (default: <video name>.srt next to the video).")] string? srt = null,
        [Description("default | short (big, centred lower third for vertical video) | big")] string style = "default",
        [Description("Override font size (ASS units, ~18 default).")] int? font_size = null,
        string? output = null, IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        srt ??= Path.ChangeExtension(input, ".srt");
        using var wd = new WorkDir();
        wd.CopyIn(Ffmpeg.RequireFile(srt), "subs.srt");
        var args = new List<string> { "-i", input, "-map", "0:v:0", "-map", "0:a?", "-vf", $"subtitles=subs.srt:force_style='{SubStyle(style, font_size)}'" };
        args.AddRange(await ff.VideoArgsAsync(ct)); args.AddRange(["-c:a", "copy"]);
        return await Finish(args, OutPath.For(input, output, "subs"), m.Duration, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_thumbnail")]
    [Description("Make a 1280x720 YouTube thumbnail (JPG) from a frame, with optional big title text; punchier colours. Returns the image to review.")]
    public async Task<IEnumerable<ContentBlock>> Thumbnail(string input,
        [Description("Frame time (seconds or mm:ss).")] string time,
        [Description("Big title text (keep it to 2–5 words).")] string? title = null,
        [Description("top | center | bottom")] string position = "top",
        [Description("Title colour (name or #RRGGBB).")] string color = "white",
        [Description("Font file (default Arial Bold; Impact = C:\\Windows\\Fonts\\impact.ttf).")] string? font = null,
        string? output = null, CancellationToken ct = default)
    {
        var t = TimeCode.Parse(time);
        var outFile = OutPath.For(input, output, "thumb", ".jpg");
        using var wd = new WorkDir();
        var vf = "scale=1280:720:force_original_aspect_ratio=increase,crop=1280:720,eq=contrast=1.08:saturation=1.3,unsharp=5:5:0.6";
        if (!string.IsNullOrWhiteSpace(title))
        {
            var y = position switch { "bottom" => "h-text_h-h*0.07", "center" => "(h-text_h)/2", _ => "h*0.07" };
            vf += $",drawtext=fontfile={wd.Font(font)}:textfile={wd.WriteText("title.txt", Wrap(title.ToUpperInvariant(), 18))}:expansion=none:fontsize=120:fontcolor={color.Replace("#", "0x")}:borderw=9:bordercolor=black:line_spacing=6:text_align=C:x=(w-text_w)/2:y={y}";
        }
        await ff.RunAsync(["-ss", TimeCode.Arg(t), "-i", input, "-frames:v", "1", "-vf", vf, "-q:v", "2", outFile], null, null, ct, wd.Path);
        var bytes = await File.ReadAllBytesAsync(outFile, ct);
        return [new TextContentBlock { Text = $"Saved {outFile} ({bytes.Length / 1024} KB; YouTube limit 2 MB)" }, ImageContentBlock.FromBytes(bytes, "image/jpeg")];
    }

    [McpServerTool(Name = "clip_export_youtube")]
    [Description("Final export for YouTube: H.264/HEVC/AV1 high quality (NVENC when available), fast-start MP4, AAC 384k, loudness normalised to -14 LUFS. Tip: height=1440 for 1080p footage makes YouTube use its better (VP9/AV1) encode.")]
    public async Task<string> ExportYouTube(string input, string? output = null,
        [Description("h264 | hevc | av1")] string codec = "h264",
        [Description("Output height (e.g. 1080, 1440, 2160); omit to keep.")] int? height = null,
        [Description("Normalise loudness to -14 LUFS.")] bool normalize_audio = true,
        [Description("Audio tracks to mix (default \"0\").")] string tracks = "0",
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        using var wd = new WorkDir();
        var g = new StringBuilder(height is { } h ? $"[0:v:0]scale=-2:{h}:flags=lanczos,setsar=1[v]" : "[0:v:0]setsar=1[v]");
        if (m.HasAudio)
        {
            var ids = tracks.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).Where(i => i < m.AudioTracks).DefaultIfEmpty(0).ToList();
            g.Append(';').Append(string.Concat(ids.Select(i => $"[0:a:{i}]"))).Append(ids.Count > 1 ? $"amix=inputs={ids.Count}:normalize=0" : "anull");
            g.Append(normalize_audio ? ",loudnorm=I=-14:TP=-1:LRA=11,aresample=48000[a]" : "[a]");
        }
        var args = new List<string> { "-i", input, "-/filter_complex", wd.WriteText("graph.txt", g.ToString()), "-map", "[v]" };
        if (m.HasAudio) args.AddRange(["-map", "[a]", "-c:a", "aac", "-b:a", "384k", "-ar", "48000"]);
        args.AddRange(await ff.VideoArgsAsync(ct, codec.ToLowerInvariant(), 18));
        args.AddRange(["-g", ((int)Math.Round(m.Fps / 2)).ToString(Inv), "-bf", "2"]); // YouTube: closed GOP of half the frame rate
        return await Finish(args, OutPath.For(input, output, "youtube"), m.Duration, progress, ct, wd);
    }

    [McpServerTool(Name = "clip_ffmpeg")]
    [Description("Run ffmpeg with your own arguments for anything the other tools don't cover (e.g. [\"-i\",\"in.mp4\",\"-vf\",\"hflip\",\"out.mp4\"]). No shell; -y is added. Returns the last log lines.")]
    public async Task<string> RawFfmpeg(
        [Description("Argument list, one item per argument.")] string[] args,
        [Description("Working directory (relative paths resolve here).")] string? cwd = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var log = await ff.RunAsync(args, null, null, ct, cwd);
        return $"ffmpeg done in {sw.Elapsed.TotalSeconds:0.0}s\n{Ffmpeg.Tail(log, 15)}";
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<string> Finish(List<string> args, string outFile, double total, IProgress<ProgressNotificationValue>? progress, CancellationToken ct, WorkDir? wd = null)
    {
        args.AddRange(["-movflags", "+faststart", outFile]);
        var sw = Stopwatch.StartNew();
        await ff.RunAsync(args, total, progress, ct, wd?.Path);
        var m = await ff.ProbeAsync(outFile, ct);
        return string.Create(Inv, $"Saved {outFile}\n{TimeCode.Format(m.Duration)}, {m.Width}x{m.Height}, {new FileInfo(outFile).Length / 1048576.0:0.0} MB (took {sw.Elapsed.TotalSeconds:0.0} s)");
    }

    private static (double S, double E) Range(string? start, string? end, MediaInfo m)
    {
        var s = TimeCode.ParseOpt(start) ?? 0;
        var e = Math.Min(TimeCode.ParseOpt(end) ?? m.Duration, m.Duration);
        if (e <= s) throw new McpException($"End ({TimeCode.Format(e)}) must be after start ({TimeCode.Format(s)}); the file is {TimeCode.Format(m.Duration)} long.");
        return (s, e);
    }

    private static IEnumerable<string> Seek(double s, double e)
        => s > 0 ? ["-ss", TimeCode.Arg(s), "-to", TimeCode.Arg(e)] : ["-to", TimeCode.Arg(e)];

    private static string Enable(string? start, string? end)
    {
        if (start is null && end is null) return "";
        var s = TimeCode.ParseOpt(start) ?? 0;
        var e = TimeCode.ParseOpt(end) ?? 1e9;
        return string.Create(Inv, $":enable='between(t,{s:0.###},{e:0.###})'");
    }

    private static string Place(string position, string ow, string oh, string W, string H)
    {
        var m = $"{W}*0.03";
        return position.ToLowerInvariant() switch
        {
            "top" => $"x=({W}-{ow})/2:y={H}*0.06",
            "center" => $"x=({W}-{ow})/2:y=({H}-{oh})/2",
            "top-left" => $"x={m}:y={m}",
            "top-right" => $"x={W}-{ow}-{m}:y={m}",
            "bottom-left" => $"x={m}:y={H}-{oh}-{m}",
            "bottom-right" => $"x={W}-{ow}-{m}:y={H}-{oh}-{m}",
            _ => $"x=({W}-{ow})/2:y={H}*0.92-{oh}",
        };
    }

    private static string FacecamGraph(string? facecam, string focus)
    {
        var r = facecam?.Split(',', StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
        if (r is not { Length: 4 }) throw new McpException("facecam mode needs facecam=\"x,y,width,height\" of the webcam in the source (use obs_sources / clip_frames to find it).");
        return $"[0:v:0]split[g][c];[c]crop={r[2]}:{r[3]}:{r[0]}:{r[1]},scale=1080:640:force_original_aspect_ratio=increase,crop=1080:640[cam];" +
               $"[g]scale=-2:1280,crop=1080:1280:(iw-1080)*{focus}:0[game];[cam][game]vstack,setsar=1[v0]";
    }

    private static string SubStyle(string style, int? size) => style.ToLowerInvariant() switch
    {
        "short" => $"FontName=Arial,FontSize={size ?? 13},Bold=1,PrimaryColour=&H00FFFFFF,OutlineColour=&H00000000,BorderStyle=1,Outline=3,Shadow=0,Alignment=2,MarginV=70",
        "big" => $"FontName=Arial,FontSize={size ?? 26},Bold=1,Outline=3,Shadow=1,Alignment=2,MarginV=20",
        _ => $"FontName=Arial,FontSize={size ?? 18},Outline=2,Shadow=1,Alignment=2,MarginV=18",
    };

    private static string Wrap(string text, int width)
    {
        var lines = new List<string>(); var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { lines.Add(line.ToString()); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) lines.Add(line.ToString());
        return string.Join('\n', lines);
    }

    private async Task<string> RecordFolderAsync(CancellationToken ct)
    {
        try { return (await obs.RequestAsync("GetRecordDirectory", null, ct)).GetProperty("recordDirectory").GetString()!; }
        catch (McpException) { return settings.ClipDir; }
    }

    private static string Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) ? v.ToString() : "";
    private static double Num(JsonElement e, string p) => e.TryGetProperty(p, out var v) && double.TryParse(v.ToString(), Inv, out var d) ? d : 0;
}
