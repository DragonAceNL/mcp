using System.ComponentModel;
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
