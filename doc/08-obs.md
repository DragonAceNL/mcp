# 08 — OBS MCP (record → edit → publish YouTube clips)

Turns OBS Studio + ffmpeg into a clip pipeline Copilot can drive: control OBS while
playing ("save that", "mark this"), look at and analyse recordings, edit them into
YouTube videos and Shorts, transcribe speech locally, and upload the result.

- Server name/version: `obs-mcp` / `0.1.0`. Project: [`src/Obs.Mcp`](../src/Obs.Mcp).
- **OBS**: own obs-websocket **v5** client (OBS 28+; tested on OBS 33 / websocket 5.7): Hello → Identify
  (SHA-256 challenge auth) → requests; events `RecordStateChanged` / `ReplayBufferSaved` are
  received by a background watcher that reconnects every 5 s while OBS runs.
- **Editing**: `ffmpeg`/`ffprobe` started with argument lists (never a shell). H.264 uses **NVENC**
  when the GPU can (probed once), else libx264. Long jobs send MCP progress notifications and
  stop ffmpeg when the call is cancelled.
- **Speech-to-text**: [Whisper.net](https://github.com/sandrohanea/whisper.net) (whisper.cpp) in-process,
  Vulkan GPU runtime with CPU fallback. The model is downloaded on first use.
- **Upload**: YouTube Data API v3 using the **sign-in of [YouTube.Mcp](07-youtube.md)** (same OAuth
  client file, token folder and user key). Channel management stays in YouTube.Mcp.

## Setup

1. OBS → *Tools → WebSocket Server Settings* → **Enable WebSocket server** (port 4455) and
   *Show Connect Info* → put the password in a file (e.g. `~/.ssh/obs_ws_pw.txt`).
2. ffmpeg on PATH (`winget install Gyan.FFmpeg`); the server also finds the winget package
   folder itself, so a new shell is not needed.
3. For "save the last N seconds": OBS *Settings → Output → Replay Buffer → Enable* (then restart OBS).
4. Optional upload: sign in once with YouTube.Mcp (`YouTube.Mcp.dll auth`, see [07](07-youtube.md)).

## Configuration (env)

| Var | Default | Meaning |
|-----|---------|---------|
| `OBS_HOST` / `OBS_PORT` | `localhost` / `4455` | obs-websocket endpoint |
| `OBS_PASSWORD` / `OBS_PASSWORD_FILE` | – | websocket password |
| `FFMPEG_PATH` / `FFPROBE_PATH` | PATH, then winget `*FFmpeg*` package | tools |
| `OBS_CLIP_DIR` | `Videos` | recordings folder when OBS isn't running |
| `OBS_MCP_DATA_DIR` | `%LOCALAPPDATA%\obs-mcp` | pending markers, whisper models |
| `WHISPER_MODEL` | `LargeV3Turbo` (~1.6 GB) | any `GgmlType`: `Tiny`, `Base`, `Small`, `Medium`, `LargeV3`… |
| `WHISPER_MODEL_DIR` | `<data>\whisper` | model cache |
| `YOUTUBE_CLIENT_SECRET_FILE` / `YOUTUBE_TOKEN_DIR` | `~/.youtube-mcp\…` | shared with YouTube.Mcp |

## Tool surface (36 tools)

| Area | Tools |
|------|-------|
| OBS live | `obs_status`, `obs_record {start\|stop\|toggle\|pause\|resume\|split\|status}` (start/stop wait until OBS is really recording/finished; stop returns the file), `obs_replay_buffer {start\|stop\|save\|status}` (save returns the clip path), `obs_mark {label, back_seconds?}`, `obs_scenes {scene?, preview?}`, `obs_sources {scene?, source?, visible?}`, `obs_audio {input?, muted?, volume_db?}`, `obs_filters`, `obs_screenshot` (returns the image), `obs_profiles`, `obs_record_folder`, `obs_hotkeys`, `obs_stream`, `obs_request` (any v5 request) |
| Look & analyse | `clip_recordings`, `clip_probe` (all OBS audio tracks), `clip_markers` (+ YouTube chapter lines), `clip_frames` (contact sheet image with timestamps), `clip_silences`, `clip_scenes`, `clip_find_highlights` (loudness peaks + markers + scene changes + excited speech from the transcript), `clip_transcribe` (writes `.srt` + `.transcript.txt`) |
| Edit | `clip_trim` (accurate re-encode or `fast` stream copy), `clip_assemble` (parts of one or more files, optional `xfade` crossfades), `clip_remove_silence` (jump cuts), `clip_short` (1080×1920: `blur`/`crop`/`fit`/`facecam`, title, burned captions), `clip_audio` (pick/mix tracks, denoise, music with side-chain ducking, loudnorm −14 LUFS, mute), `clip_speed`, `clip_fade`, `clip_text`, `clip_overlay`, `clip_subtitles`, `clip_thumbnail` (1280×720 JPG, returns the image), `clip_export_youtube` (h264/hevc/av1, optional upscale, AAC 384k, faststart), `clip_ffmpeg` (raw arguments) |
| Publish | `clip_upload_youtube` (resumable with progress; thumbnail, captions, playlist, schedule) |

Conventions:

- Times accept seconds (`95.5`) or `[hh:]mm:ss[.ms]`.
- Outputs are written next to the input as `<name>.<step>.mp4` (`.trim`, `.edit`, `.short`, `.jumpcut`,
  `.youtube`…), numbered when the name exists; an output never overwrites an input.
- `audio_track` / `tracks` count from 0 (= OBS *Track 1*). Record your mic on its own OBS track to get
  cleaner transcripts and silence detection.
- Filter files (fonts, text, subtitles, filter graphs) are copied into a temp work folder that is
  ffmpeg's working directory, so paths with spaces/colons never need filter escaping. Text is read
  from files with `expansion=none`, so `%`, `:` and quotes in titles are literal.

## Markers

`obs_mark` stores `{Seconds, Label, Utc}` (recording time from `GetRecordStatus.outputDuration`) in
`<recording name>.markers.json` next to the video — same base name, so it still matches after OBS remuxes
`.mkv` to `.mp4`. Marks set before the output path is known are kept in `<data>\markers-pending.json`
and written when OBS reports the recording stopped. With *Hybrid MP4* recording, OBS also gets a real
chapter (`CreateRecordChapter`).

## Platform limits

- obs-websocket applies Output settings changed through `SetProfileParameter` only after an OBS restart.
- YouTube: unaudited API projects upload as *private* only; custom thumbnails need a phone-verified
  channel; Shorts are vertical and ≤ 3 minutes.

## Live validation (2026-12-13)

Validated with `tests/Mcp.Validate` against OBS 33.0.3 and generated media (60 fps 1080p with two
audio tracks, silences, a loud burst, a marker; TTS speech): every tool returned success; record start →
mark → stop → `.markers.json`, replay buffer save, and Whisper (Vulkan) transcripts checked. Visual
checks of Short layouts, captions, text, overlay and thumbnail. Found and fixed during testing:
`StartRecord`/`StopRecord` return before the output changes state (a mark or restart right after
failed) — start/stop now wait for it. With Hybrid MP4, `GetRecordStatus.outputActive` stays false for the first seconds of a recording; `obs_record stop` therefore calls `StopRecord` directly (501 = not recording) and `status` trusts the start event.
