# 07 — YouTube MCP

Manages one YouTube channel through the official **YouTube Data API v3** and
**YouTube Analytics API v2** (Google .NET client libraries), signed in with
OAuth 2.0 as the channel owner.

- Server name/version: `youtube-mcp` / `0.1.0`.
- Scopes: `youtube.force-ssl` (videos, playlists, captions, comments, live) and
  `yt-analytics.readonly` + `yt-analytics-monetary.readonly`.

## One-time setup

1. In [Google Cloud Console](https://console.cloud.google.com/) create a project
   and enable **YouTube Data API v3** and **YouTube Analytics API**.
2. *Google Auth Platform → Branding / Audience*: user type **External**, add
   your Google account as a **test user** (publishing status can stay
   *Testing*; then refresh tokens expire after 7 days — set it to
   *In production* (unverified is fine for personal use) to keep the sign-in).
3. *Clients → Create client → Desktop app*, download the JSON to
   `%USERPROFILE%\.youtube-mcp\client_secret.json` (or anywhere +
   `YOUTUBE_CLIENT_SECRET_FILE`).
4. Sign in once:
   `dotnet src/YouTube.Mcp/bin/Release/net10.0/YouTube.Mcp.dll auth`
   — the browser opens; pick the account / brand account that owns the
   channel. `auth --reset` forgets the stored sign-in and asks again.

The refresh token is stored in the token folder (Google `FileDataStore`) and
refreshed automatically. The server never opens a browser itself: without a
token every tool answers with the exact `auth` command to run.

## Configuration (env)

| Var | Default | Meaning |
|-----|---------|---------|
| `YOUTUBE_CLIENT_SECRET_FILE` | `%USERPROFILE%\.youtube-mcp\client_secret.json` | OAuth client (Desktop app) JSON |
| `YOUTUBE_TOKEN_DIR` | `%USERPROFILE%\.youtube-mcp` | where the refresh token is stored |

## Quota

The Data API has a default quota of **10,000 units/day** per Google Cloud
project (resets at midnight Pacific). Reads cost 1 unit, writes ~50, captions
50-450, an upload is the most expensive call. Each tool description states its
cost. The Analytics API has its own quota. A `quotaExceeded` error is reported
with a hint.

## Platform limits

- Videos uploaded by an **unaudited** API project are locked to *private*;
  publish them in YouTube Studio, or request the YouTube API audit.
- Custom thumbnails need a phone-verified channel.
- Not available in the API: channel name/handle, profile picture, channel links, home page layout, community posts, pinning comments, end screens,
  cards, monetisation and copyright settings.
- Live tools need live streaming enabled on the channel.

## Tool surface (44 tools)

| Area | Tools |
|------|-------|
| Channel | `yt_check`, `yt_get_channel`, `yt_update_channel {description?, keywords?, country?, default_language?, trailer_video_id?}`, `yt_set_banner`, `yt_set_watermark {timing?}`, `yt_remove_watermark`, `yt_list_categories` |
| Videos | `yt_list_videos {max?, title_contains?}`, `yt_get_video`, `yt_update_video {title?, description?, tags?, category_id?, privacy?, publish_at?, made_for_kids?, …}`, `yt_upload_video {file_path, title, …}` (resumable, MCP progress notifications), `yt_set_thumbnail`, `yt_delete_video {confirm}` |
| Captions | `yt_list_captions`, `yt_upload_caption` (new track or replace `caption_id`), `yt_download_caption {format?, translate_to?, save_to?}`, `yt_delete_caption {confirm}` |
| Playlists | `yt_list_playlists`, `yt_create_playlist`, `yt_update_playlist`, `yt_delete_playlist {confirm}`, `yt_list_playlist_items`, `yt_add_to_playlist`, `yt_move_playlist_item`, `yt_remove_from_playlist` |
| Comments | `yt_list_comments {video_id?, status?, search?}` (channel-wide or per video; moderation queue via `heldForReview`/`likelySpam`), `yt_reply_comment`, `yt_post_comment`, `yt_moderate_comments {comment_ids, status, ban_author?}`, `yt_delete_comment` |
| Analytics | `yt_analytics {start_date?, end_date?, metrics?, dimensions?, filters?, sort?, max_results?}` (generic report), `yt_top_videos`, `yt_retention` |
| Live | `yt_list_broadcasts`, `yt_create_broadcast` (optionally bound to a stream key), `yt_update_broadcast`, `yt_bind_broadcast`, `yt_transition_broadcast`, `yt_delete_broadcast {confirm}`, `yt_list_streams {show_key?}` (key hidden by default), `yt_live_chat {page_token?}`, `yt_send_chat`, `yt_delete_chat_message`, `yt_ban_chat_user {duration_s?}` |

Behaviour notes:

- Updates read the current resource and send back the merged
  `snippet`/`status`, because the API clears any omitted property.
- `publish_at` schedules a video (forces *private* until then); `"none"`
  clears the schedule; setting privacy to public/unlisted also clears it.
- Destructive tools that cannot be undone require `confirm=true`.
- Google API errors become MCP errors `YouTube API <status> (<reason>): <message>`
  with a hint for quota, missing scope and revoked sign-in.

## Relation to Obs.Mcp

`Obs.Mcp` uploads its recordings to YouTube as the last step of its pipeline.
Everything else on the channel (metadata, playlists, captions, comments,
analytics, live) belongs to this server.
