# 10 — Studio MCP (Romulans Studio footage library)

Copilot's access to the footage library of **Romulans Studio**, the WPF app in the Romulans repo
(`tools/Studio`, user guide `docs/studio.md` there). Dragon Ace marks *pieces* (start–end + description) in his
videos (own recordings, CIG videos, screenshots); Copilot searches them to pick shots for a video, and can propose
new pieces that stay **suggested** until he accepts them in the app.

- Server name: `studio-mcp`. Project: [`src/Studio.Mcp`](../src/Studio.Mcp); it references
  `Romulans/tools/Studio/Romulans.Studio.Core` (same library code as the app, so both always agree).
- Storage: SQL Server database `ROMULANSMEDIA`, schema `studio` (migrations run by the app or the first tool call).
  Media files stay where they are (storage folders, default `E:\RomulansMedia`); thumbnails, exports and the Whisper
  model live in `%LOCALAPPDATA%\RomulansStudio` (Whisper model shared with Obs.Mcp in `%LOCALAPPDATA%\obs-mcp\whisper`).
- Needs `ffmpeg`/`ffprobe` (`winget install Gyan.FFmpeg`).

## Rules for Copilot

* Only Dragon Ace accepts or rejects pieces; Copilot only **suggests** (`studio_suggest_piece`).
* Use existing names (`studio_vocabulary`) for ships, places and actions, so search keeps working.
* Pick start/end on scene changes or transcript lines, and look at the frames (`studio_frames`) before suggesting.

## Configuration (env)

| Var | Default | Meaning |
|-----|---------|---------|
| `STUDIO_DB_CONNECTION` | `Server=DRAGON-DB;Database=ROMULANSMEDIA;Integrated Security=true;TrustServerCertificate=true` | database |
| `STUDIO_DATA_DIR` | `%LOCALAPPDATA%\RomulansStudio` | thumbnails, exports, renders |

## Tools (32)

| Tool | What |
|------|------|
| `studio_stats` | overview: storage folders, files per kind/source, pieces, transcripts/scene detection done |
| `studio_scan` | import new files from the storage folders (moved/renamed files keep their pieces) |
| `studio_media_list` | list files (filters: words, source, kind, unmarked only) |
| `studio_media` | one file: info, pieces, scene changes, optionally the transcript |
| `studio_search` | find shots/pieces: by meaning (what they look like, image fingerprints) + words; filters ship/place/action/source/patch/quality/HUD/sound/status; checked before automatic; also where the words are spoken |
| `studio_piece` | one piece in detail incl. file path |
| `studio_suggest_piece` | propose a piece (saved as suggested) |
| `studio_frames` | contact sheet of a piece or time range (returns the image) |
| `studio_export_piece` | cut a piece to MP4 (H.264/AAC) |
| `studio_transcribe` | Whisper transcript on this PC |
| `studio_detect_scenes` | scene changes (good start/end points) |
| `studio_vocabulary` | names already used per field, most used first |
| `studio_open` | open the app at a file/time/piece for Dragon Ace |
| `studio_story_create` | new video storyboard: title, series, scenes (what is said + what should be seen); ~10 candidate shots per scene |
| `studio_story` | a storyboard with scenes, chosen shots and candidates (or the list of videos) |
| `studio_story_scene` | change a scene, other candidates (other words / more like a shot), add/delete scenes, "record myself" |
| `studio_story_open` | open the storyboard in the app for Dragon Ace to choose |
| `studio_auto_status` | the automation (scheduled task: analyzer always, CIG sync daily): running, paused and why, hours, check time |
| `studio_auto_settings` | pause/resume by hand, allowed hours, daily CIG check time, programs that pause it (default StarCitizen) |
| `studio_analyze_status` | automatic shots: analyzer running, videos done/open/failed, shots per type and status, log |
| `studio_analyze_start` | start the analyzer in its own background process (cuts, fingerprints, types, transcripts, AI descriptions) |
| `studio_analyze_stop` | stop it after the current video |
| `studio_redescribe` | describe given shots again with the current method (more frames, game terms, on-screen text); shows old and new |
| `studio_analyze_again` | queue failed videos or one video again (its automatic shots are redone, checked pieces stay) |
| `cig_status` | CIG sync progress per category, running or not, free space, last log lines |
| `cig_sync_start` | start the CIG sync in its own background process (list → ship pictures/Fankit → all new videos) |
| `cig_sync_stop` | stop the sync after the current video |
| `studio_statements` | what CIG said about a topic (statements from transcripts: quote, kind, speaker, date, video, second) |
| `studio_people` / `studio_person` | people who talk in the footage (named from CIG's captions) / set a name by hand |
| `studio_transcripts` | search what is SAID: transcript passages by words (full-text, word forms, phrases), by meaning, or both; filters video, years, a ship/item/place named in it |
| `studio_entity` | one ship / item / place: where it is said (line, video, second), CIG's statements about it, the shots where the recognition model saw it (checked tags first) |

Knowledge tables and how they are filled: Romulans `docs/studio.md` "Knowledge".

## Automation

Windows scheduled task "Romulans Studio automation" (Romulans `tools/Studio/install-automation.ps1`) runs
`Studio.Mcp.dll auto` at login and hourly: the analyzer all the time (scans every 10 min) and the CIG sync daily. Pauses
while Star Citizen runs, outside the allowed hours, or by hand. Details: Romulans `docs/studio.md` "Automation".

## Automatic shots

The analyzer cuts every video into shots (status `auto`), fingerprints them (SigLIP worker `tools/Studio/ai`, GPU), sorts out
talking heads/titles/slides, takes YouTube subtitles or Whisper, and describes gameplay shots with Qwen2.5-VL (Ollama).
Copilot finds them with `studio_search` (by meaning by default); Dragon Ace checks them in the app (Check shots).
Command line: `dotnet Studio.Mcp.dll analyze [--max N] [--once]`. Details: Romulans `docs/studio.md` "Automatic shots".

## CIG sync

Copy of CIG's YouTube channel + RSI ship pictures + Fankit into the CIG storage folders (`\\Dragon-nas\cig1`, `cig2`),
quality per category, resumable (table `studio.CigVideos`). Command line: `dotnet Studio.Mcp.dll cig-sync [--max N]
[--no-list] [--no-images]`. Needs `yt-dlp` and `deno` (winget). Details: Romulans `docs/studio.md` "CIG sync".
