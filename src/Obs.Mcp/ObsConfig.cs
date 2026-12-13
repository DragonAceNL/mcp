using Mcp.Common.Config;

namespace Obs.Mcp;

/// <summary>All settings, resolved once from the environment at startup.</summary>
public sealed record ObsSettings
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public string? Password { get; init; }
    public required string Ffmpeg { get; init; }
    public required string Ffprobe { get; init; }
    /// <summary>Fallback folder for recordings when OBS is not reachable.</summary>
    public required string ClipDir { get; init; }
    /// <summary>Local state: pending markers, whisper models.</summary>
    public required string DataDir { get; init; }
    public required string WhisperModel { get; init; }
    public required string WhisperModelDir { get; init; }
    public required string YouTubeClientSecretFile { get; init; }
    public required string YouTubeTokenDir { get; init; }
}

internal static class ObsConfig
{
    public static ObsSettings Resolve()
    {
        var password = EnvConfig.Get("OBS_PASSWORD");
        if (password is null && EnvConfig.Get("OBS_PASSWORD_FILE") is { } pf)
        {
            try { password = EnvConfig.ReadSecretFile(pf); }
            catch (Exception e) { EnvConfig.Warn($"WARNING: {e.Message}. Connecting to OBS without a password."); }
        }

        var data = EnvConfig.GetOr("OBS_MCP_DATA_DIR",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "obs-mcp"));
        Directory.CreateDirectory(data);
        // Shared with YouTube.Mcp so one sign-in serves both servers.
        var youtubeHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".youtube-mcp");

        return new ObsSettings
        {
            Host = EnvConfig.GetOr("OBS_HOST", "localhost"),
            Port = EnvConfig.GetInt("OBS_PORT", 4455),
            Password = password,
            Ffmpeg = EnvConfig.Get("FFMPEG_PATH") ?? FindTool("ffmpeg"),
            Ffprobe = EnvConfig.Get("FFPROBE_PATH") ?? FindTool("ffprobe"),
            ClipDir = EnvConfig.GetOr("OBS_CLIP_DIR", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            DataDir = data,
            WhisperModel = EnvConfig.GetOr("WHISPER_MODEL", "LargeV3Turbo"),
            WhisperModelDir = EnvConfig.GetOr("WHISPER_MODEL_DIR", Path.Combine(data, "whisper")),
            YouTubeClientSecretFile = EnvConfig.GetOr("YOUTUBE_CLIENT_SECRET_FILE", Path.Combine(youtubeHome, "client_secret.json")),
            YouTubeTokenDir = EnvConfig.GetOr("YOUTUBE_TOKEN_DIR", youtubeHome),
        };
    }

    /// <summary>PATH first, then the winget package folder (winget installs only add a shim to new shells).</summary>
    private static string FindTool(string name)
    {
        var exe = name + ".exe";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir.Trim('"'), exe);
            if (File.Exists(p)) return p;
        }
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winget))
        {
            var hit = Directory.EnumerateDirectories(winget, "*FFmpeg*")
                .SelectMany(d => Directory.EnumerateFiles(d, exe, SearchOption.AllDirectories))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (hit is not null) return hit;
        }
        return exe; // resolved at run time; tools report a clear error if missing
    }
}
