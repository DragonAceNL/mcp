using System.ComponentModel;
using Google.Apis.Upload;
using Google.Apis.YouTube.v3.Data;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace YouTube.Mcp;

[McpServerToolType]
public sealed class ChannelTools(YouTubeClient client)
{
    [McpServerTool(Name = "yt_check", ReadOnly = true)]
    [Description("Verify the YouTube sign-in and show the channel: title, id, handle, subscribers, videos, total views and the uploads playlist. 1 quota unit.")]
    public Task<string> Check(CancellationToken ct) => client.Run(async yt =>
    {
        var req = yt.Channels.List("snippet,statistics,contentDetails,status");
        req.Mine = true;
        var ch = (await req.ExecuteAsync(ct)).Items?.FirstOrDefault();
        if (ch is null) return "Signed in, but the account has no YouTube channel.";
        var s = ch.Statistics;
        return string.Join('\n',
            $"Channel:     {ch.Snippet.Title} ({ch.Id})",
            $"Handle:      {ch.Snippet.CustomUrl ?? "-"}",
            $"Subscribers: {(s.HiddenSubscriberCount == true ? "hidden" : Fmt.Num(s.SubscriberCount))}",
            $"Videos:      {Fmt.Num(s.VideoCount)}",
            $"Views:       {Fmt.Num(s.ViewCount)}",
            $"Uploads:     playlist {ch.ContentDetails.RelatedPlaylists.Uploads}",
            $"Privacy:     {ch.Status?.PrivacyStatus}, long uploads {ch.Status?.LongUploadsStatus}",
            $"Token store: {client.TokenDir}");
    }, ct);

    [McpServerTool(Name = "yt_get_channel", ReadOnly = true)]
    [Description("The channel's settings as JSON: snippet (title, description, country, default language), brandingSettings (description, keywords, country, language, trailer, banner URL), status, localizations. 1 quota unit.")]
    public Task<string> GetChannel(CancellationToken ct) => client.Run(async yt =>
    {
        var req = yt.Channels.List("snippet,brandingSettings,status,localizations,topicDetails");
        req.Mine = true;
        var ch = (await req.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new McpException("The signed-in account has no YouTube channel.");
        ch.Snippet.Thumbnails = null;
        return Fmt.Json(ch);
    }, ct);

    [McpServerTool(Name = "yt_update_channel", Idempotent = true)]
    [Description("Change the channel's branding settings. Only the given fields change. The channel name, handle, profile picture and links can't be changed through the API (YouTube Studio only). 50 quota units.")]
    public Task<string> UpdateChannel(
        [Description("Channel description (max 1000 characters).")] string? description = null,
        [Description("Channel keywords, space-separated; put multi-word keywords in double quotes (max 500 characters).")] string? keywords = null,
        [Description("ISO 3166-1 alpha-2 country code, e.g. NL.")] string? country = null,
        [Description("Default language of title and description (BCP-47, e.g. en).")] string? default_language = null,
        [Description("Video id shown as trailer to visitors who aren't subscribed; \"none\" clears it.")] string? trailer_video_id = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var req = yt.Channels.List("brandingSettings");
        req.Mine = true;
        var ch = (await req.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new McpException("The signed-in account has no YouTube channel.");
        var b = ch.BrandingSettings ?? new ChannelBrandingSettings();
        var s = b.Channel ??= new ChannelSettings();
        if (description is not null)
        {
            if (description.Length > 1000) throw new McpException("description is longer than 1000 characters.");
            s.Description = description;
        }
        if (keywords is not null)
        {
            if (keywords.Length > 500) throw new McpException("keywords are longer than 500 characters.");
            s.Keywords = keywords;
        }
        if (country is not null) s.Country = country.ToUpperInvariant();
        if (default_language is not null) s.DefaultLanguage = default_language;
        if (trailer_video_id is not null) s.UnsubscribedTrailer = trailer_video_id.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : trailer_video_id;

        var updated = await yt.Channels.Update(new Channel
        {
            Id = ch.Id,
            BrandingSettings = new ChannelBrandingSettings
            {
                Channel = new ChannelSettings
                {
                    Description = s.Description,
                    Keywords = s.Keywords,
                    Country = s.Country,
                    DefaultLanguage = s.DefaultLanguage,
                    UnsubscribedTrailer = s.UnsubscribedTrailer,
                },
                Image = b.Image?.BannerExternalUrl is { } banner ? new ImageSettings { BannerExternalUrl = banner } : null,
            },
        }, "brandingSettings").ExecuteAsync(ct);
        var u = updated.BrandingSettings.Channel;
        return string.Join('\n',
            "Channel updated.",
            $"Country:   {u.Country ?? "-"}   Language: {u.DefaultLanguage ?? "-"}   Trailer: {(string.IsNullOrEmpty(u.UnsubscribedTrailer) ? "-" : u.UnsubscribedTrailer)}",
            $"Keywords:  {u.Keywords ?? "-"}",
            $"Description:\n{u.Description}");
    }, ct);

    [McpServerTool(Name = "yt_set_banner", Idempotent = true)]
    [Description("Upload a channel banner (JPG/PNG, 16:9, at least 2048x1152, max 6 MB; keep text and logos inside the central 1235x338 safe area, which is all phones show) and make it the channel's banner. 50 + 50 quota units.")]
    public Task<string> SetBanner(
        [Description("Full path of the image file.")] string file_path,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await using var fs = Fmt.OpenFile(file_path);
        if (fs.Length > 6 * 1024 * 1024) throw new McpException("Banner is larger than 6 MB.");
        var up = yt.ChannelBanners.Insert(new ChannelBannerResource(), fs, Fmt.ContentType(file_path));
        var r = await up.UploadAsync(ct);
        if (r.Status != UploadStatus.Completed) throw r.Exception ?? new McpException($"Banner upload ended with status {r.Status}.");
        var url = up.ResponseBody?.Url ?? throw new McpException("YouTube returned no banner URL.");

        var req = yt.Channels.List("brandingSettings");
        req.Mine = true;
        var ch = (await req.ExecuteAsync(ct)).Items.First();
        var s = ch.BrandingSettings?.Channel ?? new ChannelSettings();
        await yt.Channels.Update(new Channel
        {
            Id = ch.Id,
            BrandingSettings = new ChannelBrandingSettings
            {
                Channel = new ChannelSettings
                {
                    Description = s.Description,
                    Keywords = s.Keywords,
                    Country = s.Country,
                    DefaultLanguage = s.DefaultLanguage,
                    UnsubscribedTrailer = s.UnsubscribedTrailer,
                },
                Image = new ImageSettings { BannerExternalUrl = url },
            },
        }, "brandingSettings").ExecuteAsync(ct);
        return $"Banner set. It can take a few minutes before YouTube shows it.";
    }, ct);

