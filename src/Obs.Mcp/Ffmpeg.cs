using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace Obs.Mcp;

public sealed record MediaInfo(double Duration, int Width, int Height, double Fps, int AudioTracks, JsonElement Raw)
{
    public bool HasVideo => Width > 0;
    public bool HasAudio => AudioTracks > 0;
}

/// <summary>Runs ffmpeg/ffprobe (argument lists, never a shell) with progress, cancellation and readable errors.</summary>
public sealed class Ffmpeg(ObsSettings settings)
{
    private Task<string>? _h264;

    public string FfmpegPath => settings.Ffmpeg;

    public async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct)
    {
        RequireFile(path);
        var (code, stdout, stderr) = await RunProcessAsync(settings.Ffprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], null, null, null, ct);
        if (code != 0) throw new McpException($"ffprobe failed for {path}: {Tail(stderr, 5)}");
        var root = JsonDocument.Parse(stdout).RootElement.Clone();
        double duration = 0; int w = 0, h = 0, audio = 0; double fps = 0;
        if (root.TryGetProperty("format", out var f) && f.TryGetProperty("duration", out var d))
            duration = double.Parse(d.GetString()!, CultureInfo.InvariantCulture);
        foreach (var s in root.GetProperty("streams").EnumerateArray())
        {
            var type = s.GetProperty("codec_type").GetString();
            if (type == "audio") audio++;
            else if (type == "video" && w == 0 && !(s.TryGetProperty("disposition", out var disp) && disp.GetProperty("attached_pic").GetInt32() == 1))
            {
                w = s.GetProperty("width").GetInt32();
                h = s.GetProperty("height").GetInt32();
                fps = ParseRate(s.TryGetProperty("avg_frame_rate", out var r) ? r.GetString() : null);
                if (fps <= 0) fps = ParseRate(s.TryGetProperty("r_frame_rate", out var rr) ? rr.GetString() : null);
            }
        }
        return new MediaInfo(duration, w, h, fps <= 0 ? 60 : fps, audio, root);
    }

    /// <summary>Run ffmpeg; reports progress over <paramref name="total"/> seconds. Returns stderr (for analysis filters).</summary>
    public async Task<string> RunAsync(IEnumerable<string> args, double? total, IProgress<ModelContextProtocol.ProgressNotificationValue>? progress,
        CancellationToken ct, string? workDir = null)
    {
        var all = new List<string> { "-hide_banner", "-nostdin", "-y", "-progress", "pipe:1", "-nostats" };
        all.AddRange(args);
        void OnLine(string line)
        {
            if (progress is null || total is not > 0 || !line.StartsWith("out_time_us=", StringComparison.Ordinal)) return;
            if (!long.TryParse(line.AsSpan(12), out var us)) return;
            var done = Math.Clamp(us / 1_000_000.0, 0, total.Value);
            progress.Report(new() { Progress = (float)done, Total = (float)total.Value, Message = $"{TimeCode.Format(done)} / {TimeCode.Format(total.Value)}" });
        }
        var (code, _, stderr) = await RunProcessAsync(settings.Ffmpeg, all, workDir, OnLine, null, ct);
        if (code != 0) throw new McpException($"ffmpeg failed (exit {code}):\n{Tail(stderr, 12)}");
        return stderr;
    }

    /// <summary>Best H.264 encoder: NVENC when the GPU/driver can use it, else libx264. Probed once.</summary>
    public Task<string> H264EncoderAsync(CancellationToken ct) => _h264 ??= ProbeEncoderAsync("h264_nvenc", "libx264", ct);

    private async Task<string> ProbeEncoderAsync(string hw, string sw, CancellationToken ct)
    {
        var (code, _, _) = await RunProcessAsync(settings.Ffmpeg,
            ["-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=black:s=256x256:d=0.1", "-frames:v", "1", "-c:v", hw, "-f", "null", "-"],
            null, null, null, ct);
        return code == 0 ? hw : sw;
    }

    /// <summary>High-quality video encode args for the given codec family (h264 | hevc | av1).</summary>
    public async Task<List<string>> VideoArgsAsync(CancellationToken ct, string codec = "h264", int quality = 19)
    {
        var nvenc = await H264EncoderAsync(ct) == "h264_nvenc";
        var enc = (codec, nvenc) switch
        {
            ("hevc", true) => "hevc_nvenc",
            ("hevc", false) => "libx265",
            ("av1", true) => "av1_nvenc",
            ("av1", false) => "libsvtav1",
            (_, true) => "h264_nvenc",
            _ => "libx264",
        };
        var a = new List<string> { "-c:v", enc };
        if (enc.EndsWith("_nvenc", StringComparison.Ordinal))
            a.AddRange(["-preset", "p6", "-tune", "hq", "-rc", "vbr", "-cq", quality.ToString(CultureInfo.InvariantCulture), "-b:v", "0", "-spatial-aq", "1"]);
        else if (enc == "libsvtav1")
            a.AddRange(["-preset", "6", "-crf", (quality + 10).ToString(CultureInfo.InvariantCulture)]);
        else
            a.AddRange(["-preset", "medium", "-crf", (quality - 1).ToString(CultureInfo.InvariantCulture)]);
        a.AddRange(["-pix_fmt", "yuv420p"]);
        return a;
    }

    public static readonly string[] AudioArgs = ["-c:a", "aac", "-b:a", "192k", "-ar", "48000"];

    private static async Task<(int Code, string Stdout, string Stderr)> RunProcessAsync(string exe, IEnumerable<string> args, string? workDir,
        Action<string>? onStdoutLine, string? stdin, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workDir is not null) psi.WorkingDirectory = workDir;
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is null) return; onStdoutLine?.Invoke(e.Data); if (onStdoutLine is null) stdout.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
        try { p.Start(); }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new McpException($"Cannot start {exe}: {e.Message}. Install ffmpeg (winget install Gyan.FFmpeg) or set FFMPEG_PATH/FFPROBE_PATH.");
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (stdin is not null) { await p.StandardInput.WriteAsync(stdin); p.StandardInput.Close(); }
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        p.WaitForExit();
        lock (stderr) return (p.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static double ParseRate(string? r)
    {
        if (string.IsNullOrEmpty(r)) return 0;
        var parts = r.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var n) && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var dd) && dd > 0)
            return n / dd;
        return double.TryParse(r, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    public static string Tail(string text, int lines)
        => string.Join('\n', text.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(lines)).Trim();

    public static string RequireFile(string path)
    {
        if (!File.Exists(path)) throw new McpException($"File not found: {path}");
        return path;
    }
}

