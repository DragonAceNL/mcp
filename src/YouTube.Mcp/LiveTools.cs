using System.ComponentModel;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace YouTube.Mcp;

[McpServerToolType]
public sealed class LiveTools(YouTubeClient client)
{
    [McpServerTool(Name = "yt_list_broadcasts", ReadOnly = true)]
    [Description("List live broadcasts (scheduled, live or finished streams): broadcast id, lifecycle state, privacy, scheduled start, bound stream id, live chat id, title. Live streaming must be enabled on the channel. 1 quota unit.")]
    public Task<string> ListBroadcasts(
        [Description("upcoming, active, completed or all (default all).")] string status = "all",
        [Description("Maximum broadcasts (1-50, default 25).")] int max = 25,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var req = yt.LiveBroadcasts.List("snippet,status,contentDetails");
        req.BroadcastStatus = status.ToLowerInvariant() switch
        {
            "upcoming" => LiveBroadcastsResource.ListRequest.BroadcastStatusEnum.Upcoming,
            "active" => LiveBroadcastsResource.ListRequest.BroadcastStatusEnum.Active,
            "completed" => LiveBroadcastsResource.ListRequest.BroadcastStatusEnum.Completed,
            "all" => LiveBroadcastsResource.ListRequest.BroadcastStatusEnum.All,
            _ => throw new McpException("status must be upcoming, active, completed or all."),
        };
        req.BroadcastType = LiveBroadcastsResource.ListRequest.BroadcastTypeEnum.All;
        req.MaxResults = Math.Clamp(max, 1, 50);
        var res = await req.ExecuteAsync(ct);
        if (res.Items is not { Count: > 0 }) return "No broadcasts.";
        return string.Join('\n', res.Items.Select(b =>
            $"{b.Id}  {b.Status.LifeCycleStatus,-10} [{b.Status.PrivacyStatus}]  start {Fmt.Date(b.Snippet.ActualStartTimeDateTimeOffset ?? b.Snippet.ScheduledStartTimeDateTimeOffset)}  stream {b.ContentDetails.BoundStreamId ?? "-"}  chat {b.Snippet.LiveChatId ?? "-"}  {b.Snippet.Title}"));
    }, ct);

    [McpServerTool(Name = "yt_create_broadcast")]
    [Description("Schedule a new live broadcast (it appears as an upcoming stream). Optionally bind it to an existing stream key (stream_id from yt_list_streams) so OBS can go live with that key. 50 quota units (+50 for binding).")]
    public Task<string> CreateBroadcast(
        [Description("Title.")] string title,
        [Description("Scheduled start (ISO 8601, e.g. 2026-12-20T20:00:00+01:00).")] string scheduled_start,
        [Description("Description.")] string? description = null,
        [Description("public, unlisted or private (default unlisted).")] string privacy = "unlisted",
        [Description("Scheduled end (ISO 8601).")] string? scheduled_end = null,
        [Description("Stream id to bind (from yt_list_streams).")] string? stream_id = null,
        [Description("Go live automatically when the encoder starts sending (default true).")] bool auto_start = true,
        [Description("End automatically when the encoder stops (default true).")] bool auto_stop = true,
        [Description("Let viewers rewind during the stream (default true).")] bool enable_dvr = true,
        [Description("normal, low or ultraLow latency (default normal).")] string latency = "normal",
        [Description("Self-declared made-for-kids (default false).")] bool made_for_kids = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var b = await yt.LiveBroadcasts.Insert(new LiveBroadcast
        {
            Snippet = new LiveBroadcastSnippet
            {
                Title = title,
                Description = description,
                ScheduledStartTimeDateTimeOffset = Fmt.ParseTime(scheduled_start, "scheduled_start"),
                ScheduledEndTimeDateTimeOffset = scheduled_end is null ? null : Fmt.ParseTime(scheduled_end, "scheduled_end"),
            },
            Status = new LiveBroadcastStatus { PrivacyStatus = Fmt.Privacy(privacy), SelfDeclaredMadeForKids = made_for_kids },
            ContentDetails = new LiveBroadcastContentDetails
            {
                EnableAutoStart = auto_start,
                EnableAutoStop = auto_stop,
                EnableDvr = enable_dvr,
                LatencyPreference = latency,
                MonitorStream = new MonitorStreamInfo { EnableMonitorStream = false },
            },
        }, "snippet,status,contentDetails").ExecuteAsync(ct);
        var bound = stream_id is null ? "" : $"\nBound to stream {(await BindAsync(yt, b.Id, stream_id, ct)).ContentDetails.BoundStreamId}.";
        return $"Created broadcast {b.Id} [{b.Status.PrivacyStatus}] starting {Fmt.Date(b.Snippet.ScheduledStartTimeDateTimeOffset)}: https://youtu.be/{b.Id}{bound}";
    }, ct);

    private static Task<LiveBroadcast> BindAsync(YouTubeService yt, string broadcastId, string? streamId, CancellationToken ct)
    {
        var req = yt.LiveBroadcasts.Bind(broadcastId, "id,contentDetails");
        req.StreamId = streamId;
        return req.ExecuteAsync(ct);
    }

    [McpServerTool(Name = "yt_update_broadcast", Idempotent = true)]
    [Description("Change a broadcast's title, description, schedule or privacy (other fields kept). 51 quota units.")]
    public Task<string> UpdateBroadcast(
        [Description("Broadcast id.")] string broadcast_id,
        [Description("New title.")] string? title = null,
        [Description("New description.")] string? description = null,
        [Description("New scheduled start (ISO 8601).")] string? scheduled_start = null,
        [Description("New scheduled end (ISO 8601).")] string? scheduled_end = null,
        [Description("public, unlisted or private.")] string? privacy = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var b = await GetBroadcastAsync(yt, broadcast_id, ct);
        var updated = await yt.LiveBroadcasts.Update(new LiveBroadcast
        {
            Id = broadcast_id,
            Snippet = new LiveBroadcastSnippet
            {
                Title = title ?? b.Snippet.Title,
                Description = description ?? b.Snippet.Description,
                ScheduledStartTimeDateTimeOffset = scheduled_start is null ? b.Snippet.ScheduledStartTimeDateTimeOffset : Fmt.ParseTime(scheduled_start, "scheduled_start"),
                ScheduledEndTimeDateTimeOffset = scheduled_end is null ? b.Snippet.ScheduledEndTimeDateTimeOffset : Fmt.ParseTime(scheduled_end, "scheduled_end"),
            },
            Status = new LiveBroadcastStatus
            {
                PrivacyStatus = privacy is null ? b.Status.PrivacyStatus : Fmt.Privacy(privacy),
                SelfDeclaredMadeForKids = b.Status.SelfDeclaredMadeForKids,
            },
        }, "snippet,status").ExecuteAsync(ct);
        return $"Updated broadcast {updated.Id} [{updated.Status.PrivacyStatus}] starting {Fmt.Date(updated.Snippet.ScheduledStartTimeDateTimeOffset)}: {updated.Snippet.Title}";
    }, ct);

    private static async Task<LiveBroadcast> GetBroadcastAsync(YouTubeService yt, string id, CancellationToken ct)
    {
        var req = yt.LiveBroadcasts.List("snippet,status,contentDetails");
        req.Id = id;
        return (await req.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new McpException($"Broadcast {id} not found.");
    }

    [McpServerTool(Name = "yt_bind_broadcast", Idempotent = true)]
    [Description("Bind a broadcast to a stream key (stream_id from yt_list_streams), or unbind it by omitting stream_id. 50 quota units.")]
    public Task<string> Bind(
        [Description("Broadcast id.")] string broadcast_id,
        [Description("Stream id; omit to unbind.")] string? stream_id = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var b = await BindAsync(yt, broadcast_id, stream_id, ct);
        return b.ContentDetails.BoundStreamId is { } s ? $"Broadcast {b.Id} bound to stream {s}." : $"Broadcast {b.Id} unbound.";
    }, ct);

    [McpServerTool(Name = "yt_transition_broadcast")]
    [Description("Move a broadcast to testing (preview, needs monitor stream), live, or complete (ends the stream). The bound stream must be receiving data (status active) to go testing/live. Not needed when auto_start/auto_stop are on. 50 quota units.")]
    public Task<string> Transition(
        [Description("Broadcast id.")] string broadcast_id,
        [Description("testing, live or complete.")] string status,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var s = status.ToLowerInvariant() switch
        {
            "testing" => LiveBroadcastsResource.TransitionRequest.BroadcastStatusEnum.Testing,
            "live" => LiveBroadcastsResource.TransitionRequest.BroadcastStatusEnum.Live,
            "complete" => LiveBroadcastsResource.TransitionRequest.BroadcastStatusEnum.Complete,
            _ => throw new McpException("status must be testing, live or complete."),
        };
        var b = await yt.LiveBroadcasts.Transition(s, broadcast_id, "status").ExecuteAsync(ct);
        return $"Broadcast {b.Id} is now {b.Status.LifeCycleStatus}.";
    }, ct);

    [McpServerTool(Name = "yt_delete_broadcast", Destructive = true)]
    [Description("Delete a broadcast (an upcoming one, or the archived video of a finished one). Requires confirm=true. 50 quota units.")]
    public Task<string> DeleteBroadcast(
        [Description("Broadcast id.")] string broadcast_id,
        [Description("Must be true.")] bool confirm = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        Fmt.RequireConfirm(confirm, $"broadcast {broadcast_id}");
        await yt.LiveBroadcasts.Delete(broadcast_id).ExecuteAsync(ct);
        return $"Deleted broadcast {broadcast_id}.";
    }, ct);

    [McpServerTool(Name = "yt_list_streams", ReadOnly = true)]
    [Description("List the channel's stream keys (live streams): stream id, title, ingestion URL, resolution/frame rate, stream status (active = encoder sending) and health. The stream key itself is hidden unless show_key=true. 1 quota unit.")]
    public Task<string> ListStreams(
        [Description("Also show the secret stream key (default false).")] bool show_key = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var req = yt.LiveStreams.List("snippet,cdn,status");
        req.Mine = true;
        req.MaxResults = 50;
        var res = await req.ExecuteAsync(ct);
        if (res.Items is not { Count: > 0 }) return "No streams.";
        return string.Join('\n', res.Items.Select(s =>
        {
            var ing = s.Cdn.IngestionInfo;
            var key = show_key ? ing?.StreamName : "••••";
            return $"{s.Id}  {s.Status?.StreamStatus,-8} health {s.Status?.HealthStatus?.Status ?? "-"}  {s.Cdn.Resolution}/{s.Cdn.FrameRate}  {ing?.IngestionAddress} key {key}  \"{s.Snippet.Title}\"";
        }));
    }, ct);

    [McpServerTool(Name = "yt_live_chat", ReadOnly = true)]
    [Description("Read live chat messages of a broadcast. Pass the returned next_page_token on the next call to get only new messages (respect the polling interval). 5 quota units per call.")]
    public Task<string> LiveChat(
        [Description("Broadcast id (or give live_chat_id).")] string? broadcast_id = null,
        [Description("Live chat id (from yt_list_broadcasts).")] string? live_chat_id = null,
        [Description("next_page_token from the previous call.")] string? page_token = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var chatId = await ChatIdAsync(yt, broadcast_id, live_chat_id, ct);
        var req = yt.LiveChatMessages.List(chatId, "snippet,authorDetails");
        req.MaxResults = 500;
        req.PageToken = page_token;
        var res = await req.ExecuteAsync(ct);
        var lines = res.Items.Select(m =>
        {
            var a = m.AuthorDetails;
            var role = a.IsChatOwner == true ? " (owner)" : a.IsChatModerator == true ? " (mod)" : a.IsChatSponsor == true ? " (member)" : "";
            return $"{Fmt.Date(m.Snippet.PublishedAtDateTimeOffset)}  {a.DisplayName}{role} [{a.ChannelId}]  {m.Snippet.DisplayMessage}  (msg {m.Id})";
        }).ToList();
        if (res.OfflineAtDateTimeOffset is { } off) lines.Add($"Chat went offline at {Fmt.Date(off)}.");
        lines.Add($"next_page_token: {res.NextPageToken}  (poll again after {res.PollingIntervalMillis} ms)");
        return string.Join('\n', lines);
    }, ct);

    private static async Task<string> ChatIdAsync(YouTubeService yt, string? broadcastId, string? liveChatId, CancellationToken ct)
    {
        if (liveChatId is not null) return liveChatId;
        if (broadcastId is null) throw new McpException("Give broadcast_id or live_chat_id.");
        var b = await GetBroadcastAsync(yt, broadcastId, ct);
        return b.Snippet.LiveChatId ?? throw new McpException($"Broadcast {broadcastId} has no live chat (finished, or chat disabled).");
    }

    [McpServerTool(Name = "yt_send_chat")]
    [Description("Send a message to a broadcast's live chat as the channel (max 200 characters). 20 quota units.")]
    public Task<string> SendChat(
        [Description("Message text.")] string text,
        [Description("Broadcast id (or give live_chat_id).")] string? broadcast_id = null,
        [Description("Live chat id.")] string? live_chat_id = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var chatId = await ChatIdAsync(yt, broadcast_id, live_chat_id, ct);
        var m = await yt.LiveChatMessages.Insert(new LiveChatMessage
        {
            Snippet = new LiveChatMessageSnippet
            {
                LiveChatId = chatId,
                Type = "textMessageEvent",
                TextMessageDetails = new LiveChatTextMessageDetails { MessageText = text },
            },
        }, "snippet").ExecuteAsync(ct);
        return $"Sent (msg {m.Id}).";
    }, ct);

    [McpServerTool(Name = "yt_delete_chat_message", Destructive = true)]
    [Description("Delete a live chat message (as owner/moderator). 50 quota units.")]
    public Task<string> DeleteChat(
        [Description("Message id (from yt_live_chat).")] string message_id,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await yt.LiveChatMessages.Delete(message_id).ExecuteAsync(ct);
        return $"Deleted chat message {message_id}.";
    }, ct);

    [McpServerTool(Name = "yt_ban_chat_user")]
    [Description("Ban a viewer from a live chat: a timeout of duration_s seconds, or permanently when duration_s is omitted. Returns the ban id. 200 quota units.")]
    public Task<string> Ban(
        [Description("Channel id of the viewer (shown in yt_live_chat).")] string channel_id,
        [Description("Timeout in seconds; omit for a permanent ban.")] ulong? duration_s = null,
        [Description("Broadcast id (or give live_chat_id).")] string? broadcast_id = null,
        [Description("Live chat id.")] string? live_chat_id = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var chatId = await ChatIdAsync(yt, broadcast_id, live_chat_id, ct);
        var ban = await yt.LiveChatBans.Insert(new LiveChatBan
        {
            Snippet = new LiveChatBanSnippet
            {
                LiveChatId = chatId,
                Type = duration_s is null ? "permanent" : "temporary",
                BanDurationSeconds = duration_s,
                BannedUserDetails = new ChannelProfileDetails { ChannelId = channel_id },
            },
        }, "snippet").ExecuteAsync(ct);
        return $"Banned {channel_id} {(duration_s is null ? "permanently" : $"for {duration_s} s")} (ban {ban.Id}).";
    }, ct);
}