    [McpServerTool(Name = "yt_set_watermark", Idempotent = true)]
    [Description("Set the channel watermark (the small image in the corner of every video, a subscribe button for viewers). Square PNG/JPG, at least 150x150, max 1 MB; a transparent PNG with one colour works best. Shown for the whole video, or from offset_s seconds after the start / before the end for duration_s seconds. 50 quota units.")]
    public Task<string> SetWatermark(
        [Description("Full path of the image file.")] string file_path,
        [Description("start (default), end or whole.")] string timing = "whole",
        [Description("Seconds after the start (timing=start) or before the end (timing=end).")] ulong offset_s = 0,
        [Description("How long it shows in seconds (timing start/end; default 15).")] ulong duration_s = 15,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await using var fs = Fmt.OpenFile(file_path);
        if (fs.Length > 1024 * 1024) throw new McpException("Watermark is larger than 1 MB.");
        var t = timing.ToLowerInvariant() switch
        {
            "whole" => new InvideoTiming { Type = "offsetFromStart", OffsetMs = 0 },
            "start" => new InvideoTiming { Type = "offsetFromStart", OffsetMs = offset_s * 1000, DurationMs = duration_s * 1000 },
            "end" => new InvideoTiming { Type = "offsetFromEnd", OffsetMs = offset_s * 1000, DurationMs = duration_s * 1000 },
            _ => throw new McpException("timing must be whole, start or end."),
        };
        var channelId = await client.ChannelIdAsync(ct);
        var up = yt.Watermarks.Set(new InvideoBranding { Timing = t }, channelId, fs, Fmt.ContentType(file_path));
        var r = await up.UploadAsync(ct);
        if (r.Status != UploadStatus.Completed) throw r.Exception ?? new McpException($"Watermark upload ended with status {r.Status}.");
        return $"Watermark set ({timing}).";
    }, ct);

    [McpServerTool(Name = "yt_remove_watermark", Destructive = true)]
    [Description("Remove the channel watermark from all videos. 50 quota units.")]
    public Task<string> RemoveWatermark(CancellationToken ct) => client.Run(async yt =>
    {
        await yt.Watermarks.Unset(await client.ChannelIdAsync(ct)).ExecuteAsync(ct);
        return "Watermark removed.";
    }, ct);

    [McpServerTool(Name = "yt_list_categories", ReadOnly = true)]
    [Description("List the video categories that can be assigned to videos in a region (id + name). 1 quota unit. Gaming is 20.")]
    public Task<string> ListCategories(
        [Description("ISO 3166-1 alpha-2 region code, default NL.")] string region = "NL",
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var req = yt.VideoCategories.List("snippet");
        req.RegionCode = region;
        var res = await req.ExecuteAsync(ct);
        return string.Join('\n', res.Items
            .Where(c => c.Snippet.Assignable == true)
            .Select(c => $"{c.Id,3}  {c.Snippet.Title}"));
    }, ct);
}
