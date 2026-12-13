using System.ComponentModel;
using System.Text;
using Google.Apis.Upload;
using Google.Apis.YouTube.v3.Data;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace YouTube.Mcp;

[McpServerToolType]
public sealed class VideoTools(YouTubeClient client)
{
    [McpServerTool(Name = "yt_list_videos", ReadOnly = true)]
    [Description("List the channel's own uploads, newest first, including private, unlisted and scheduled videos: id, published date, privacy (+ scheduled publish time), views, likes, comments, title. Optional case-insensitive title filter. ~2 quota units per 50 videos.")]
    public Task<string> ListVideos(
        [Description("Maximum number of videos to return (1-500, default 25).")] int max = 25,
        [Description("Only videos whose title contains this text (case-insensitive). Filters the scanned uploads, so raise max to search further back.")] string? title_contains = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        max = Math.Clamp(max, 1, 500);
        var chReq = yt.Channels.List("contentDetails");
        chReq.Mine = true;
        var uploads = (await chReq.ExecuteAsync(ct)).Items?.FirstOrDefault()?.ContentDetails.RelatedPlaylists.Uploads
            ?? throw new McpException("The signed-in account has no YouTube channel.");

        var rows = new List<string>();
        string? page = null;
        var scanned = 0;
        do
        {
            var piReq = yt.PlaylistItems.List("contentDetails");
            piReq.PlaylistId = uploads;
            piReq.MaxResults = 50;
            piReq.PageToken = page;
            var pi = await piReq.ExecuteAsync(ct);
            page = pi.NextPageToken;
            var ids = pi.Items.Select(i => i.ContentDetails.VideoId).ToList();
            scanned += ids.Count;
            if (ids.Count == 0) break;

            var vReq = yt.Videos.List("snippet,status,statistics");
            vReq.Id = Fmt.Ids(ids);
            var videos = (await vReq.ExecuteAsync(ct)).Items.ToDictionary(v => v.Id);
            foreach (var id in ids)
            {
                if (!videos.TryGetValue(id, out var v)) continue;
                if (title_contains is not null && !v.Snippet.Title.Contains(title_contains, StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add(Line(v));
                if (rows.Count >= max) break;
            }
        } while (page is not null && rows.Count < max && scanned < 2000);

        return rows.Count > 0 ? string.Join('\n', rows) : "No matching videos.";
    }, ct);

    private static string Line(Video v)
    {
        var st = v.Status;
        var privacy = st.PublishAtDateTimeOffset is { } at ? $"{st.PrivacyStatus}→public {Fmt.Date(at)}" : st.PrivacyStatus;
        var s = v.Statistics;
        return $"{v.Id}  {Fmt.Date(v.Snippet.PublishedAtDateTimeOffset)}  [{privacy}]  {Fmt.Num(s?.ViewCount)} views, {Fmt.Num(s?.LikeCount)} likes, {Fmt.Num(s?.CommentCount)} comments  {v.Snippet.Title}";
    }

    [McpServerTool(Name = "yt_get_video", ReadOnly = true)]
    [Description("Full details of one video as JSON: snippet (title, description, tags, category), status (privacy, publishAt, madeForKids, upload/processing state), statistics, contentDetails (duration, definition, captions), processing/suggestions when available. 1 quota unit.")]
    public Task<string> GetVideo(
        [Description("Video id (the v= part of the URL).")] string video_id,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var v = await GetAsync(yt, video_id, "snippet,status,statistics,contentDetails,processingDetails,liveStreamingDetails,localizations,recordingDetails", ct);
        v.Snippet.Thumbnails = null;
        return Fmt.Json(v);
    }, ct);

