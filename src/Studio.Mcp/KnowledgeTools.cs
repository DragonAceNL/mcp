using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using Romulans.Studio;
using Romulans.Studio.Media;

namespace Studio.Mcp;

/// <summary>
/// What CIG's videos say and show, for making videos on facts with the matching footage (Dragon Ace, 2026-12-21): transcript
/// passages by words or meaning, and per game thing (ship, item, place) where it is said, what CIG said about it and the shots
/// where the recognition model saw it. Data: recognise/knowledge.py + tag_videos.py, docs/studio.md "Knowledge".
/// </summary>
[McpServerToolType]
public sealed class KnowledgeTools(StudioServices s)
{
    [McpServerTool(Name = "studio_transcripts")]
    [Description("Search what is SAID in the videos (transcripts, ~30-45 s passages with video, date and time to cut the clip). mode: words = full-text (all words, any word form: land/landing/landed; \"quoted phrases\"; falls back to any word when that finds too little), meaning = by meaning (\"why can't you store a ship in another ship\"), both = combined (default). Filter by video id, years, or a game thing (only passages that name it, e.g. entity=\"Origin M60\").")]
    public async Task<string> Transcripts(
        [Description("Words or a question, e.g. \"cargo grid\", \"M60 handling\", \"when does Pyro get stations\"")] string query,
        [Description("words | meaning | both")] string mode = "both",
        [Description("Only this video (studio media id)")] int? video = null,
        int? from_year = null, int? to_year = null,
        [Description("Only passages naming this ship / item / place (name as in the game)")] string? entity = null,
        int limit = 15, CancellationToken ct = default)
    {
        string? key = null;
        if (!string.IsNullOrWhiteSpace(entity))
        {
            var found = await s.Knowledge.FindEntitiesAsync(entity, 1, ct);
            if (found.Count == 0) return $"No ship, item or place called \"{entity}\" (try studio_entity to look it up).";
            key = found[0].Key;
        }
        var hits = await s.Knowledge.SearchAsync(query, mode, video, from_year is { } f ? new DateOnly(f, 1, 1) : null,
            to_year is { } t ? new DateOnly(t, 12, 31) : null, key, limit, ct);
        if (hits.Count == 0) return "Nothing found. Try other words, mode=meaning, or fewer filters.";
        var sb = new StringBuilder($"{hits.Count} passage(s), best first (found by words, meaning or both). Quote the words, cut the clip at the times.\n");
        foreach (var h in hits)
        {
            sb.AppendLine($"\n[{h.FoundBy}] {h.PublishedOn:yyyy-MM-dd} {h.Title} (video #{h.MediaFileId} {KnowledgeSearch.Time(h.StartSec)}–{KnowledgeSearch.Time(h.EndSec)}){(h.Series is null ? "" : " · " + h.Series)}");
            sb.AppendLine($"  {h.Text}");
            if (h.Named.Count > 0) sb.AppendLine($"  named: {string.Join(", ", h.Named)}");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "studio_entity")]
    [Description("One ship, vehicle, item or place of the game: where it is SAID in the videos (date, video, time, the line), what CIG SAID about it (statements: promises, plans, design intent) and where it is SEEN (shots where the recognition model found it, with how sure and whether Dragon Ace checked the tag). A family (\"Hornet\", \"Cutlass\") covers its variants. Use it to find facts and matching footage for a story.")]
    public async Task<string> Entity(
        [Description("Name as in the game, e.g. \"Origin M60\", \"M60\", \"Hornet\", \"Pyro\", \"MedPen\"")] string name,
        int said = 30, int seen = 30, CancellationToken ct = default)
    {
        var found = await s.Knowledge.FindEntitiesAsync(name, 8, ct);
        if (found.Count == 0) return $"Nothing in the game called \"{name}\".";
        var e = found[0];
        var r = await s.Knowledge.ReportAsync(e, said, seen, ct);
        var sb = new StringBuilder($"{e.Name} ({e.Kind}{(e.Family is not null && e.Family != e.Name ? ", family " + e.Family : "")}{(e.Category is null ? "" : ", " + e.Category)})\n");
        if (found.Count > 1) sb.AppendLine($"Also matching: {string.Join(", ", found.Skip(1).Select(x => $"{x.Name} ({x.Kind})"))}");
        sb.AppendLine($"\nSAID ({r.Said.Count}, newest first):");
        foreach (var (m, media, line) in r.Said)
            sb.AppendLine($"  {media.PublishedOn:yyyy-MM-dd} {media.Title} (video #{media.Id} at {KnowledgeSearch.Time(m.StartSec)}{(m.Source == "title" ? ", title" : "")}{(m.Confidence < 0.8 ? ", unsure match" : "")}): {line}");
        sb.AppendLine($"\nWHAT CIG SAID ({r.Statements.Count}):");
        foreach (var st in r.Statements)
            sb.AppendLine($"  {st.SaidOn:yyyy-MM-dd} {st.Person?.Name ?? "speaker unknown"} · {st.Kind}: \"{st.Quote}\" (video #{st.MediaFileId} at {KnowledgeSearch.Time(st.StartSec)})");
        sb.AppendLine($"\nSEEN ({r.Seen.Count}; recognition model, best first):");
        foreach (var (o, media) in r.Seen)
            sb.AppendLine($"  {media.PublishedOn:yyyy-MM-dd} {media.Title} (video #{media.Id} at {KnowledgeSearch.Time(o.TimeSec)}, shot #{o.SegmentId}): {o.Answer} — {o.Level} {o.Confidence:P0}{(o.Review == "ok" ? ", checked" : "")}");
        if (r.Seen.Count == 0) sb.AppendLine("  (no recognition tags yet: tag_videos.py has not seen it in a tagged video)");
        return sb.ToString();
    }
}
