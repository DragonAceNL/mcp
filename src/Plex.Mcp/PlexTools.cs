using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Mcp.Common.Net;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Plex.Mcp;

[McpServerToolType]
public sealed class PlexTools(PlexClient plex)
{
    // ---------- server ----------

    [McpServerTool(Name = "plex_server_info")]
    [Description("Check the Plex server: address, name, version, platform, claimed state (GET /identity works without a token), plus server details and libraries when a token is set.")]
    public async Task<string> ServerInfo(CancellationToken ct = default)
    {
        var id = await plex.GetAsync("identity", auth: false, ct: ct);
        var sb = new StringBuilder();
        sb.AppendLine($"Server:    {plex.BaseUrl}");
        sb.AppendLine($"Machine:   {S(id, "machineIdentifier")}");
        sb.AppendLine($"Version:   {S(id, "version")}");
        sb.AppendLine($"Claimed:   {S(id, "claimed")}");
        if (plex.TryToken() is null)
        {
            sb.AppendLine("Token:     not set — " + PlexClient.TokenHelp);
            return sb.ToString().TrimEnd();
        }
        var root = await plex.GetAsync("", ct: ct);
        sb.AppendLine($"Name:      {S(root, "friendlyName")}");
        sb.AppendLine($"Platform:  {S(root, "platform")} {S(root, "platformVersion")}");
        sb.AppendLine($"Plex Pass: {S(root, "myPlexSubscription")}  myPlex user: {S(root, "myPlexUsername")}");
        sb.AppendLine($"Activities running: {S(root, "backgroundProcessing")}");
        var libs = await plex.GetAsync("library/sections", ct: ct);
        foreach (var d in A(libs, "Directory"))
            sb.AppendLine($"  [{S(d, "key")}] {S(d, "title")} ({S(d, "type")}){(B(d, "refreshing") ? " — scanning" : "")}");
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "plex_activities")]
    [Description("Running server activities (library scans, metadata refreshes, optimise, bundle clean…) with progress — use to follow a scan started with plex_scan.")]
    public async Task<string> Activities(CancellationToken ct = default)
    {
        var mc = await plex.GetAsync("activities", ct: ct);
        var lines = A(mc, "Activity").Select(a =>
        {
            var section = a.TryGetProperty("Context", out var c) ? S(c, "librarySectionID") : "";
            return $"{S(a, "type")}: {S(a, "title")} — {S(a, "subtitle")}  {S(a, "progress")}%{(section is "" or "?" ? "" : $"  section {section}")}  uuid={S(a, "uuid")}";
        }).ToList();
        var libs = await plex.GetAsync("library/sections", ct: ct);
        foreach (var d in A(libs, "Directory").Where(d => B(d, "refreshing")))
            lines.Add($"library [{S(d, "key")}] {S(d, "title")} is scanning");
        return lines.Count > 0 ? string.Join('\n', lines) : "No activities running.";
    }

    // ---------- libraries ----------

    [McpServerTool(Name = "plex_libraries")]
    [Description("List library sections: id, title, type, agent, scanner, language, folder locations, scanning state, and the local-assets setting (from the section's advanced settings).")]
    public async Task<string> Libraries(CancellationToken ct = default)
    {
        var mc = await plex.GetAsync("library/sections", ct: ct);
        var sb = new StringBuilder();
        foreach (var d in A(mc, "Directory"))
        {
            var key = S(d, "key");
            sb.AppendLine($"[{key}] {S(d, "title")}  type={S(d, "type")}  agent={S(d, "agent")}  scanner={S(d, "scanner")}  language={S(d, "language")}{(B(d, "refreshing") ? "  (scanning)" : "")}");
            foreach (var l in A(d, "Location"))
                sb.AppendLine($"    location: {S(l, "path")}");
            sb.AppendLine($"    local assets: {await LocalAssetsAsync(key, S(d, "agent"), S(d, "type"), ct)}");
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : "No libraries.";
    }

    private async Task<string> LocalAssetsAsync(string key, string agent, string type, CancellationToken ct)
    {
        try
        {
            var prefs = await plex.GetAsync($"library/sections/{key}/prefs", ct: ct);
            var hits = A(prefs, "Setting").Where(IsLocalAssetSetting).Select(s => $"{S(s, "id")}={S(s, "value")}").ToList();
            if (hits.Count > 0) return string.Join(", ", hits);
            if (!agent.StartsWith("tv.plex.agents.", StringComparison.Ordinal))
                return $"set by the agent order of '{agent}' (see plex_library_settings)";
            return "no local-assets setting found";
        }
        catch (McpException e)
        {
            return "unknown (" + e.Message + ")";
        }
    }

    private static bool IsLocalAssetSetting(JsonElement s)
    {
        var text = (S(s, "id") + " " + S(s, "label")).ToLowerInvariant();
        return text.Contains("local") && (text.Contains("asset") || text.Contains("media"));
    }

    [McpServerTool(Name = "plex_library_settings")]
    [Description("A library section's advanced settings (prefs: id, label, current value, default, allowed values) and, for non-Plex (legacy/personal-media) agents, the agent's contributor order — shows what decides whether local assets (poster.jpg, background.jpg, <video>.jpg next to the files) are used.")]
    public async Task<string> LibrarySettings(
        [Description("Library section id or title, e.g. \"3\" or \"Star Citizen\".")] string section,
        CancellationToken ct = default)
    {
        var d = await ResolveSectionAsync(section, ct);
        var key = S(d, "key");
        var agent = S(d, "agent");
        var sb = new StringBuilder();
        sb.AppendLine($"[{key}] {S(d, "title")}  type={S(d, "type")}  agent={agent}  scanner={S(d, "scanner")}  language={S(d, "language")}");
        foreach (var l in A(d, "Location")) sb.AppendLine($"  location: {S(l, "path")}");
        sb.AppendLine("Settings (change with plex_library_set):");
        var prefs = await plex.GetAsync($"library/sections/{key}/prefs", ct: ct);
        foreach (var s in A(prefs, "Setting"))
        {
            var mark = IsLocalAssetSetting(s) ? "  ← local assets" : "";
            var allowed = S(s, "enumValues");
            sb.AppendLine($"  {S(s, "id")} = {S(s, "value")}  (default {S(s, "default")}, {S(s, "type")}) — {S(s, "label")}{(allowed is "" or "?" ? "" : $"  [{allowed}]")}{mark}");
        }
        if (!agent.StartsWith("tv.plex.agents.", StringComparison.Ordinal))
        {
            sb.AppendLine($"Agent '{agent}' contributors (order + enabled; \"Local Media Assets\" must be enabled for local posters/art):");
            try
            {
                var cfg = await plex.GetAsync($"system/agents/{Uri.EscapeDataString(agent)}/config/{PlexPaths.TypeNumber(S(d, "type"))}", ct: ct);
                var any = false;
                foreach (var a in AllObjects(cfg))
                {
                    any = true;
                    sb.AppendLine($"  {Scalars(a)}");
                }
                if (!any) sb.AppendLine("  (no contributors listed)");
            }
            catch (McpException e)
            {
                sb.AppendLine($"  (could not read: {e.Message})");
            }
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "plex_library_set")]
    [Description("WRITE: change a library section's advanced settings (prefs), e.g. {\"useLocalAssets\":\"1\"}. Ids and allowed values come from plex_library_settings; unknown ids are refused. Keeps the agent and folders as they are.")]
    public async Task<string> LibrarySet(
        [Description("Library section id or title.")] string section,
        [Description("Settings to change as {\"id\": value}, e.g. {\"useLocalAssets\":\"1\",\"episodeSort\":\"-1\"}.")] JsonElement settings,
        CancellationToken ct = default)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.EnumerateObject().Any())
            throw new McpException("settings must be a non-empty object of {\"id\": value}.");
        var d = await ResolveSectionAsync(section, ct);
        var key = S(d, "key");
        var prefs = await plex.GetAsync($"library/sections/{key}/prefs", ct: ct);
        var known = A(prefs, "Setting").ToDictionary(s => S(s, "id"), s => S(s, "value"), StringComparer.Ordinal);
        var query = new List<(string, string?)> { ("agent", S(d, "agent")) };
        var changes = new List<string>();
        foreach (var p in settings.EnumerateObject())
        {
            if (!known.TryGetValue(p.Name, out var old))
                throw new McpException($"Unknown setting '{p.Name}' for section {key}. Known: {string.Join(", ", known.Keys)}.");
            var v = p.Value.ValueKind switch
            {
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                JsonValueKind.String => p.Value.GetString() ?? "",
                _ => p.Value.ToString(),
            };
            query.Add(($"prefs[{p.Name}]", v));
            changes.Add($"{p.Name}: {old} → {v}");
        }
        await plex.PutAsync(PlexClient.Url($"library/sections/{key}", query.ToArray()), ct);
        var after = await plex.GetAsync($"library/sections/{key}/prefs", ct: ct);
        var now = A(after, "Setting").ToDictionary(s => S(s, "id"), s => S(s, "value"), StringComparer.Ordinal);
        return $"Section [{key}] {S(d, "title")} updated:\n" + string.Join('\n', changes.Select(c => "  " + c)) +
               "\nNow: " + string.Join(", ", settings.EnumerateObject().Select(p => $"{p.Name}={now.GetValueOrDefault(p.Name, "?")}"));
    }

    [McpServerTool(Name = "plex_scan")]
    [Description("WRITE: scan a library for new/changed files — the whole section, or one folder (partial scan). The folder may be a server path or a Windows share path like \\\\Dragon-nas\\CIG\\CIG videos\\<show>, which is mapped onto the section's location. force_metadata=true also refreshes all metadata of the section (slow). Follow progress with plex_activities.")]
    public async Task<string> Scan(
        [Description("Library section id or title.")] string section,
        [Description("Optional folder to scan only (server path, or \\\\host\\share\\… path).")] string? path = null,
        [Description("Also refresh all metadata of the section (default false).")] bool force_metadata = false,
        CancellationToken ct = default)
    {
        var d = await ResolveSectionAsync(section, ct);
        var key = S(d, "key");
        string? serverPath = path is null ? null : PlexPaths.ToServerPath(path, A(d, "Location").Select(l => S(l, "path")).ToList());
        await plex.SendAsync(HttpMethod.Get, PlexClient.Url($"library/sections/{key}/refresh",
            ("path", serverPath), ("force", force_metadata ? "1" : null)), ct: ct);
        return $"Scan started for [{key}] {S(d, "title")}{(serverPath is null ? "" : $", folder {serverPath}")}{(force_metadata ? ", with full metadata refresh" : "")}. Follow it with plex_activities.";
    }

    [McpServerTool(Name = "plex_refresh")]
    [Description("WRITE: refresh the metadata of one item (show, season, episode, movie) — re-reads local assets (poster.jpg, background.jpg, <video>.jpg) and agent data. force=true (default) also replaces existing images/fields that are not locked.")]
    public async Task<string> Refresh(
        [Description("ratingKey of the item.")] string rating_key,
        [Description("Force refresh (default true).")] bool force = true,
        CancellationToken ct = default)
    {
        var rk = RatingKey(rating_key);
        await plex.PutAsync(PlexClient.Url($"library/metadata/{rk}/refresh", ("force", force ? "1" : "0")), ct);
        return $"Metadata refresh started for {rk}{(force ? " (forced)" : "")}. Follow it with plex_activities.";
    }

    [McpServerTool(Name = "plex_empty_trash")]
    [Description("WRITE: empty a library's trash — removes Plex entries whose files are gone. Never deletes media files.")]
    public async Task<string> EmptyTrash(
        [Description("Library section id or title.")] string section,
        CancellationToken ct = default)
    {
        var d = await ResolveSectionAsync(section, ct);
        await plex.PutAsync($"library/sections/{S(d, "key")}/emptyTrash", ct);
        return $"Trash emptied for [{S(d, "key")}] {S(d, "title")}.";
    }

    [McpServerTool(Name = "plex_maintenance")]
    [Description("WRITE: server maintenance: \"optimize\" (optimise the database) or \"clean_bundles\" (delete unused metadata bundles, e.g. old posters). Runs in the background; follow with plex_activities.")]
    public async Task<string> Maintenance(
        [Description("optimize | clean_bundles")] string action,
        CancellationToken ct = default)
    {
        var path = action.ToLowerInvariant() switch
        {
            "optimize" or "optimise" => "library/optimize?async=1",
            "clean_bundles" or "clean" => "library/clean/bundles?async=1",
            _ => throw new McpException("action must be optimize or clean_bundles"),
        };
        await plex.PutAsync(path, ct);
        return $"{action} started. Follow it with plex_activities.";
    }

    // ---------- items ----------

    [McpServerTool(Name = "plex_list_items")]
    [Description("List items: the shows/movies of a section (or seasons/episodes of a whole section with kind), or the children of an item (show → seasons, season → episodes), or all episodes of a show (leaves=true). Each line: ratingKey, type, index, title, whether a poster (thumb) and art are set, child/leaf counts. Paged with start/size.")]
    public async Task<string> ListItems(
        [Description("Library section id or title (when no parent is given).")] string? section = null,
        [Description("ratingKey of a show or season: list its children.")] string? parent = null,
        [Description("With parent: list all episodes under it (allLeaves) instead of the direct children.")] bool leaves = false,
        [Description("With section: show | season | episode | movie … (default: the section's own type).")] string? kind = null,
        [Description("Case-insensitive title filter (applied on this page).")] string? filter = null,
        [Description("Paging start (default 0).")] int start = 0,
        [Description("Page size (default 100, max 1000).")] int size = 100,
        CancellationToken ct = default)
    {
        size = Math.Clamp(size, 1, 1000);
        string path;
        if (parent is not null)
            path = $"library/metadata/{RatingKey(parent)}/{(leaves ? "allLeaves" : "children")}";
        else if (section is not null)
        {
            var d = await ResolveSectionAsync(section, ct);
            path = PlexClient.Url($"library/sections/{S(d, "key")}/all", ("type", PlexPaths.TypeNumber(kind ?? S(d, "type")).ToString()));
        }
        else throw new McpException("Give a section or a parent ratingKey.");
        var mc = await plex.GetAsync(PlexClient.Url(path,
            ("X-Plex-Container-Start", start.ToString()), ("X-Plex-Container-Size", size.ToString())), ct: ct);
        var items = A(mc, "Metadata").Concat(A(mc, "Directory")).ToList();
        var f = filter?.ToLowerInvariant();
        var lines = items.Where(m => f is null || S(m, "title").ToLowerInvariant().Contains(f)).Select(ItemLine).ToList();
        var total = S(mc, "totalSize") is var t && t != "?" ? t : S(mc, "size");
        var header = $"{S(mc, "title1")} {S(mc, "title2")}".Replace("?", "").Trim();
        return $"{header} — items {start}..{start + items.Count - 1} of {total}\n" +
               (lines.Count > 0 ? string.Join('\n', lines) : "(none)");
    }

    [McpServerTool(Name = "plex_search")]
    [Description("Search the library by title (shows, seasons, episodes, movies…), optionally within one section.")]
    public async Task<string> Search(
        [Description("Text to search for.")] string query,
        [Description("Optional library section id or title.")] string? section = null,
        [Description("Max results per type (default 20).")] int limit = 20,
        CancellationToken ct = default)
    {
        var sectionId = section is null ? null : S(await ResolveSectionAsync(section, ct), "key");
        var mc = await plex.GetAsync(PlexClient.Url("hubs/search",
            ("query", query), ("limit", Math.Clamp(limit, 1, 200).ToString()), ("sectionId", sectionId)), ct: ct);
        var lines = new List<string>();
        foreach (var hub in A(mc, "Hub"))
        {
            var found = A(hub, "Metadata").Concat(A(hub, "Directory")).ToList();
            if (found.Count == 0) continue;
            lines.Add($"{S(hub, "title")}:");
            lines.AddRange(found.Select(m => "  " + ItemLine(m) + Context(m)));
        }
        return lines.Count > 0 ? string.Join('\n', lines) : "Nothing found.";
    }

    [McpServerTool(Name = "plex_item")]
    [Description("Details of one item by ratingKey: type, title, sort title, summary, section, parent/grandparent, poster/art URLs, locked fields, and the media file path(s). raw=true returns the full JSON.")]
    public async Task<string> Item(
        [Description("ratingKey of the item.")] string rating_key,
        [Description("Return Plex's full JSON instead of the summary.")] bool raw = false,
        CancellationToken ct = default)
    {
        var mc = await plex.GetAsync($"library/metadata/{RatingKey(rating_key)}", ct: ct);
        var m = A(mc, "Metadata").FirstOrDefault();
        if (m.ValueKind != JsonValueKind.Object) throw new McpException($"Item {rating_key} not found.");
        if (raw) return JsonSerializer.Serialize(m, Indented);
        var sb = new StringBuilder();
        sb.AppendLine($"{S(m, "ratingKey")} {S(m, "type")}: {S(m, "title")}");
        foreach (var (label, prop) in new[] { ("Sort title", "titleSort"), ("Show", "grandparentTitle"), ("Season/parent", "parentTitle"),
                     ("Index", "index"), ("Year", "year"), ("Released", "originallyAvailableAt"), ("Section", "librarySectionTitle"),
                     ("Section id", "librarySectionID"), ("Parent key", "parentRatingKey"), ("Show key", "grandparentRatingKey"),
                     ("Children", "childCount"), ("Episodes", "leafCount"), ("Poster", "thumb"), ("Art", "art"), ("GUID", "guid"),
                     ("Added", "addedAt"), ("Updated", "updatedAt") })
        {
            var v = S(m, prop);
            if (v != "?") sb.AppendLine($"{label + ":",-15}{v}");
        }
        var locked = A(m, "Field").Where(fl => B(fl, "locked")).Select(fl => S(fl, "name")).ToList();
        sb.AppendLine($"{"Locked:",-15}{(locked.Count > 0 ? string.Join(", ", locked) : "none")}");
        foreach (var l in A(m, "Location")) sb.AppendLine($"{"Folder:",-15}{S(l, "path")}");
        foreach (var media in A(m, "Media"))
            foreach (var part in A(media, "Part"))
                sb.AppendLine($"{"File:",-15}{S(part, "file")}  ({S(media, "videoResolution")} {S(media, "container")}, {S(part, "size")} bytes)");
        var summary = S(m, "summary");
        if (summary != "?" && summary.Length > 0) sb.AppendLine("Summary: " + summary);
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "plex_images")]
    [Description("List the posters (kind=poster) or backgrounds (kind=art) Plex has for an item, with provider (local = asset file next to the media, upload, agent…) and which one is selected.")]
    public async Task<string> Images(
        [Description("ratingKey of the item.")] string rating_key,
        [Description("poster (default) | art")] string kind = "poster",
        CancellationToken ct = default)
    {
        var mc = await plex.GetAsync($"library/metadata/{RatingKey(rating_key)}/{ImageEndpoint(kind)}", ct: ct);
        var lines = A(mc, "Metadata").Select(i =>
            $"{(B(i, "selected") ? "* " : "  ")}{S(i, "provider")}  {S(i, "ratingKey")}").ToList();
        return lines.Count > 0 ? $"{kind} images ( * = selected ):\n" + string.Join('\n', lines) : $"No {kind} images.";
    }

    [McpServerTool(Name = "plex_set_image")]
    [Description("WRITE: set an item's poster (kind=poster) or background (kind=art) from an http(s) URL, from a local file (uploaded; Windows/UNC paths work), or select one already listed by plex_images (its ratingKey, e.g. \"upload://…\" or \"metadata://…\"). Then locks the field so a refresh does not replace it (lock=false to skip).")]
    public async Task<string> SetImage(
        [Description("ratingKey of the item.")] string rating_key,
        [Description("http(s) URL, local file path, or an image key from plex_images.")] string source,
        [Description("poster (default) | art")] string kind = "poster",
        [Description("Lock the field afterwards (default true).")] bool @lock = true,
        CancellationToken ct = default)
    {
        var rk = RatingKey(rating_key);
        var endpoint = ImageEndpoint(kind);
        string how;
        if (File.Exists(source))
        {
            var bytes = await File.ReadAllBytesAsync(source, ct);
            await plex.PostAsync($"library/metadata/{rk}/{endpoint}", PlexClient.ImageContent(bytes, source), TimeSpan.FromSeconds(120), ct);
            how = $"uploaded {source} ({bytes.Length} bytes)";
        }
        else if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            await plex.PostAsync(PlexClient.Url($"library/metadata/{rk}/{endpoint}", ("url", source)), null, TimeSpan.FromSeconds(60), ct);
            how = $"from URL {source}";
        }
        else if (source.Contains("://", StringComparison.Ordinal))
        {
            await plex.PutAsync(PlexClient.Url($"library/metadata/{rk}/{(kind.Equals("art", StringComparison.OrdinalIgnoreCase) ? "art" : "poster")}", ("url", source)), ct);
            how = $"selected {source}";
        }
        else throw new McpException($"'{source}' is not an existing file, an http(s) URL or an image key from plex_images.");
        if (@lock) await LockAsync(rk, kind.Equals("art", StringComparison.OrdinalIgnoreCase) ? "art" : "thumb", ct);
        return $"{kind} of {rk} set: {how}{(@lock ? " (locked)" : "")}.";
    }

    [McpServerTool(Name = "plex_edit")]
    [Description("WRITE: edit an item's title, sort title and/or summary. Edited fields are locked (lock=false to skip) so a metadata refresh keeps them. Pass an empty string to clear a field.")]
    public async Task<string> Edit(
        [Description("ratingKey of the item.")] string rating_key,
        [Description("New title.")] string? title = null,
        [Description("New sort title.")] string? sort_title = null,
        [Description("New summary.")] string? summary = null,
        [Description("Lock the edited fields (default true).")] bool @lock = true,
        CancellationToken ct = default)
    {
        var fields = new List<(string Field, string Value)>();
        if (title is not null) fields.Add(("title", title));
        if (sort_title is not null) fields.Add(("titleSort", sort_title));
        if (summary is not null) fields.Add(("summary", summary));
        if (fields.Count == 0) throw new McpException("Nothing to change: give title, sort_title and/or summary.");
        var m = await ItemAsync(rating_key, ct);
        var query = new List<(string, string?)> { ("type", PlexPaths.TypeNumber(S(m, "type")).ToString()), ("id", S(m, "ratingKey")) };
        foreach (var (f, v) in fields)
        {
            query.Add(($"{f}.value", v));
            query.Add(($"{f}.locked", @lock ? "1" : "0"));
        }
        await plex.PutAsync(PlexClient.Url($"library/sections/{S(m, "librarySectionID")}/all", query.ToArray()), ct);
        var after = await ItemAsync(rating_key, ct);
        return $"Edited {S(after, "ratingKey")} {S(after, "type")}{(@lock ? " (locked)" : "")}:\n" +
               string.Join('\n', fields.Select(f => $"  {f.Field}: {S(after, f.Field)}"));
    }

    // ---------- raw ----------

    [McpServerTool(Name = "plex_request")]
    [Description("Advanced escape hatch: call any Plex API path (e.g. \"library/sections/3/prefs\", \"system/agents\", \"butler\"). GET reads; PUT/POST/DELETE are WRITE calls and need allow_write=true. Deleting media or library sections (DELETE on library/metadata, library/parts, library/sections…) is refused. Returns the response JSON.")]
    public async Task<string> Request(
        [Description("API path with optional query string, e.g. \"library/sections\" or \"library/metadata/123?includeChildren=1\".")] string path,
        [Description("GET (default) | PUT | POST | DELETE")] string method = "GET",
        [Description("Extra query parameters as {\"key\": value}.")] JsonElement? query = null,
        [Description("Optional JSON request body (for POST/PUT).")] JsonElement? body = null,
        [Description("Must be true for PUT/POST/DELETE.")] bool allow_write = false,
        CancellationToken ct = default)
    {
        var m = method.ToUpperInvariant();
        var http = m switch
        {
            "GET" => HttpMethod.Get, "PUT" => HttpMethod.Put, "POST" => HttpMethod.Post, "DELETE" => HttpMethod.Delete,
            _ => throw new McpException("method must be GET, PUT, POST or DELETE"),
        };
        var p = path.Trim().TrimStart('/');
        if (p.Contains("://", StringComparison.Ordinal) || p.StartsWith("..", StringComparison.Ordinal))
            throw new McpException("path must be a path on the Plex server, e.g. \"library/sections\".");
        if (m != "GET" && !allow_write)
            throw new McpException($"{m} changes the server: repeat with allow_write=true to confirm.");
        if (m == "DELETE" && IsProtectedDelete(p))
            throw new McpException("Deleting media, media parts or library sections is not allowed through this server.");
        var q = new List<(string, string?)>();
        if (query is { ValueKind: JsonValueKind.Object } qo)
            foreach (var kv in qo.EnumerateObject())
                q.Add((kv.Name, kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() : kv.Value.ToString()));
        HttpContent? content = body is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } b
            ? PlexClient.JsonContent(b.GetRawText()) : null;
        var text = await plex.SendAsync(http, PlexClient.Url(p, q.ToArray()), content, ct: ct);
        var prefix = m == "GET" ? "" : $"WRITE {m} /{p} done.\n";
        if (string.IsNullOrWhiteSpace(text)) return prefix + "(empty response)";
        var el = JsonHttpClient.TryParseJson(text);
        return prefix + (el is null ? text : JsonSerializer.Serialize(el.Value, Indented));
    }

    public static bool IsProtectedDelete(string path)
    {
        var p = path.Split('?')[0].Trim('/').ToLowerInvariant();
        return p.StartsWith("library/metadata", StringComparison.Ordinal)
            || p.StartsWith("library/parts", StringComparison.Ordinal)
            || p.StartsWith("library/media", StringComparison.Ordinal)
            || p.StartsWith("library/sections", StringComparison.Ordinal);
    }

    // ---------- helpers ----------

    private async Task<JsonElement> ResolveSectionAsync(string section, CancellationToken ct)
    {
        var mc = await plex.GetAsync("library/sections", ct: ct);
        var all = A(mc, "Directory").ToList();
        var s = section.Trim();
        var hit = all.FirstOrDefault(d => S(d, "key") == s);
        if (hit.ValueKind != JsonValueKind.Object)
            hit = all.FirstOrDefault(d => S(d, "title").Equals(s, StringComparison.OrdinalIgnoreCase));
        if (hit.ValueKind != JsonValueKind.Object)
            throw new McpException($"No library section '{section}'. Sections: {string.Join(", ", all.Select(d => $"[{S(d, "key")}] {S(d, "title")}"))}.");
        return hit;
    }

    private async Task<JsonElement> ItemAsync(string ratingKey, CancellationToken ct)
    {
        var mc = await plex.GetAsync($"library/metadata/{RatingKey(ratingKey)}", ct: ct);
        var m = A(mc, "Metadata").FirstOrDefault();
        return m.ValueKind == JsonValueKind.Object ? m : throw new McpException($"Item {ratingKey} not found.");
    }

    private async Task LockAsync(string rk, string field, CancellationToken ct)
    {
        var m = await ItemAsync(rk, ct);
        await plex.PutAsync(PlexClient.Url($"library/sections/{S(m, "librarySectionID")}/all",
            ("type", PlexPaths.TypeNumber(S(m, "type")).ToString()), ("id", rk), ($"{field}.locked", "1")), ct);
    }

    private static string ImageEndpoint(string kind) => kind.ToLowerInvariant() switch
    {
        "poster" or "thumb" => "posters",
        "art" or "background" => "arts",
        _ => throw new McpException("kind must be poster or art"),
    };

    private static string RatingKey(string rk)
    {
        rk = rk.Trim();
        if (rk.StartsWith("/library/metadata/", StringComparison.Ordinal)) rk = rk["/library/metadata/".Length..].Split('/')[0];
        return rk.Length > 0 && rk.All(char.IsAsciiDigit) ? rk : throw new McpException($"'{rk}' is not a ratingKey (a number).");
    }

    private static string ItemLine(JsonElement m)
    {
        var idx = S(m, "index");
        var counts = new List<string>();
        if (S(m, "childCount") is var c && c != "?") counts.Add($"{c} children");
        if (S(m, "leafCount") is var l && l != "?") counts.Add($"{l} episodes");
        return $"{S(m, "ratingKey")}  {S(m, "type")}{(idx == "?" ? "" : $" #{idx}")}  {S(m, "title")}  " +
               $"poster={(Has(m, "thumb") ? "yes" : "no")} art={(Has(m, "art") ? "yes" : "no")}" +
               (counts.Count > 0 ? "  " + string.Join(", ", counts) : "");
    }

    private static string Context(JsonElement m)
    {
        var parts = new[] { S(m, "grandparentTitle"), S(m, "parentTitle"), S(m, "librarySectionTitle") }.Where(x => x != "?" && x.Length > 0).ToList();
        return parts.Count > 0 ? "  (" + string.Join(" / ", parts) + ")" : "";
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static IEnumerable<JsonElement> A(JsonElement e, string prop)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string S(JsonElement e, string prop)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()
            : "?";

    private static bool B(JsonElement e, string prop)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v)
           && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetRawText() != "0") || v.ToString() == "1");

    private static bool Has(JsonElement e, string prop) => S(e, prop) is var v && v != "?" && v.Length > 0;

    private static IEnumerable<JsonElement> AllObjects(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) yield break;
        foreach (var p in e.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.Array)
                foreach (var x in p.Value.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.Object)
                    {
                        yield return x;
                        foreach (var y in AllObjects(x)) yield return y;
                    }
    }

    private static string Scalars(JsonElement o)
        => string.Join("  ", o.EnumerateObject()
            .Where(p => p.Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            .Select(p => $"{p.Name}={p.Value}"));
}
