using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Romulans.Studio;
using Romulans.Studio.Data;

namespace Studio.Mcp;

/// <summary>
/// What CIG said (Dragon Ace, 2026-12-15): statements (promises, plans, dates, design intent) found in the transcripts, with
/// the exact quote, date, video and time, and the speaker when the face on screen is known. Videos use the quote and the
/// clip as proof, never the AI summary alone (it can be wrong).
/// </summary>
[McpServerToolType]
public sealed class StatementTools(StudioServices s)
{
    [McpServerTool(Name = "studio_statements")]
    [Description("What CIG said about a topic, oldest first (a timeline): exact quote, AI summary, kind (promise/plan/date/in development/design intent/number/done), time frame, speaker when known (by face on screen or by voice) with date and video and the second it starts (to cut the clip). Filter by words (all must appear in quote, summary or topics), person, kind, years, and only high importance.")]
    public async Task<string> Statements(
        [Description("Words, e.g. \"server meshing\", \"crafting quality\", \"Galaxy\"")] string? query = null,
        [Description("Speaker name (part of it)")] string? person = null,
        [Description("promise | plan | date | in development | design intent | number | done")] string? kind = null,
        int? from_year = null, int? to_year = null, bool high_only = false, int limit = 60, CancellationToken ct = default)
    {
        await using var c = s.Db();
        var q = c.Statements.AsNoTracking().Include(x => x.MediaFile).Include(x => x.Person).AsQueryable();
        foreach (var w in (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            q = q.Where(x => x.Quote.Contains(w) || (x.Summary != null && x.Summary.Contains(w)) || (x.Topics != null && x.Topics.Contains(w)));
        if (!string.IsNullOrWhiteSpace(person)) q = q.Where(x => x.Person != null && x.Person.Name != null && x.Person.Name.Contains(person));
        if (!string.IsNullOrWhiteSpace(kind)) q = q.Where(x => x.Kind == kind);
        if (from_year is { } fy) q = q.Where(x => x.SaidOn >= new DateOnly(fy, 1, 1));
        if (to_year is { } ty) q = q.Where(x => x.SaidOn <= new DateOnly(ty, 12, 31));
        if (high_only) q = q.Where(x => x.Importance == "high");
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(x => x.SaidOn).ThenBy(x => x.MediaFileId).ThenBy(x => x.StartSec).Take(Math.Clamp(limit, 1, 300)).ToListAsync(ct);
        var sb = new StringBuilder($"{total} statement(s){(total > rows.Count ? $", first {rows.Count} shown" : "")}. Quotes are word for word from the transcript; summaries are the AI's.\n");
        foreach (var x in rows)
        {
            var who = x.Person?.Name ?? (x.PersonId is { } pid ? $"Speaker #{pid}" : "speaker unknown");
            if (x.PersonId is not null && x.SpeakerSource is not null) who += $" (by {x.SpeakerSource})";
            sb.AppendLine($"\n#{x.Id} {x.SaidOn:yyyy-MM-dd} · {who} · {x.Kind}{(x.Timeframe is null ? "" : $" ({x.Timeframe})")}, {x.Certainty}{(x.Importance == "high" ? ", HIGH" : "")}");
            sb.AppendLine($"  \"{x.Quote}\"");
            if (x.Summary is not null) sb.AppendLine($"  → {x.Summary}");
            sb.AppendLine($"  {x.MediaFile?.Title} (video #{x.MediaFileId} at {TimeSpan.FromSeconds(x.StartSec):h\\:mm\\:ss}){(x.Topics is null ? "" : $" · {x.Topics}")}");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "studio_people")]
    [Description("People who talk in the footage (CIG staff), grouped by face: name and job title from CIG's name captions (or set by hand), shots and videos. Unnamed groups show as Speaker #id.")]
    public async Task<string> People(string? name = null, bool unnamed = false, int limit = 60, CancellationToken ct = default)
    {
        await using var c = s.Db();
        var q = c.People.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(name)) q = q.Where(x => x.Name != null && x.Name.Contains(name));
        if (unnamed) q = q.Where(x => x.Name == null);
        var rows = await q.OrderByDescending(x => x.Shots).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
        var sb = new StringBuilder();
        foreach (var p in rows)
            sb.AppendLine($"#{p.Id} {p.Name ?? $"Speaker #{p.Id}"}{(p.Role is null ? "" : $" — {p.Role}")} · {p.Shots} shots in {p.Videos} videos{(p.NameSource is null ? "" : $" · name from {p.NameSource}")}");
        return sb.Length == 0 ? "No people found." : sb.ToString();
    }

    [McpServerTool(Name = "studio_person")]
    [Description("Set or correct a person's name and job title by hand (e.g. after Dragon Ace confirms who a speaker is). The name then counts as 'manual'.")]
    public async Task<string> SetPerson(int person_id, string? name = null, string? role = null, CancellationToken ct = default)
    {
        await using var c = s.Db();
        var p = await c.People.FirstOrDefaultAsync(x => x.Id == person_id, ct) ?? throw new McpException($"No person #{person_id}.");
        if (name is not null) { p.Name = name.Trim().Length == 0 ? null : name.Trim(); p.NameSource = p.Name is null ? null : "manual"; }
        if (role is not null) p.Role = role.Trim().Length == 0 ? null : role.Trim();
        await c.SaveChangesAsync(ct);
        return $"#{p.Id} is now {p.Name ?? "unnamed"}{(p.Role is null ? "" : $" — {p.Role}")}.";
    }
}
