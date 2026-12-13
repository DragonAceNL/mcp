using System.ComponentModel;
using System.Globalization;
using System.Text;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Services;
using Google.Apis.Upload;
using Google.Apis.Util.Store;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Obs.Mcp;

/// <summary>
/// The last step of the clip pipeline: upload a finished video. Uses the sign-in of YouTube.Mcp (same OAuth client file,
/// token folder and user key), so one <c>YouTube.Mcp auth</c> covers both servers; everything else on the channel
/// (metadata, playlists, captions, comments, analytics, live) is YouTube.Mcp's job.
/// </summary>
public sealed class YouTubeUploader(ObsSettings settings)
{
    private const string UserKey = "default"; // must match YouTube.Mcp
    private readonly SemaphoreSlim _gate = new(1, 1);
    private YouTubeService? _yt;

    private string AuthHint => "Sign in once with the YouTube MCP: dotnet <repos>\\mcp\\src\\YouTube.Mcp\\bin\\Release\\net10.0\\YouTube.Mcp.dll auth (see doc/07-youtube.md).";

    public async Task<YouTubeService> ServiceAsync(CancellationToken ct)
    {
        if (_yt is not null) return _yt;
        await _gate.WaitAsync(ct);
        try
        {
            if (_yt is not null) return _yt;
            if (!File.Exists(settings.YouTubeClientSecretFile))
                throw new McpException($"YouTube OAuth client file not found: {settings.YouTubeClientSecretFile}. {AuthHint}");
            await using var s = File.OpenRead(settings.YouTubeClientSecretFile);
            var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = (await GoogleClientSecrets.FromStreamAsync(s, ct)).Secrets,
                Scopes = [YouTubeService.Scope.YoutubeForceSsl],
                DataStore = new FileDataStore(settings.YouTubeTokenDir, fullPath: true),
            });
            var token = await flow.LoadTokenAsync(UserKey, ct) ?? throw new McpException($"Not signed in to YouTube. {AuthHint}");
            _yt = new YouTubeService(new BaseClientService.Initializer { HttpClientInitializer = new UserCredential(flow, UserKey, token), ApplicationName = "obs-mcp" });
            return _yt;
        }
        finally { _gate.Release(); }
    }
}

[McpServerToolType]
public sealed class UploadTools(YouTubeUploader uploader)
{
    [McpServerTool(Name = "clip_upload_youtube")]
    [Description("Upload a finished clip to YouTube (resumable, with progress), optionally with thumbnail, captions (.srt) and playlist. Default private; publish_at schedules it. Until Google audits the API project, YouTube keeps API uploads private — publish them in YouTube Studio. Costs ~1600 quota units. Manage the video afterwards with the YouTube MCP (yt_* tools).")]
    public async Task<string> Upload(
        string path, string title,
        string description = "",
        [Description("Tags, e.g. [\"Star Citizen\",\"gameplay\"].")] string[]? tags = null,
        [Description("private | unlisted | public")] string privacy = "private",
        [Description("Schedule (ISO 8601, e.g. 2026-12-20T18:00:00+01:00); keeps it private until then.")] string? publish_at = null,
        [Description("Category id: 20 Gaming (default), 22 People & Blogs, 24 Entertainment, 28 Science & Tech.")] string category_id = "20",
        bool made_for_kids = false,
        [Description("Thumbnail JPG/PNG ≤ 2 MB (e.g. from clip_thumbnail; needs a phone-verified channel).")] string? thumbnail = null,
        [Description("SRT captions (e.g. from clip_transcribe).")] string? captions = null,
        [Description("Caption language (default en).")] string captions_language = "en",
        [Description("Playlist id to add the video to.")] string? playlist_id = null,
        IProgress<ProgressNotificationValue>? progress = null, CancellationToken ct = default)
    {
        Ffmpeg.RequireFile(path);
        if (title.Length > 100) throw new McpException("YouTube titles are max 100 characters.");
        if (description.Length > 5000) throw new McpException("YouTube descriptions are max 5000 characters.");
        var yt = await uploader.ServiceAsync(ct);
        var video = new Video
        {
            Snippet = new VideoSnippet { Title = title, Description = description, Tags = tags, CategoryId = category_id },
            Status = new VideoStatus { PrivacyStatus = privacy.ToLowerInvariant(), SelfDeclaredMadeForKids = made_for_kids },
        };
        if (publish_at is not null)
        {
            video.Status.PrivacyStatus = "private";
            video.Status.PublishAtDateTimeOffset = DateTimeOffset.Parse(publish_at, CultureInfo.InvariantCulture);
        }

        var size = new FileInfo(path).Length;
        Video? uploaded = null;
        await using (var fs = File.OpenRead(path))
        {
            var insert = yt.Videos.Insert(video, "snippet,status", fs, "video/*");
            insert.ChunkSize = ResumableUpload.MinimumChunkSize * 32; // 8 MB
            insert.ProgressChanged += p => progress?.Report(new() { Progress = p.BytesSent, Total = size, Message = $"Uploading {p.BytesSent * 100 / Math.Max(1, size)}%" });
            insert.ResponseReceived += v => uploaded = v;
            var result = await insert.UploadAsync(ct);
            if (result.Status != UploadStatus.Completed || uploaded is null)
                throw new McpException($"Upload failed: {Describe(result.Exception)}");
        }

        var sb = new StringBuilder($"Uploaded https://youtu.be/{uploaded.Id} ({uploaded.Status.PrivacyStatus}{(publish_at is null ? "" : ", publishes " + publish_at)})\nStudio: https://studio.youtube.com/video/{uploaded.Id}/edit");
        if (thumbnail is not null)
        {
            Ffmpeg.RequireFile(thumbnail);
            await using var t = File.OpenRead(thumbnail);
            var mime = thumbnail.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            var r = await yt.Thumbnails.Set(uploaded.Id, t, mime).UploadAsync(ct);
            sb.Append(r.Status == UploadStatus.Completed ? "\nThumbnail set." : $"\nThumbnail failed: {Describe(r.Exception)}");
        }
        if (captions is not null)
        {
            Ffmpeg.RequireFile(captions);
            await using var c = File.OpenRead(captions);
            var r = await yt.Captions.Insert(new Caption { Snippet = new CaptionSnippet { VideoId = uploaded.Id, Language = captions_language, Name = "" } },
                "snippet", c, "application/octet-stream").UploadAsync(ct);
            sb.Append(r.Status == UploadStatus.Completed ? $"\nCaptions ({captions_language}) added." : $"\nCaptions failed: {Describe(r.Exception)}");
        }
        if (playlist_id is not null)
        {
            try
            {
                await yt.PlaylistItems.Insert(new PlaylistItem
                {
                    Snippet = new PlaylistItemSnippet { PlaylistId = playlist_id, ResourceId = new ResourceId { Kind = "youtube#video", VideoId = uploaded.Id } },
                }, "snippet").ExecuteAsync(ct);
                sb.Append($"\nAdded to playlist {playlist_id}.");
            }
            catch (GoogleApiException e) { sb.Append($"\nPlaylist failed: {Describe(e)}"); }
        }
        return sb.ToString();
    }

    private static string Describe(Exception? e) => e switch
    {
        GoogleApiException g => $"YouTube API {(int)g.HttpStatusCode} ({g.Error?.Errors?.FirstOrDefault()?.Reason}): {g.Error?.Message ?? g.Message}",
        null => "unknown error",
        _ => e.Message,
    };
}
