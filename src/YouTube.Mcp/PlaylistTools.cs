using System.ComponentModel;
using Google.Apis.YouTube.v3.Data;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace YouTube.Mcp;

[McpServerToolType]
public sealed class PlaylistTools(YouTubeClient client)
{
    [McpServerTool(Name = "yt_list_playlists", ReadOnly = true)]
    [Description("List the channel's playlists: id, privacy, item count, title. 1 quota unit per 50.")]
    public Task<string> ListPlaylists(CancellationToken ct) => client.Run(async yt =>
    {
        var rows = new List<string>();
        string? page = null;
        do
        {
            var req = yt.Playlists.List("snippet,status,contentDetails");
            req.Mine = true;
            req.MaxResults = 50;
            req.PageToken = page;
            var res = await req.ExecuteAsync(ct);
            rows.AddRange(res.Items.Select(p => $"{p.Id}  [{p.Status.PrivacyStatus}]  {p.ContentDetails.ItemCount} items  {p.Snippet.Title}"));
            page = res.NextPageToken;
        } while (page is not null);
        return rows.Count > 0 ? string.Join('\n', rows) : "No playlists.";
    }, ct);

    [McpServerTool(Name = "yt_create_playlist")]
    [Description("Create a playlist. 50 quota units.")]
    public Task<string> CreatePlaylist(
        [Description("Title.")] string title,
        [Description("Description.")] string? description = null,
        [Description("public, unlisted or private (default public).")] string privacy = "public",
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var p = await yt.Playlists.Insert(new Playlist
        {
            Snippet = new PlaylistSnippet { Title = title, Description = description },
            Status = new PlaylistStatus { PrivacyStatus = Fmt.Privacy(privacy) },
        }, "snippet,status").ExecuteAsync(ct);
        return $"Created playlist {p.Id} [{p.Status.PrivacyStatus}] {p.Snippet.Title}";
    }, ct);

    [McpServerTool(Name = "yt_update_playlist", Idempotent = true)]
    [Description("Change a playlist's title, description or privacy (other fields kept). 51 quota units.")]
    public Task<string> UpdatePlaylist(
        [Description("Playlist id.")] string playlist_id,
        [Description("New title.")] string? title = null,
        [Description("New description.")] string? description = null,
        [Description("public, unlisted or private.")] string? privacy = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var get = yt.Playlists.List("snippet,status");
        get.Id = playlist_id;
        var p = (await get.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new McpException($"Playlist {playlist_id} not found.");
        var updated = await yt.Playlists.Update(new Playlist
        {
            Id = playlist_id,
            Snippet = new PlaylistSnippet
            {
                Title = title ?? p.Snippet.Title,
                Description = description ?? p.Snippet.Description,
                DefaultLanguage = p.Snippet.DefaultLanguage,
            },
            Status = new PlaylistStatus { PrivacyStatus = privacy is null ? p.Status.PrivacyStatus : Fmt.Privacy(privacy) },
        }, "snippet,status").ExecuteAsync(ct);
        return $"Updated playlist {updated.Id} [{updated.Status.PrivacyStatus}] {updated.Snippet.Title}";
    }, ct);

    [McpServerTool(Name = "yt_delete_playlist", Destructive = true)]
    [Description("Delete a playlist (the videos themselves stay). Requires confirm=true. 50 quota units.")]
    public Task<string> DeletePlaylist(
        [Description("Playlist id.")] string playlist_id,
        [Description("Must be true.")] bool confirm = false,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        Fmt.RequireConfirm(confirm, $"playlist {playlist_id}");
        await yt.Playlists.Delete(playlist_id).ExecuteAsync(ct);
        return $"Deleted playlist {playlist_id}.";
    }, ct);

    [McpServerTool(Name = "yt_list_playlist_items", ReadOnly = true)]
    [Description("List the videos in a playlist in order: position, playlist item id (needed to move/remove), video id, title. 1 quota unit per 50.")]
    public Task<string> ListItems(
        [Description("Playlist id.")] string playlist_id,
        [Description("Maximum items (default 200).")] int max = 200,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var rows = new List<string>();
        string? page = null;
        do
        {
            var req = yt.PlaylistItems.List("snippet");
            req.PlaylistId = playlist_id;
            req.MaxResults = 50;
            req.PageToken = page;
            var res = await req.ExecuteAsync(ct);
            rows.AddRange(res.Items.Select(i => $"#{i.Snippet.Position,-4} item {i.Id}  video {i.Snippet.ResourceId.VideoId}  {i.Snippet.Title}"));
            page = res.NextPageToken;
        } while (page is not null && rows.Count < max);
        return rows.Count > 0 ? string.Join('\n', rows.Take(max)) : "Playlist is empty.";
    }, ct);

    [McpServerTool(Name = "yt_add_to_playlist")]
    [Description("Add a video to a playlist, at the end or at a 0-based position. 50 quota units.")]
    public Task<string> Add(
        [Description("Playlist id.")] string playlist_id,
        [Description("Video id.")] string video_id,
        [Description("0-based position (default: end). Only for manually sorted playlists.")] long? position = null,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var item = await yt.PlaylistItems.Insert(new PlaylistItem
        {
            Snippet = new PlaylistItemSnippet
            {
                PlaylistId = playlist_id,
                Position = position,
                ResourceId = new ResourceId { Kind = "youtube#video", VideoId = video_id },
            },
        }, "snippet").ExecuteAsync(ct);
        return $"Added \"{item.Snippet.Title}\" at #{item.Snippet.Position} (item {item.Id}).";
    }, ct);

    [McpServerTool(Name = "yt_move_playlist_item", Idempotent = true)]
    [Description("Move a playlist item to a new 0-based position. 51 quota units.")]
    public Task<string> Move(
        [Description("Playlist item id (from yt_list_playlist_items, not the video id).")] string playlist_item_id,
        [Description("New 0-based position.")] long position,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        var get = yt.PlaylistItems.List("snippet");
        get.Id = playlist_item_id;
        var i = (await get.ExecuteAsync(ct)).Items?.FirstOrDefault()
            ?? throw new McpException($"Playlist item {playlist_item_id} not found.");
        var item = await yt.PlaylistItems.Update(new PlaylistItem
        {
            Id = playlist_item_id,
            Snippet = new PlaylistItemSnippet
            {
                PlaylistId = i.Snippet.PlaylistId,
                ResourceId = i.Snippet.ResourceId,
                Position = position,
            },
        }, "snippet").ExecuteAsync(ct);
        return $"Moved \"{item.Snippet.Title}\" to #{item.Snippet.Position}.";
    }, ct);

    [McpServerTool(Name = "yt_remove_from_playlist", Destructive = true)]
    [Description("Remove an item from a playlist (the video itself stays). 50 quota units.")]
    public Task<string> Remove(
        [Description("Playlist item id (from yt_list_playlist_items, not the video id).")] string playlist_item_id,
        CancellationToken ct = default) => client.Run(async yt =>
    {
        await yt.PlaylistItems.Delete(playlist_item_id).ExecuteAsync(ct);
        return $"Removed playlist item {playlist_item_id}.";
    }, ct);
}
