using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Music.Mcp;

/// <summary>
/// The Romulans media library: Uppbeat music and sound effects we looked at (collected by the browser extension while
/// Dragon Ace browses, or by Copilot in the built-in browser), what we liked, downloaded and used in which video.
/// </summary>
[McpServerToolType]
public sealed class MusicTools(MediaStore store, MusicSettings settings)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [McpServerTool(Name = "music_search")]
    [Description("Search the library (instant, local). Words match title, artist, tags, moods/genre description and notes (all words must match). Use for picking music or sound effects for a video. To find NEW tracks, browse Uppbeat (music_collect_script) first.")]
    public async Task<string> Search(
        [Description("Words, e.g. \"sci-fi ambient\", \"epic cinematic\", \"whoosh\".")] string? query = null,
        [Description("music | sfx (default both)")] string? kind = null,
        [Description("Minimum length in seconds.")] int? min_sec = null,
        [Description("Maximum length in seconds.")] int? max_sec = null,
        bool liked_only = false, bool downloaded_only = false,
        [Description("Only tracks not used in any video yet.")] bool unused_only = false,
        [Description("best (★, rating, downloaded, plays) | recent | new | plays | duration | title")] string sort = "best",
        int limit = 30, CancellationToken ct = default)
    {
        var f = new SearchFilter { Query = query, Kind = kind, MinSec = min_sec, MaxSec = max_sec, LikedOnly = liked_only,
            DownloadedOnly = downloaded_only, UnusedOnly = unused_only, Sort = sort, Limit = limit };
        var list = await store.SearchAsync(f, ct);
        if (list.Count == 0) return "Nothing in the library matches. Browse Uppbeat for it (the extension or music_collect_script saves what is seen).";
        return string.Join('\n', list.Select(Line)) + $"\n\nListen: {ListenUrl(f)}";
    }

    [McpServerTool(Name = "music_get")]
    [Description("Everything we know about one item: by library id, Uppbeat link or path.")]
    public async Task<string> Get(string id_or_url, CancellationToken ct = default)
    {
        var a = await store.GetAsync(id_or_url, ct) ?? throw new McpException($"Not in the library: {id_or_url}");
        var uses = (await store.UsesAsync(null, ct)).Where(u => u.Asset.Id == a.Id).ToList();
        return string.Join('\n',
            $"#{a.Id} {a.Title} — {a.Artist} ({(a.Kind == "sfx" ? "sound effect" : "music")}, {a.Length})",
            $"Uppbeat: {a.Url}",
            $"Preview: {a.PreviewUrl ?? "(not saved yet: play it once on Uppbeat)"}",
            $"Tags: {a.Tags ?? "-"}",
            $"About: {a.Description ?? "-"}",
            $"★ {(a.Liked ? "yes" : "no")}  rating {a.Rating?.ToString() ?? "-"}  seen {a.SeenCount}×  played {a.PlayCount}×  first seen {a.FirstSeenUtc.ToLocalTime():yyyy-MM-dd} by {a.CollectedBy}",
            $"Notes: {a.Notes ?? "-"}",
            $"Downloaded file: {a.DownloadedFile ?? "-"}",
            $"Credit: {a.CreditText ?? "(missing: paste it from Uppbeat's download window with music_set credit=…)"}",
            uses.Count == 0 ? "Not used in a video yet." : "Used in: " + string.Join("; ", uses.Select(u => $"{u.Video} ({u.UsedUtc.ToLocalTime():yyyy-MM-dd})")));
    }

    [McpServerTool(Name = "music_set")]
    [Description("Update an item: ★ liked, rating 1–5 (0 clears), notes (\"good for mining guide intro\"), the Uppbeat credit text (shown when you download; required in every video description on the free plan), or the downloaded file path (\"\" clears).")]
    public async Task<string> Set(string id_or_url, bool? liked = null, int? rating = null, string? notes = null, string? credit = null,
        string? downloaded_file = null, CancellationToken ct = default)
    {
        var a = await store.GetAsync(id_or_url, ct) ?? throw new McpException($"Not in the library: {id_or_url}");
        if (downloaded_file is { Length: > 0 } && !File.Exists(downloaded_file)) throw new McpException($"File not found: {downloaded_file}");
        await store.UpdateAsync(a.Id, liked, rating is { } r ? (byte)Math.Clamp(r, 0, 5) : null, notes, credit, downloaded_file, ct);
        return await Get(a.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
    }

    [McpServerTool(Name = "music_scan_downloads")]
    [Description("Match the audio files in the music folder (default %USERPROFILE%\\Videos\\Music) to library items by their Uppbeat file names, and record them as downloaded. Lists files it couldn't match.")]
    public async Task<string> ScanDownloads(string? folder = null, CancellationToken ct = default)
    {
        folder ??= settings.MusicDir;
        if (!Directory.Exists(folder)) throw new McpException($"Folder not found: {folder}");
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".mp3" or ".wav" or ".m4a" or ".ogg" or ".flac").ToList();
        var candidates = await store.WithoutFileAsync(ct);
        var linked = new List<string>(); var unmatched = new List<string>();
        foreach (var file in files)
        {
            var stem = Slug(Path.GetFileNameWithoutExtension(file));
            var hit = candidates.FirstOrDefault(a => Matches(a, stem));
            if (hit is null) { unmatched.Add(Path.GetFileName(file)); continue; }
            await store.UpdateAsync(hit.Id, null, null, null, null, file, ct);
            candidates.Remove(hit);
            linked.Add($"#{hit.Id} {hit.Title} — {hit.Artist} ← {Path.GetFileName(file)}");
        }
        var sb = new StringBuilder($"{files.Count} audio files in {folder}: {linked.Count} newly linked, {unmatched.Count} not matched.\n");
        if (linked.Count > 0) sb.AppendLine(string.Join('\n', linked));
        if (unmatched.Count > 0) sb.AppendLine("Not matched (already linked, or not seen on Uppbeat yet — open its page once): " + string.Join(", ", unmatched.Take(40)));
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "music_use")]
    [Description("Record that an item is used in a video (video file path, YouTube id or working title).")]
    public async Task<string> Use(string id_or_url, string video, string? notes = null, CancellationToken ct = default)
    {
        var a = await store.GetAsync(id_or_url, ct) ?? throw new McpException($"Not in the library: {id_or_url}");
        // Uppbeat Basic License 4.1 / 6.1.1: one download = one piece of material. Reuse needs a new download.
        var earlier = (await store.UsesAsync(null, ct)).Where(u => u.Asset.Id == a.Id && u.Video != video).Select(u => u.Video).Distinct().ToList();
        await store.AddUseAsync(a.Id, video, notes, ct);
        return $"#{a.Id} {a.Title} recorded as used in \"{video}\"." + (a.CreditText is null ? " Credit text is still missing (music_set credit=…)." : "")
            + (earlier.Count > 0 ? $"\nWARNING: already used in {string.Join(", ", earlier.Select(v => $"\"{v}\""))}. Uppbeat licenses one download per video: download it again for this video (and use that download's credit)." : "");
    }

    [McpServerTool(Name = "music_credits")]
    [Description("The music/sound credits for a video's description (everything recorded with music_use for that video), with a warning for items whose credit text is missing.")]
    public async Task<string> Credits(string video, CancellationToken ct = default)
    {
        var uses = (await store.UsesAsync(video, ct)).DistinctBy(u => u.Asset.Id).ToList();
        if (uses.Count == 0) return $"No items recorded for \"{video}\" (music_use).";
        var sb = new StringBuilder();
        foreach (var (a, _, _) in uses)
            sb.AppendLine(a.CreditText ?? $"[MISSING credit for \"{a.Title}\" by {a.Artist} — copy it from Uppbeat's download window: {a.Url}]");
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "music_listen")]
    [Description("A listening page over the library (play previews, ★, rate 1–5; changes save straight into the library). Returns the address to open in the browser. Same filters as music_search.")]
    public string Listen(string? query = null, string? kind = null, int? min_sec = null, int? max_sec = null, bool liked_only = false,
        bool unused_only = false, string? title = null)
        => (Collector.Listening ? "" : "Note: the collector is not running in this process (another VS Code window may serve it, or start `Music.Mcp.dll serve`).\n")
           + ListenUrl(new SearchFilter { Query = query, Kind = kind, MinSec = min_sec, MaxSec = max_sec, LikedOnly = liked_only, UnusedOnly = unused_only }, title);

    [McpServerTool(Name = "music_collect_script")]
    [Description("For Copilot browsing Uppbeat in the built-in browser: returns the page-reading script (the same one the Edge extension uses). Run it in the Uppbeat page with the browser tool (page.evaluate(script + '; uppbeatExtract()')) and pass the result to music_collect. Rules: normal browsing pace (a handful of pages per search, a few seconds apart), never a mass crawl, never downloads.")]
    public string CollectScript()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "browser-extension", "uppbeat-extract.js");
        if (!File.Exists(file)) throw new McpException($"Script not found: {file}");
        return File.ReadAllText(file);
    }

    [McpServerTool(Name = "music_collect")]
    [Description("Save items read from an Uppbeat page (the result of uppbeatExtract(): {url, items:[…]}) into the library.")]
    public async Task<string> Collect(
        [Description("The JSON returned by uppbeatExtract(), or just its items array.")] JsonElement result,
        CancellationToken ct = default)
    {
        string? url = null;
        JsonElement arr = result;
        if (result.ValueKind == JsonValueKind.Object)
        {
            url = result.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (!result.TryGetProperty("items", out arr)) throw new McpException("Expected {url, items:[…]}.");
        }
        var items = arr.Deserialize<List<CollectedItem>>(Json) ?? [];
        var (added, updated) = await store.UpsertAsync(items, "copilot", url, ct);
        return $"Saved {items.Count} items from {url ?? "the page"}: {added} new, {updated} updated.";
    }

    [McpServerTool(Name = "music_stats")]
    [Description("Library totals, the latest collections (extension/Copilot) and whether the local collector is listening.")]
    public async Task<string> Stats(CancellationToken ct = default)
        => $"Collector {(Collector.Listening ? "listening" : "not listening in this process")} on {settings.BaseUrl} (last post {Collector.LastCollectUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "-"})\n"
           + await store.StatsAsync(ct);

    private string ListenUrl(SearchFilter f, string? title = null)
    {
        var q = new List<string>();
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) q.Add(k + "=" + Uri.EscapeDataString(v)); }
        Add("q", f.Query); Add("kind", f.Kind); Add("min", f.MinSec?.ToString()); Add("max", f.MaxSec?.ToString());
        if (f.LikedOnly) Add("liked", "1");
        if (f.UnusedOnly) Add("unused", "1");
        Add("title", title);
        return settings.BaseUrl + "/listen" + (q.Count > 0 ? "?" + string.Join('&', q) : "");
    }

    private static string Line(Asset a) =>
        $"#{a.Id} {(a.Liked ? "★ " : "")}{a.Title} — {a.Artist} [{(a.Kind == "sfx" ? "sfx" : "music")}, {a.Length}]" +
        $"{(a.Rating is { } r ? $" {r}/5" : "")}{(a.DownloadedFile is null ? "" : " ⤓")}{(a.UseCount > 0 ? $" used {a.UseCount}×" : "")}" +
        $"{(a.PreviewUrl is null ? "" : " ▶")}  {a.Tags}  {a.Url}";

    private static string Slug(string s) => new(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());

    /// <summary>Uppbeat file names look like "last-stand-abbynoise-main-version-49802-01-43" (same as the preview without "STREAMING-").</summary>
    private static bool Matches(Asset a, string stem)
    {
        if (a.PreviewUrl is { } p)
        {
            var prev = Slug(Path.GetFileNameWithoutExtension(new Uri(p).AbsolutePath));
            if (prev.StartsWith("streaming-", StringComparison.Ordinal)) prev = prev[10..];
            if (prev.Length > 0 && (stem == prev || stem.StartsWith(prev, StringComparison.Ordinal) || prev.StartsWith(stem, StringComparison.Ordinal))) return true;
        }
        var parts = a.Key.Trim('/').Split('/');
        if (a.Kind == "music" && parts.Length == 4) // music/tracks/{artist}/{title}
            return stem.Contains(parts[3], StringComparison.Ordinal) && stem.Contains(parts[2], StringComparison.Ordinal);
        if (a.Kind == "sfx" && parts.Length == 4)   // sfx/{slug}/{n}/{n}
            return stem.Contains(parts[1], StringComparison.Ordinal);
        return false;
    }
}
