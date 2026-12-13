using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Romulans.Studio;
using Romulans.Studio.Data;
using Romulans.Studio.Media;

namespace Studio.Mcp;

/// <summary>
/// Storyboards (Dragon Ace, 2026-12-13): Copilot writes the scenes (what is said, what should be seen) and the library
/// gives ~10 candidate shots per scene; Dragon Ace plays them and picks one (with his own start/end) in the app.
/// Copilot may propose a pick (studio_story_scene suggest_segment_id), never overrides his choice.
/// </summary>
[McpServerToolType]
public sealed class StoryTools(StudioServices s)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "studio_story_create")]
    [Description("Create a video storyboard: title, series (verse | howto | tools | gear | patch | tip) and scenes as a JSON array of {visual: what should be SEEN (a concrete picture, e.g. \"player lying in a medical bed inside a ship\"), narration: what the voice says, seconds (optional, else from the narration), chapter (optional)}. Every scene gets ~10 candidate shots from the library. Returns the storyboard.")]
    public async Task<string> Create(string title, string series, string scenes_json, string? guide_url = null, CancellationToken ct = default)
    {
        List<SceneInput> scenes;
        try { scenes = JsonSerializer.Deserialize<List<SceneInput>>(scenes_json, Json) ?? []; }
        catch (JsonException e) { throw new McpException($"scenes_json: {e.Message}"); }
        if (scenes.Any(x => string.IsNullOrWhiteSpace(x.Visual))) throw new McpException("Every scene needs a visual (what should be seen).");
        try
        {
            var p = await s.Story.CreateAsync(title, series, guide_url, scenes, ct);
            return await Show(p.Id, false, ct);
        }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "studio_story")]
    [Description("A storyboard: its scenes with narration, what should be seen, length, the chosen shot (with start/end) and the candidate shots (id, title, length, match score, text in picture). Without project_id: list all videos.")]
    public async Task<string> Show(int? project_id = null, bool candidates = true, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        if (project_id is not { } pid)
        {
            foreach (var p in await s.Story.ProjectsAsync(ct))
                sb.AppendLine(CultureInfo.InvariantCulture, $"#{p.Id} [{p.Series?.Key}] {p.Title} — {p.Status}, updated {p.UpdatedUtc:yyyy-MM-dd HH:mm}");
            return sb.Length == 0 ? "No videos yet." : sb.ToString().TrimEnd();
        }
        var scenes = await s.Story.ScenesAsync(pid, ct);
        if (scenes.Count == 0) return $"Video #{pid} has no scenes (or doesn't exist).";
        sb.AppendLine(CultureInfo.InvariantCulture, $"Video #{pid}: {scenes.Count} scenes, {scenes.Sum(x => x.Seconds):0} s, {scenes.Count(x => x.ChosenSegmentId != null)} chosen, {scenes.Count(x => x.RecordMyself)} to record");
        foreach (var sc in scenes)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Scene {sc.Order} (id {sc.Id}){(sc.Chapter is { } ch ? $" [{ch}]" : "")}, {sc.Seconds:0.#} s — see: {sc.Visual}");
            if (!string.IsNullOrWhiteSpace(sc.Narration)) sb.AppendLine($"  says: {sc.Narration}");
            if (sc.ChosenSegmentId is { } chosen) sb.AppendLine(CultureInfo.InvariantCulture, $"  CHOSEN: shot #{chosen} {StudioLibrary.Time(sc.InSec ?? 0)}–{StudioLibrary.Time(sc.OutSec ?? 0)} in file #{sc.MediaFileId}");
            if (sc.RecordMyself) sb.AppendLine("  → Dragon Ace records this himself");
            if (!candidates) continue;
            foreach (var c in await s.Story.CandidateViewsAsync(sc, ct))
                sb.AppendLine(CultureInfo.InvariantCulture, $"  · #{c.Segment.Id} {c.Segment.Title} ({c.Segment.DurationSec:0.0} s, match {c.Score:0.00}{(c.Text >= 0.15 ? $", TEXT {c.Text:0.00}" : "")}) ← {c.Media.Title}");
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "studio_story_scene")]
    [Description("Work on one scene: change visual/narration/seconds/notes, search other candidates (query), get candidates that look like a shot (more_like), add a scene after it (add_after_visual + add_after_narration), delete it, or mark that Dragon Ace records it himself. Choosing the final shot is Dragon Ace's (in the app).")]
    public async Task<string> Scene(int scene_id, string? visual = null, string? narration = null, double? seconds = null, string? notes = null,
        [Description("Search candidates with these words instead of the scene's visual.")] string? query = null,
        [Description("Segment id: candidates that look like this shot.")] int? more_like = null,
        bool? record_myself = null, string? add_after_visual = null, string? add_after_narration = null, bool delete = false,
        [Description("Search the candidates again with the scene's own visual (e.g. after more videos were analysed).")] bool refresh = false,
        [Description("How many candidates (default 10).")] int count = Storyboard.DefaultCandidates, CancellationToken ct = default)
    {
        try
        {
            if (delete) { await s.Story.DeleteSceneAsync(scene_id, ct); return $"Scene {scene_id} deleted."; }
            if (visual is not null || narration is not null || seconds is not null || notes is not null || record_myself is not null)
                await s.Story.UpdateSceneAsync(scene_id, visual, narration, seconds, notes, record_myself, ct);
            if (more_like is { } like) await s.Story.MoreLikeAsync(scene_id, like, count, ct);
            else if (refresh || query is not null || visual is not null || count != Storyboard.DefaultCandidates) await s.Story.FindCandidatesAsync(scene_id, query, count, ct);
            int projectId;
            await using (var c = s.Db()) projectId = (await c.StoryScenes.FindAsync([scene_id], ct))?.ProjectId ?? throw new McpException($"No scene {scene_id}.");
            if (add_after_visual is not null)
            {
                var added = await s.Story.AddSceneAsync(projectId, new SceneInput(add_after_visual, add_after_narration), scene_id, ct);
                return $"Scene {added.Id} added after scene {scene_id}.\n" + await Show(projectId, true, ct);
            }
            return await Show(projectId, true, ct);
        }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "studio_story_open")]
    [Description("Open the storyboard in Romulans Studio on Dragon Ace's screen, so he can play the candidates and choose.")]
    public string Open(int project_id)
    {
        var exe = StudioTools.AppExe();
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, $"--story {project_id}") { UseShellExecute = true });
        return $"Opened video #{project_id} in Romulans Studio.";
    }
}
