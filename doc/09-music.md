# 09 — Music MCP (Uppbeat media library)

Our own searchable library of the Uppbeat music and sound effects we have looked at, liked, downloaded and used in
videos, in SQL Server. It grows while we browse Uppbeat normally; nothing is collected up front.

- Server name/version: `music-mcp` / `0.1.0`. Project: [`src/Music.Mcp`](../src/Music.Mcp).
- Storage: SQL Server database `ROMULANSMEDIA` (created on first use): `Assets` (one row per track / sound effect),
  `AssetUses` (which video used what), `CollectLog`.
- Collector: `http://localhost:8766/` (this PC only), started by the MCP server or standalone with
  `Music.Mcp.dll serve` (`start-collector.cmd`). When several instances run, the first one owns the port and the others
  stay quiet.

## How data gets in (and what we don't do)

Uppbeat has no public API yet (register interest at uppbeat.io/api) and blocks scripts with a bot challenge
(`X-Vercel-Mitigated: challenge`, 429). Their terms forbid scripts/automations for downloads (§6.3). So:

* **Browser extension** (`browser-extension/`, Edge/Chrome, load unpacked): while Dragon Ace browses Uppbeat, it reads
  the tracks and sound effects the page shows (title, artist, tags, length, image; on a track page also moods/genre and
  the exact length; the preview address of whatever is played) and posts them to the collector. Batches wait in the
  extension when the collector is off. Badge: number of new items, `wait` when the collector isn't running.
* **Copilot in a session**: `music_collect_script` returns the same reader (`uppbeat-extract.js`); Copilot runs it in
  the built-in browser on the Uppbeat page it has open and saves the result with `music_collect`.
* Both: **normal browsing pace, a handful of pages per search, never a mass crawl, never around the bot challenge,
  never downloads** (Dragon Ace downloads himself). The reader only reads what the page already shows.
* Page context becomes tags too: category path (`sci fi`, `superhero`), collection, search words, filters
  (`moderate`).

## Licence in short (Uppbeat Basic License, Creator plan; checked 2026-12-13)

Music and sound effects: videos, audio, online games/applications; on YouTube & co, our own websites and web apps/games
we publish ourselves. One download per piece of material. Never: redistribute the raw files, paid ads, TV/radio/cinema/
VOD, work for others, Content ID claims, **AI training on the files or their metadata** (this library only searches the
metadata). Full rules and how we apply them: Romulans `.github/skills/video-production/SKILL.md` "Uppbeat licence".
`music_use` also records site tools that use a sound (name the tool as the "video").

## Configuration (env)

| Var | Default | Meaning |
|-----|---------|---------|
| `MUSIC_DB_CONNECTION` | `Server=DRAGON-DB;Database=ROMULANSMEDIA;Integrated Security=true;TrustServerCertificate=true` | database (created if missing; needs dbcreator the first time) |
| `MUSIC_COLLECT_PORT` | `8766` | collector + listening page (the extension posts to `http://localhost:8766/collect`) |
| `MUSIC_DIR` | `%USERPROFILE%\Videos\Music` | where downloaded tracks are kept (`music_scan_downloads`) |

## Tools (10)

| Tool | What |
|------|------|
| `music_search` | words over title, artist, tags, description and notes; kind, length, ★, downloaded, unused; returns lines + a listening link |
| `music_get` | one item: links, preview, tags, ★/rating, notes, file, credit, where used |
| `music_set` | ★ liked, rating 1–5, notes, **credit text** (from Uppbeat's download window; required in descriptions on the free plan), downloaded file |
| `music_scan_downloads` | links audio files in the music folder to items by Uppbeat's file names (`<title>-<artist>-…`, = preview name without `STREAMING-`) |
| `music_use` / `music_credits` | record that an item is in a video / the credit lines for its description (warns when a credit is missing) |
| `music_listen` | address of the listening page (`/listen?q=…`): play previews, ★, rate; changes save straight into the library |
| `music_collect_script` / `music_collect` | Copilot's browsing: get the reader, save its result |
| `music_stats` | totals, last collections, collector state |

Collector endpoints: `POST /collect`, `POST /rate` (both need header `X-Collector: romulans`, so other web pages can't
write), `GET /listen`, `GET /status`.

## Install the extension (once)

Edge → `edge://extensions` → **Developer mode** on → **Load unpacked** → `src\Music.Mcp\browser-extension`. Browse
Uppbeat; the toolbar badge counts new items.

## Live validation (2026-12-13)

Database created on DRAGON-DB; real sound-effect and music pages read in the browser (18 items from one page incl. the
preview of the played one); collect (403 without the header), search, set, use, credits, listening page checked.
Found while testing: the player shows the title twice (two `<p>` in the link) → the reader takes the first.
