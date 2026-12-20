# 11 — Plex MCP

Talks to a Plex Media Server over its HTTP API (`http://<host>:32400`), JSON via
`Accept: application/json`, authenticated with the `X-Plex-Token` header. Built
for managing a TV-series library of local videos with local assets
(`poster.jpg` / `background.jpg` per show, `<video>.jpg` per episode): scans,
metadata refreshes, posters, titles, library settings.

- Server name/version: `plex-mcp` / `0.1.0`.

## Configuration (env)

| Var | Default | Meaning |
|-----|---------|---------|
| `PLEX_URL` | `http://dragon-nas:32400` | server base URL |
| `PLEX_TOKEN_FILE` | — | path to a file holding the X-Plex-Token (preferred) |
| `PLEX_TOKEN` | — | inline token (fallback) |
| `PLEX_TIMEOUT_MS` | 15000 | per-request timeout (uploads: 120 s) |

The token is read **on every call**, not at startup: the server starts without
one (`plex_server_info` still works — `GET /identity` needs no token), and a
token pasted into the file works without restarting. A file whose content
starts with `<` counts as a placeholder (no token). Missing token → every
authenticated tool answers with how to set it.

### Getting the token

Plex's own guide: <https://support.plex.tv/articles/204059436-finding-an-authentication-token-x-plex-token/>.
Short version: sign in to Plex Web as the server owner → open any item → `⋯` →
**Get Info** → **View XML** → in the address bar of the XML tab copy the value
after `X-Plex-Token=` (up to the next `&`, if any). Paste only that value into
the token file (one line). Signing out of all devices in Plex invalidates it.

## Client (`PlexClient`)

`JsonHttpClient` with `Accept: application/json`, `X-Plex-Product`,
`X-Plex-Client-Identifier`; token header added per request. Non-2xx → MCP error
`HTTP <status>` (401 adds a "check the token" hint); unreachable host → "check
PLEX_URL". Responses are unwrapped to `MediaContainer`.

Endpoints used:
- `GET /identity` (no token), `GET /` — server info
- `GET /activities` — running tasks with progress
- `GET /library/sections`, `GET /library/sections/{id}/prefs`,
  `PUT /library/sections/{id}?agent=…&prefs[x]=y` — libraries and their settings
- `GET /system/agents/{agent}/config/{type}` — legacy/personal-media agent contributor order (Local Media Assets)
- `GET /library/sections/{id}/refresh[?path=…][&force=1]` — scan (partial with `path`)
- `PUT /library/metadata/{id}/refresh?force=1` — refresh one item
- `GET /library/sections/{id}/all?type=N`, `/library/metadata/{id}/children|allLeaves` — listing (paged)
- `GET /hubs/search?query=…[&sectionId=…]` — search
- `GET /library/metadata/{id}` — details incl. `Media/Part.file`
- `GET|POST /library/metadata/{id}/posters|arts` (`?url=` or image body), `PUT …/poster|art?url=` — images
- `PUT /library/sections/{id}/all?type=N&id=…&title.value=…&title.locked=1` — edit + lock fields
- `PUT /library/sections/{id}/emptyTrash`, `PUT /library/optimize?async=1`, `PUT /library/clean/bundles?async=1`

## Tool surface (16 tools)

Section arguments take the id or the title (`"Star Citizen"`). Tools marked
**WRITE** change the server; none delete media files.

| Tool | Behaviour |
|------|-----------|
| `plex_server_info` | address, machine id, version, claimed; with a token also name, platform, Plex Pass and the libraries |
| `plex_activities` | running activities (scan, refresh, optimise…) with progress, plus sections still scanning |
| `plex_libraries` | every section: id, title, type, agent, scanner, language, locations, scanning, local-assets setting |
| `plex_library_settings {section}` | all advanced settings (id, value, default, type, allowed values; local-assets ones marked) and, for non-`tv.plex.agents.*` agents, the agent's contributor order (Local Media Assets) |
| `plex_library_set {section, settings}` | **WRITE** — set prefs `{"id": value}` (booleans → 1/0); unknown ids refused; agent and folders kept; reports old → new |
| `plex_scan {section, path?, force_metadata?}` | **WRITE** — scan a section or one folder. `path` may be a server path or a share path (`\\Dragon-nas\CIG\CIG videos\<show>`), mapped onto the section location containing that share folder |
| `plex_refresh {rating_key, force=true}` | **WRITE** — refresh one item's metadata (re-reads local assets) |
| `plex_list_items {section? \| parent?, leaves?, kind?, filter?, start, size}` | shows/movies of a section (or `kind` season/episode), children of a show/season, or all episodes (`leaves`); ratingKey, type, index, title, poster/art set, counts |
| `plex_search {query, section?, limit}` | hub search, grouped by type, with show/season context |
| `plex_item {rating_key, raw?}` | details: titles, sort title, summary, section, parents, poster/art, locked fields, folders and media file paths; `raw` = full JSON |
| `plex_images {rating_key, kind}` | available posters/arts with provider and the selected one |
| `plex_set_image {rating_key, source, kind, lock=true}` | **WRITE** — poster/art from an http(s) URL, a local file (uploaded) or an existing image key; locks the field |
| `plex_edit {rating_key, title?, sort_title?, summary?, lock=true}` | **WRITE** — edit and lock fields |
| `plex_empty_trash {section}` | **WRITE** — remove entries whose files are gone (files untouched) |
| `plex_maintenance {action}` | **WRITE** — `optimize` (database) or `clean_bundles` (unused metadata) |
| `plex_request {path, method, query?, body?, allow_write}` | escape hatch for any API path. PUT/POST/DELETE need `allow_write=true` and are reported as `WRITE`; DELETE under `library/metadata`, `library/parts`, `library/media`, `library/sections` is refused |

## Out of scope / safety

- No tool deletes media, media parts or library sections (also blocked in `plex_request`).
- Creating libraries or changing their folders/agent: use `plex_request`
  (`PUT library/sections/{id}?agent=…&location=…`) deliberately; not wrapped.

## Live validation

`tests/Mcp.Validate` against the real server (2026-12-20): tool list (16),
`plex_server_info` without a token (identity of `dragon-nas:32400`, Plex
1.43.4), clear "no token" error on authenticated tools, `plex_request` refusing
an unconfirmed PUT and a DELETE on `library/sections`.