public static class TimeCode
{
    /// <summary>Parse "90", "90.5", "1:30", "01:02:03.25" into seconds.</summary>
    public static double Parse(string value)
    {
        var v = value.Trim();
        double total = 0;
        foreach (var part in v.Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0)
                throw new McpException($"Invalid time \"{value}\": use seconds (95.5) or [hh:]mm:ss[.ms].");
            total = total * 60 + n;
        }
        return total;
    }

    public static double? ParseOpt(string? value) => string.IsNullOrWhiteSpace(value) ? null : Parse(value);

    public static string Format(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss\.ff", CultureInfo.InvariantCulture);
    }

    /// <summary>YouTube chapter style: m:ss or h:mm:ss.</summary>
    public static string Chapter(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    public static string Srt(double seconds)
        => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);

    public static string Arg(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// Scratch folder used as ffmpeg's working directory. Filter files (fonts, text, subtitles, filter graphs) are copied in
/// and referenced by short relative names, which avoids ffmpeg's filter-path escaping for paths with spaces/colons.
/// </summary>
public sealed class WorkDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "obs-mcp", Guid.NewGuid().ToString("N")[..12]);

    public WorkDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string WriteText(string name, string content)
    {
        System.IO.File.WriteAllText(File(name), content, new UTF8Encoding(false));
        return name;
    }

    public string CopyIn(string source, string name)
    {
        System.IO.File.Copy(source, File(name), true);
        return name;
    }

    /// <summary>Copy a TTF into the work dir (default Arial Bold) and return its relative name.</summary>
    public string Font(string? fontFile = null)
    {
        var src = fontFile ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arialbd.ttf");
        Ffmpeg.RequireFile(src);
        return CopyIn(src, "font" + System.IO.Path.GetExtension(src));
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { }
    }
}

public static class OutPath
{
    /// <summary>Explicit output, or "&lt;input name&gt;.&lt;suffix&gt;&lt;ext&gt;" next to the input; never overwrites an input or picks an existing file.</summary>
    public static string For(string input, string? output, string suffix, string? ext = null)
    {
        if (!string.IsNullOrWhiteSpace(output))
        {
            var full = System.IO.Path.GetFullPath(output);
            if (string.Equals(full, System.IO.Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase))
                throw new McpException("Output must differ from the input file.");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            return full;
        }
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(input))!;
        var name = System.IO.Path.GetFileNameWithoutExtension(input);
        ext ??= ".mp4";
        var candidate = System.IO.Path.Combine(dir, $"{name}.{suffix}{ext}");
        for (var i = 2; System.IO.File.Exists(candidate); i++)
            candidate = System.IO.Path.Combine(dir, $"{name}.{suffix}-{i}{ext}");
        return candidate;
    }
}
