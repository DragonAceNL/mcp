using System.ComponentModel;
using System.Text;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace YouTube.Mcp;

[McpServerToolType]
public sealed class CommentTools(YouTubeClient client)
{
    [McpServerTool(Name = "yt_list_comments", ReadOnly = true)]
    [Description("List comment threads on one video or on the whole channel, newest first: thread/comment id, video, author, date, likes, text, plus up to 5 replies each. Use status=heldForReview or likelySpam to see the moderation queue. 1 quota unit per page of 100.")]
    public Task<string> ListComments(
        [Description("Video id; omit for all videos on the channel.")] string? video_id = null,
        [Description("published (default), heldForReview or likelySpam.")] string status = "published",
        [Description("Only threads containing this text.")] string? search = null,
        [Description("time (default) or relevance.")] string order = "time",
        [Description("Maximum threads (1-500, default 50).")] int max = 50,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        max = Math.Clamp(max, 1, 500);
        var channelId = video_id is null ? await client.ChannelIdAsync(ct) : null;
        var moderation = status.ToLowerInvariant() switch
        {
            "published" => CommentThreadsResource.ListRequest.ModerationStatusEnum.Published,
            "heldforreview" => CommentThreadsResource.ListRequest.ModerationStatusEnum.HeldForReview,
            "likelyspam" => CommentThreadsResource.ListRequest.ModerationStatusEnum.LikelySpam,
            _ => throw new McpException("status must be published, heldForReview or likelySpam."),
        };

        var sb = new StringBuilder();
        var count = 0;
        string? page = null;
        do
        {
            var req = yt.CommentThreads.List("snippet,replies");
            if (video_id is not null) req.VideoId = video_id;
            else req.AllThreadsRelatedToChannelId = channelId;
            req.ModerationStatus = moderation;
            req.SearchTerms = search;
            req.Order = order == "relevance"
                ? CommentThreadsResource.ListRequest.OrderEnum.Relevance
                : CommentThreadsResource.ListRequest.OrderEnum.Time;
            req.TextFormat = CommentThreadsResource.ListRequest.TextFormatEnum.PlainText;
            req.MaxResults = Math.Min(100, max - count);
            req.PageToken = page;
            var res = await req.ExecuteAsync(ct);
            foreach (var t in res.Items)
            {
                var c = t.Snippet.TopLevelComment;
                sb.AppendLine($"{Line(c)}  video {t.Snippet.VideoId}  replies {t.Snippet.TotalReplyCount}");
                foreach (var r in t.Replies?.Comments?.Take(5) ?? [])
                    sb.AppendLine("    ↳ " + Line(r));
                count++;
            }
            page = res.NextPageToken;
        } while (page is not null && count < max);
        return count > 0 ? sb.ToString().TrimEnd() : "No comments.";
    }, ct);

    private static string Line(Comment c)
    {
        var s = c.Snippet;
        return $"{c.Id}  {Fmt.Date(s.PublishedAtDateTimeOffset)}  {s.AuthorDisplayName}  ♥{s.LikeCount}  \"{Fmt.Trunc(s.TextDisplay ?? s.TextOriginal, 500)}\"";
    }

    [McpServerTool(Name = "yt_reply_comment")]
    [Description("Reply to a top-level comment as the channel. 50 quota units.")]
    public Task<string> Reply(
        [Description("Id of the top-level comment / thread to reply to.")] string parent_id,
        [Description("Reply text.")] string text,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var c = await yt.Comments.Insert(new Comment
        {
            Snippet = new CommentSnippet { ParentId = parent_id, TextOriginal = text },
        }, "snippet").ExecuteAsync(ct);
        return $"Replied (comment {c.Id}).";
    }, ct);

    [McpServerTool(Name = "yt_post_comment")]
    [Description("Post a new top-level comment on a video as the channel (pin it in YouTube Studio if wanted — pinning is not in the API). 50 quota units.")]
    public Task<string> Post(
        [Description("Video id.")] string video_id,
        [Description("Comment text.")] string text,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var t = await yt.CommentThreads.Insert(new CommentThread
        {
            Snippet = new CommentThreadSnippet
            {
                VideoId = video_id,
                TopLevelComment = new Comment { Snippet = new CommentSnippet { TextOriginal = text } },
            },
        }, "snippet").ExecuteAsync(ct);
        return $"Posted comment {t.Id} on {video_id}.";
    }, ct);

    [McpServerTool(Name = "yt_moderate_comments", Idempotent = true)]
    [Description("Set the moderation status of comments on the channel's videos: published (approve), heldForReview (hold) or rejected (hide). With rejected, ban_author=true also hides all future comments of that author. 50 quota units.")]
    public Task<string> Moderate(
        [Description("Comment ids.")] string[] comment_ids,
        [Description("published, heldForReview or rejected.")] string status,
        [Description("Only with rejected: also ban the author from the channel.")] bool ban_author = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        if (comment_ids.Length == 0) throw new McpException("Give at least one comment id.");
        var s = status.ToLowerInvariant() switch
        {
            "published" => CommentsResource.SetModerationStatusRequest.ModerationStatusEnum.Published,
            "heldforreview" => CommentsResource.SetModerationStatusRequest.ModerationStatusEnum.HeldForReview,
            "rejected" => CommentsResource.SetModerationStatusRequest.ModerationStatusEnum.Rejected,
            _ => throw new McpException("status must be published, heldForReview or rejected."),
        };
        if (ban_author && s != CommentsResource.SetModerationStatusRequest.ModerationStatusEnum.Rejected)
            throw new McpException("ban_author is only allowed with status=rejected.");
        var req = yt.Comments.SetModerationStatus(Fmt.Ids(comment_ids), s);
        if (ban_author) req.BanAuthor = true;
        await req.ExecuteAsync(ct);
        return $"Set {comment_ids.Length} comment(s) to {status}{(ban_author ? " and banned the author(s)" : "")}.";
    }, ct);

    [McpServerTool(Name = "yt_delete_comment", Destructive = true)]
    [Description("Delete a comment written by the channel itself (to hide other people's comments use yt_moderate_comments status=rejected). 50 quota units.")]
    public Task<string> Delete(
        [Description("Comment id.")] string comment_id,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await yt.Comments.Delete(comment_id).ExecuteAsync(ct);
        return $"Deleted comment {comment_id}.";
    }, ct);
}