    private static async Task<Video> GetAsync(Google.Apis.YouTube.v3.YouTubeService yt, string id, string parts, CancellationToken ct)
    {
        var req = yt.Videos.List(parts);
        req.Id = id;
        return (await req.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new McpException($"Video {id} not found (or not visible to this channel).");
    }

    [McpServerTool(Name = "yt_update_video", Idempotent = true)]
    [Description("Change a video's metadata. Only the given fields change; the rest is kept. Scheduling: give publish_at (the video is made private until then; YouTube publishes it at that time); publish_at=\"none\" cancels the schedule. 51 quota units.")]
    public Task<string> UpdateVideo(
        [Description("Video id.")] string video_id,
        [Description("New title (max 100 characters, no < or >).")] string? title = null,
        [Description("New description (max 5000 bytes, no < or >).")] string? description = null,
        [Description("Replace all tags with this list.")] string[]? tags = null,
        [Description("Category id (see yt_list_categories; 20 = Gaming).")] string? category_id = null,
        [Description("public, unlisted or private.")] string? privacy = null,
        [Description("Scheduled publish time (ISO 8601, e.g. 2026-12-20T19:00:00+01:00), or \"none\" to clear.")] string? publish_at = null,
        [Description("Self-declared made-for-kids flag.")] bool? made_for_kids = null,
        [Description("Language of title/description (BCP-47, e.g. en, nl).")] string? default_language = null,
        [Description("Language spoken in the video (BCP-47).")] string? audio_language = null,
        [Description("Allow embedding on other sites.")] bool? embeddable = null,
        [Description("Show the like count publicly.")] bool? public_stats_viewable = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var v = await GetAsync(yt, video_id, "snippet,status", ct);
        var sn = v.Snippet;
        var st = v.Status;
        if (title is not null) sn.Title = title;
        if (description is not null) sn.Description = description;
        if (tags is not null) sn.Tags = tags;
        if (category_id is not null) sn.CategoryId = category_id;
        if (default_language is not null) sn.DefaultLanguage = default_language;
        if (audio_language is not null) sn.DefaultAudioLanguage = audio_language;
        if (privacy is not null)
        {
            st.PrivacyStatus = Fmt.Privacy(privacy);
            if (st.PrivacyStatus != "private") st.PublishAtDateTimeOffset = null;
        }
        if (made_for_kids is not null) st.SelfDeclaredMadeForKids = made_for_kids;
        if (embeddable is not null) st.Embeddable = embeddable;
        if (public_stats_viewable is not null) st.PublicStatsViewable = public_stats_viewable;
        ApplySchedule(st, publish_at);

        var updated = await yt.Videos.Update(new Video
        {
            Id = video_id,
            Snippet = new VideoSnippet
            {
                Title = sn.Title,
                Description = sn.Description,
                Tags = sn.Tags,
                CategoryId = sn.CategoryId,
                DefaultLanguage = sn.DefaultLanguage,
                DefaultAudioLanguage = sn.DefaultAudioLanguage,
            },
            Status = new VideoStatus
            {
                PrivacyStatus = st.PrivacyStatus,
                PublishAtDateTimeOffset = st.PublishAtDateTimeOffset,
                SelfDeclaredMadeForKids = st.SelfDeclaredMadeForKids,
                Embeddable = st.Embeddable,
                License = st.License,
                PublicStatsViewable = st.PublicStatsViewable,
                ContainsSyntheticMedia = st.ContainsSyntheticMedia,
            },
        }, "snippet,status").ExecuteAsync(ct);
        return "Updated: " + Line(await GetAsync(yt, updated.Id, "snippet,status,statistics", ct));
    }, ct);

    private static void ApplySchedule(VideoStatus st, string? publishAt)
    {
        if (publishAt is null) return;
        if (publishAt.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            st.PublishAtDateTimeOffset = null;
            return;
        }
        var t = Fmt.ParseTime(publishAt, "publish_at");
        if (t <= DateTimeOffset.UtcNow) throw new McpException("publish_at must be in the future.");
        st.PublishAtDateTimeOffset = t;
        st.PrivacyStatus = "private";
    }

