using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace Obs.Mcp;

/// <summary>Local speech-to-text with whisper.cpp (Whisper.net): GPU through Vulkan when available, else CPU. The model is downloaded once.</summary>
public sealed class WhisperService(ObsSettings settings) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private WhisperFactory? _factory;

    public string ModelName => settings.WhisperModel;

    public async Task<WhisperFactory> FactoryAsync(IProgress<ProgressNotificationValue>? progress, CancellationToken ct)
    {
        if (_factory is not null) return _factory;
        await _lock.WaitAsync(ct);
        try
        {
            if (_factory is not null) return _factory;
            if (!Enum.TryParse<GgmlType>(settings.WhisperModel, true, out var type))
                throw new McpException($"WHISPER_MODEL '{settings.WhisperModel}' is unknown. Use one of: {string.Join(", ", Enum.GetNames<GgmlType>())}.");
            Directory.CreateDirectory(settings.WhisperModelDir);
            var file = Path.Combine(settings.WhisperModelDir, $"ggml-{type}.bin");
            if (!File.Exists(file))
            {
                var part = file + ".part";
                await using (var src = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, QuantizationType.NoQuantization, ct))
                await using (var dst = File.Create(part))
                {
                    var buffer = new byte[1 << 20];
                    long done = 0; int n;
                    while ((n = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                        done += n;
                        progress?.Report(new() { Progress = done / 1048576f, Message = $"Downloading Whisper model {type}: {done / 1048576} MB" });
                    }
                }
                File.Move(part, file, true);
            }
            _factory = WhisperFactory.FromPath(file);
            return _factory;
        }
        finally { _lock.Release(); }
    }

    public void Dispose() => _factory?.Dispose();
}

[McpServerToolType]
public sealed class TranscribeTools(Ffmpeg ff, WhisperService whisper)
{
    [McpServerTool(Name = "clip_transcribe")]
    [Description("Transcribe speech locally with Whisper (no upload): writes <video>.srt (subtitles; also used by clip_find_highlights) and <video>.transcript.txt, and returns the timestamped text so Copilot can find good moments, write titles/descriptions/chapters, or make captions. First run downloads the model (~1.6 GB for LargeV3Turbo).")]
    public async Task<string> Transcribe(string input,
        [Description("Language code (en, nl, de…) or \"auto\".")] string language = "auto",
        [Description("Translate the speech to English.")] bool translate = false,
        [Description("Audio track (0 = OBS track 1; use your mic-only track if you have one for cleaner results).")] int audio_track = 0,
        [Description("Only transcribe from here (seconds/mm:ss).")] string? start = null,
        [Description("…until here.")] string? end = null,
        [Description("Max characters per subtitle line (e.g. 30 for Shorts captions; 0 = whole sentences).")] int max_chars = 0,
        [Description("Words/names Whisper should know, e.g. \"Star Citizen, quantum drive, Aegis Gladius, Romulans\".")] string? prompt = null,
        [Description("SRT output path (default <video>.srt).")] string? output = null,
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        var m = await ff.ProbeAsync(input, ct);
        if (!m.HasAudio) throw new McpException("No audio track.");
        var s = TimeCode.ParseOpt(start) ?? 0;
        var e = Math.Min(TimeCode.ParseOpt(end) ?? m.Duration, m.Duration);
        var sw = Stopwatch.StartNew();
        var factory = await whisper.FactoryAsync(progress, ct);

        using var wd = new WorkDir();
        var seek = s > 0 ? new[] { "-ss", TimeCode.Arg(s) } : [];
        await ff.RunAsync([.. seek, "-to", TimeCode.Arg(e), "-i", input, "-vn", "-map", $"0:a:{Math.Min(audio_track, m.AudioTracks - 1)}",
            "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "audio.wav"], e - s, progress, ct, wd.Path);

        var b = factory.CreateBuilder().WithLanguage(language);
        if (translate) b = b.WithTranslate();
        if (!string.IsNullOrWhiteSpace(prompt)) b = b.WithPrompt(prompt);
        if (max_chars > 0) b = b.WithTokenTimestamps().WithMaxSegmentLength(max_chars).SplitOnWord();
        await using var processor = b.Build();

        var lines = new List<SubtitleLine>();
        string? detected = null;
        await using (var wav = File.OpenRead(wd.File("audio.wav")))
        {
            await foreach (var seg in processor.ProcessAsync(wav, ct))
            {
                var text = seg.Text.Trim();
                if (text.Length == 0 || text is "[BLANK_AUDIO]" or "[Music]") continue;
                detected ??= seg.Language;
                lines.Add(new SubtitleLine(s + seg.Start.TotalSeconds, s + seg.End.TotalSeconds, text));
                progress?.Report(new() { Progress = (float)seg.End.TotalSeconds, Total = (float)(e - s), Message = $"Transcribing {TimeCode.Format(seg.End.TotalSeconds)} / {TimeCode.Format(e - s)}" });
            }
        }

        var srt = output ?? Path.ChangeExtension(input, ".srt");
        await File.WriteAllTextAsync(srt, Analysis.WriteSrt(lines), new UTF8Encoding(false), ct);
        var txtFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(srt))!, Path.GetFileNameWithoutExtension(srt) + ".transcript.txt");
        var transcript = string.Join('\n', lines.Select(l => $"[{TimeCode.Format(l.Start)}] {l.Text}"));
        await File.WriteAllTextAsync(txtFile, transcript, new UTF8Encoding(false), ct);

        var head = $"Transcribed {TimeCode.Format(e - s)} in {sw.Elapsed.TotalSeconds:0} s with Whisper {whisper.ModelName} ({RuntimeOptions.LoadedLibrary?.ToString() ?? "?"}), language {detected ?? language}, {lines.Count} lines.\nSaved {srt}\nSaved {txtFile}\n\n";
        const int max = 30000;
        return head + (transcript.Length > max ? transcript[..max] + $"\n… (truncated; full text in {txtFile})" : transcript);
    }
}