    [McpServerTool(Name = "yt_upload_video")]
    [Description("Upload a local video file (resumable, reports progress). Defaults: private, category 20 (Gaming), not made for kids. Give publish_at to schedule it. Costs ~100-1600 quota units (default daily quota is 10,000). NOTE: until the Google Cloud project passes YouTube's API audit, YouTube locks API uploads to private — set them public in YouTube Studio.")]
    public Task<string> UploadVideo(
        IProgress<ProgressNotificationValue> progress,
        [Description("Full path of the video file on this PC.")] string file_path,
        [Description("Title (max 100 characters).")] string title,
        [Description("Description.")] string? description = null,
        [Description("Tags.")] string[]? tags = null,
        [Description("Category id (default 20 = Gaming).")] string category_id = "20",
        [Description("public, unlisted or private (default private).")] string privacy = "private",
        [Description("Scheduled publish time (ISO 8601); forces private until then.")] string? publish_at = null,
        [Description("Self-declared made-for-kids (default false).")] bool made_for_kids = false,
        [Description("Notify subscribers when it goes public (default true).")] bool notify_subscribers = true,
        [Description("Language of title/description (BCP-47).")] string? default_language = null,
        [Description("Language spoken in the video (BCP-47).")] string? audio_language = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var status = new VideoStatus { PrivacyStatus = Fmt.Privacy(privacy), SelfDeclaredMadeForKids = made_for_kids };
        ApplySchedule(status, publish_at);
        var video = new Video
        {
            Snippet = new VideoSnippet
            {
                Title = title,
                Description = description,
                Tags = tags,
                CategoryId = category_id,
                DefaultLanguage = default_language,
                DefaultAudioLanguage = audio_language,
            },
            Status = status,
        };

        await using var fs = Fmt.OpenFile(file_path);
        var total = fs.Length;
        var req = yt.Videos.Insert(video, "snippet,status", fs, "video/*");
        req.NotifySubscribers = notify_subscribers;
        req.ChunkSize = 16 * Google.Apis.Upload.ResumableUpload.MinimumChunkSize;
        req.ProgressChanged += p => progress.Report(new ProgressNotificationValue
        {
            Progress = p.BytesSent,
            Total = total,
            Message = $"Uploaded {p.BytesSent / 1048576.0:F0} of {total / 1048576.0:F0} MB",
        });
        var result = await req.UploadAsync(ct);
        if (result.Status != UploadStatus.Completed)
            throw result.Exception ?? new McpException($"Upload ended with status {result.Status}.");
        var v = req.ResponseBody;
        return $"Uploaded: https://youtu.be/{v.Id}  [{v.Status.PrivacyStatus}{(v.Status.PublishAtDateTimeOffset is { } at ? $", publishes {Fmt.Date(at)}" : "")}]  {v.Snippet.Title}\nYouTube is now processing it; check with yt_get_video.";
    }, ct);

    [McpServerTool(Name = "yt_set_thumbnail")]
    [Description("Set a custom thumbnail from a local JPG/PNG (max 2 MB, 1280x720 recommended). Needs a phone-verified channel. 50 quota units.")]
    public Task<string> SetThumbnail(
        [Description("Video id.")] string video_id,
        [Description("Full path of the image file.")] string file_path,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await using var fs = Fmt.OpenFile(file_path);
        if (fs.Length > 2 * 1024 * 1024) throw new McpException("Thumbnail is larger than 2 MB.");
        var req = yt.Thumbnails.Set(video_id, fs, Fmt.ContentType(file_path));
        var result = await req.UploadAsync(ct);
        if (result.Status != UploadStatus.Completed)
            throw result.Exception ?? new McpException($"Thumbnail upload ended with status {result.Status}.");
        return $"Thumbnail set for {video_id}: {req.ResponseBody?.Items?.FirstOrDefault()?.Maxres?.Url ?? req.ResponseBody?.Items?.FirstOrDefault()?.High?.Url ?? "ok"}";
    }, ct);

    [McpServerTool(Name = "yt_delete_video", Destructive = true)]
    [Description("Permanently delete one of the channel's videos. Requires confirm=true. 50 quota units.")]
    public Task<string> DeleteVideo(
        [Description("Video id.")] string video_id,
        [Description("Must be true; guards against accidental deletion.")] bool confirm = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        Fmt.RequireConfirm(confirm, $"video {video_id}");
        await yt.Videos.Delete(video_id).ExecuteAsync(ct);
        return $"Deleted video {video_id}.";
    }, ct);

    [McpServerTool(Name = "yt_list_captions", ReadOnly = true)]
    [Description("List the caption/subtitle tracks of a video: caption id, language, name, kind (standard/ASR auto-generated), draft flag. 50 quota units.")]
    public Task<string> ListCaptions(
        [Description("Video id.")] string video_id,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var res = await yt.Captions.List("snippet", video_id).ExecuteAsync(ct);
        if (res.Items is not { Count: > 0 }) return "No caption tracks.";
        return string.Join('\n', res.Items.Select(c =>
            $"{c.Id}  {c.Snippet.Language,-6} {c.Snippet.TrackKind,-8} {(c.Snippet.IsDraft == true ? "draft " : "")}{c.Snippet.Status}  \"{c.Snippet.Name}\"  updated {Fmt.Date(c.Snippet.LastUpdatedDateTimeOffset)}"));
    }, ct);

    [McpServerTool(Name = "yt_upload_caption")]
    [Description("Upload a caption file (SRT, VTT, SBV…) to a video as a new track, or replace the file of an existing track by giving caption_id. 400 (new) or 450 (replace) quota units.")]
    public Task<string> UploadCaption(
        [Description("Full path of the caption file.")] string file_path,
        [Description("Video id (required for a new track).")] string? video_id = null,
        [Description("Language (BCP-47, e.g. en, nl) — required for a new track.")] string? language = null,
        [Description("Track name shown to viewers (optional).")] string? name = null,
        [Description("Upload as draft (not visible to viewers).")] bool is_draft = false,
        [Description("Existing caption id to replace instead of adding a track.")] string? caption_id = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await using var fs = Fmt.OpenFile(file_path);
        Caption? body;
        if (caption_id is not null)
        {
            var req = yt.Captions.Update(new Caption { Id = caption_id, Snippet = new CaptionSnippet { IsDraft = is_draft } }, "snippet", fs, "*/*");
            var r = await req.UploadAsync(ct);
            if (r.Status != UploadStatus.Completed) throw r.Exception ?? new McpException($"Caption upload ended with status {r.Status}.");
            body = req.ResponseBody;
        }
        else
        {
            if (video_id is null || language is null) throw new McpException("video_id and language are required for a new caption track.");
            var req = yt.Captions.Insert(new Caption
            {
                Snippet = new CaptionSnippet { VideoId = video_id, Language = language, Name = name ?? "", IsDraft = is_draft },
            }, "snippet", fs, "*/*");
            var r = await req.UploadAsync(ct);
            if (r.Status != UploadStatus.Completed) throw r.Exception ?? new McpException($"Caption upload ended with status {r.Status}.");
            body = req.ResponseBody;
        }
        return $"Caption track {body?.Id} ({body?.Snippet?.Language}) saved{(is_draft ? " as draft" : "")}.";
    }, ct);

    [McpServerTool(Name = "yt_download_caption", ReadOnly = true)]
    [Description("Download a caption track's text (own videos only). Optionally save it to a file instead of returning it. 200 quota units.")]
    public Task<string> DownloadCaption(
        [Description("Caption id (from yt_list_captions).")] string caption_id,
        [Description("Format: srt (default), vtt, sbv, scc or ttml.")] string format = "srt",
        [Description("Translate to this language (BCP-47) using YouTube machine translation.")] string? translate_to = null,
        [Description("Save to this file path instead of returning the text.")] string? save_to = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var req = yt.Captions.Download(caption_id);
        req.Tfmt = format;
        if (translate_to is not null) req.Tlang = translate_to;
        using var ms = new MemoryStream();
        var r = await req.DownloadAsync(ms, ct);
        if (r.Exception is not null) throw r.Exception;
        var text = Encoding.UTF8.GetString(ms.ToArray());
        if (save_to is null) return text;
        await File.WriteAllTextAsync(save_to, text, ct);
        return $"Saved {text.Length:N0} characters to {save_to}.";
    }, ct);

    [McpServerTool(Name = "yt_delete_caption", Destructive = true)]
    [Description("Delete a caption track. Requires confirm=true. 50 quota units.")]
    public Task<string> DeleteCaption(
        [Description("Caption id.")] string caption_id,
        [Description("Must be true.")] bool confirm = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        Fmt.RequireConfirm(confirm, $"caption track {caption_id}");
        await yt.Captions.Delete(caption_id).ExecuteAsync(ct);
        return $"Deleted caption track {caption_id}.";
    }, ct);
}
