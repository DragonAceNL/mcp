using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Obs.Mcp;

/// <summary>Live control of OBS Studio over obs-websocket v5: recording, replay buffer, scenes, sources, audio, markers.</summary>
[McpServerToolType]
public sealed class ObsTools(ObsClient obs, MarkerStore markers)
{
    [McpServerTool(Name = "obs_status")]
    [Description("OBS connection + state: version, current scene, profile, recording/streaming/replay buffer/virtual cam state, record folder, CPU/FPS/dropped frames, disk space.")]
    public async Task<string> Status(CancellationToken ct = default)
    {
        var scene = await obs.RequestAsync("GetCurrentProgramScene", null, ct);
        var rec = await obs.RequestAsync("GetRecordStatus", null, ct);
        var stream = await obs.RequestAsync("GetStreamStatus", null, ct);
        var stats = await obs.RequestAsync("GetStats", null, ct);
        var dir = await obs.RequestAsync("GetRecordDirectory", null, ct);
        var profile = await obs.RequestAsync("GetProfileList", null, ct);
        var replay = await Try("GetReplayBufferStatus", ct);
        var vcam = await Try("GetVirtualCamStatus", ct);
        var video = await obs.RequestAsync("GetVideoSettings", null, ct);
        return string.Join('\n',
            $"OBS {obs.ObsVersion} (websocket {obs.WebSocketVersion}) at {obs.Endpoint}",
            $"Scene:        {S(scene, "sceneName")}",
            $"Profile:      {S(profile, "currentProfileName")}",
            $"Video:        {I(video, "baseWidth")}x{I(video, "baseHeight")} → {I(video, "outputWidth")}x{I(video, "outputHeight")} @ {Fps(video)} fps",
            $"Recording:    {(B(rec, "outputActive") ? (B(rec, "outputPaused") ? "PAUSED " : "ON ") + S(rec, "outputTimecode") : "off")}{(markers.CurrentRecording is { } cr ? "  → " + cr : "")}",
            $"Streaming:    {(B(stream, "outputActive") ? "LIVE " + S(stream, "outputTimecode") : "off")}",
            $"Replay buffer:{(replay is null ? " not configured (Settings → Output → Replay Buffer)" : B(replay.Value, "outputActive") ? " ON" : " off")}",
            $"Virtual cam:  {(vcam is { } v && B(v, "outputActive") ? "on" : "off")}",
            $"Record folder:{" " + S(dir, "recordDirectory")}",
            $"Last recording: {markers.LastRecording ?? "-"}   Last replay: {markers.LastReplay ?? "-"}",
            string.Create(CultureInfo.InvariantCulture,
                $"Stats:        CPU {D(stats, "cpuUsage"):0.0}%  FPS {D(stats, "activeFps"):0.0}  render skipped {I(stats, "renderSkippedFrames")}  output skipped {I(stats, "outputSkippedFrames")}  free disk {D(stats, "availableDiskSpace") / 1024:0.0} GB"));
    }

    [McpServerTool(Name = "obs_record")]
    [Description("Control recording: start | stop | toggle | pause | resume | split (new file, OBS 30+) | status. 'stop' returns the saved file path.")]
    public async Task<string> Record(
        [Description("start | stop | toggle | pause | resume | split | status")] string action = "status",
        CancellationToken ct = default)
    {
        switch (action.ToLowerInvariant())
        {
            case "start":
                if (B(await obs.RequestAsync("GetRecordStatus", null, ct), "outputActive")) return $"Already recording{(markers.CurrentRecording is { } cur ? " → " + cur : "")}.";
                await obs.RequestAsync("StartRecord", null, ct);
                if (!await WaitActiveAsync("GetRecordStatus", true, ct)) return "Recording requested, but OBS has not started it after 10 s (check OBS for an error).";
                for (var i = 0; i < 8 && markers.CurrentRecording is null; i++) await Task.Delay(250, ct);
                return $"Recording started{(markers.CurrentRecording is { } path ? " → " + path : "")}.";
            case "stop":
                JsonElement r;
                try { r = await obs.RequestAsync("StopRecord", null, ct); }
                catch (McpException e) when (e.Message.Contains("(code 501)", StringComparison.Ordinal)) { return "Not recording."; }
                await WaitActiveAsync("GetRecordStatus", false, ct);
                return $"Recording stopped: {S(r, "outputPath")}";
            case "toggle":
                var t = await obs.RequestAsync("ToggleRecord", null, ct);
                return B(t, "outputActive") ? "Recording started." : "Recording stopped.";
            case "pause": await obs.RequestAsync("PauseRecord", null, ct); return "Recording paused.";
            case "resume": await obs.RequestAsync("ResumeRecord", null, ct); return "Recording resumed.";
            case "split": await obs.RequestAsync("SplitRecordFile", null, ct); return "Recording split into a new file.";
            case "status":
                var s = await obs.RequestAsync("GetRecordStatus", null, ct);
                // Hybrid MP4 reports outputActive=false for the first seconds of a recording; the start event is authoritative.
                if (!B(s, "outputActive") && markers.CurrentRecording is { } starting) return $"Recording starting → {starting}";
                return B(s, "outputActive")
                    ? $"Recording {(B(s, "outputPaused") ? "paused" : "running")} {S(s, "outputTimecode")}, {D(s, "outputBytes") / 1048576:0} MB{(markers.CurrentRecording is { } c ? " → " + c : "")}"
                    : "Not recording.";
            default: throw new McpException("action must be start, stop, toggle, pause, resume, split or status.");
        }
    }

    [McpServerTool(Name = "obs_replay_buffer")]
    [Description("Replay buffer ('instant replay', saves the last N seconds you configured in OBS Settings → Output → Replay Buffer): start | stop | save | status. 'save' waits for and returns the clip file path.")]
    public async Task<string> ReplayBuffer(
        [Description("start | stop | save | status")] string action = "save",
        CancellationToken ct = default)
    {
        try { return await ReplayBufferCore(action, ct); }
        catch (McpException e) when (e.Message.Contains("(code 604)", StringComparison.Ordinal))
        {
            throw new McpException("The replay buffer is not enabled in OBS: Settings → Output → Replay Buffer → Enable Replay Buffer, set 'Maximum Replay Time' (e.g. 60 s), then obs_replay_buffer start.");
        }
    }

    private async Task<string> ReplayBufferCore(string action, CancellationToken ct)
    {
        switch (action.ToLowerInvariant())
        {
            case "start":
                await obs.RequestAsync("StartReplayBuffer", null, ct);
                return await WaitActiveAsync("GetReplayBufferStatus", true, ct) ? "Replay buffer started." : "Replay buffer requested, but not running after 10 s.";
            case "stop":
                await obs.RequestAsync("StopReplayBuffer", null, ct);
                await WaitActiveAsync("GetReplayBufferStatus", false, ct);
                return "Replay buffer stopped.";
            case "status":
                var st = await obs.RequestAsync("GetReplayBufferStatus", null, ct);
                return B(st, "outputActive") ? "Replay buffer is running." : "Replay buffer is off (obs_replay_buffer start).";
            case "save":
                var before = markers.LastReplay;
                await obs.RequestAsync("SaveReplayBuffer", null, ct);
                for (var i = 0; i < 40 && markers.LastReplay == before; i++) await Task.Delay(250, ct);
                if (markers.LastReplay == before)
                {
                    var last = await obs.RequestAsync("GetLastReplayBufferReplay", null, ct);
                    markers.LastReplay = S(last, "savedReplayPath");
                }
                return $"Replay saved: {markers.LastReplay}";
            default: throw new McpException("action must be start, stop, save or status.");
        }
    }

    [McpServerTool(Name = "obs_mark")]
    [Description("Bookmark 'this moment' in the running recording (e.g. 'great kill', 'funny'). Stored with the recording time in <recording>.markers.json next to the video and added as an MP4 chapter when OBS records Hybrid MP4. clip_markers / clip_find_highlights use them later.")]
    public async Task<string> Mark(
        [Description("Short label for the moment.")] string label = "marker",
        [Description("Seconds to shift the mark back (you usually mark just after something happened). Default 0.")] double back_seconds = 0,
        CancellationToken ct = default)
    {
        var rec = await obs.RequestAsync("GetRecordStatus", null, ct);
        if (!B(rec, "outputActive")) throw new McpException("Not recording: start a recording first (obs_record start), or use obs_replay_buffer save for the last seconds.");
        var t = Math.Max(0, D(rec, "outputDuration") / 1000.0 - back_seconds);
        var n = markers.Add(t, label);
        var chapter = "";
        try { await obs.RequestAsync("CreateRecordChapter", new JsonObject { ["chapterName"] = label }, ct); chapter = " (+ MP4 chapter)"; }
        catch (McpException) { }
        return $"Marker {n} \"{label}\" at {TimeCode.Format(t)}{chapter}.";
    }

    [McpServerTool(Name = "obs_scenes")]
    [Description("List scenes (current program/preview marked), or switch: pass scene to make it the program scene (or the preview scene in Studio Mode with preview=true).")]
    public async Task<string> Scenes(
        [Description("Scene name to switch to. Omit to list.")] string? scene = null,
        [Description("Set the Studio Mode preview scene instead of program.")] bool preview = false,
        CancellationToken ct = default)
    {
        if (scene is not null)
        {
            await obs.RequestAsync(preview ? "SetCurrentPreviewScene" : "SetCurrentProgramScene", new JsonObject { ["sceneName"] = scene }, ct);
            return $"{(preview ? "Preview" : "Program")} scene → {scene}";
        }
        var r = await obs.RequestAsync("GetSceneList", null, ct);
        var program = S(r, "currentProgramSceneName");
        var prev = r.TryGetProperty("currentPreviewSceneName", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() : null;
        var rows = r.GetProperty("scenes").EnumerateArray().Reverse()
            .Select(s => S(s, "sceneName"))
            .Select(n => $"{(n == program ? "▶ " : n == prev ? "◐ " : "  ")}{n}");
        return string.Join('\n', rows);
    }

    [McpServerTool(Name = "obs_sources")]
    [Description("List the sources (scene items) in a scene with id, visibility, lock and kind; or show/hide one by passing source + visible.")]
    public async Task<string> Sources(
        [Description("Scene name (default: current program scene).")] string? scene = null,
        [Description("Source name to show/hide.")] string? source = null,
        [Description("true = show, false = hide.")] bool? visible = null,
        CancellationToken ct = default)
    {
        scene ??= S(await obs.RequestAsync("GetCurrentProgramScene", null, ct), "sceneName");
        if (source is not null && visible is not null)
        {
            var id = await obs.RequestAsync("GetSceneItemId", new JsonObject { ["sceneName"] = scene, ["sourceName"] = source }, ct);
            await obs.RequestAsync("SetSceneItemEnabled", new JsonObject { ["sceneName"] = scene, ["sceneItemId"] = I(id, "sceneItemId"), ["sceneItemEnabled"] = visible.Value }, ct);
            return $"{source} in {scene}: {(visible.Value ? "visible" : "hidden")}";
        }
        var items = await obs.RequestAsync("GetSceneItemList", new JsonObject { ["sceneName"] = scene }, ct);
        var rows = items.GetProperty("sceneItems").EnumerateArray().Reverse().Select(i =>
            $"[{I(i, "sceneItemId")}] {(B(i, "sceneItemEnabled") ? "shown " : "hidden")} {S(i, "sourceName")}  ({S(i, "inputKind", "group/scene")}){(B(i, "sceneItemLocked") ? " [locked]" : "")}");
        return $"Scene: {scene}\n" + string.Join('\n', rows);
    }

    [McpServerTool(Name = "obs_audio")]
    [Description("List audio inputs (mic, desktop, game…) with volume dB, mute and which recording tracks they go to; or change one: input + muted and/or volume_db.")]
    public async Task<string> Audio(
        [Description("Input name to change. Omit to list.")] string? input = null,
        [Description("Mute (true) / unmute (false).")] bool? muted = null,
        [Description("Volume in dB (0 = 100%, -6 ≈ half, -100 = silent).")] double? volume_db = null,
        CancellationToken ct = default)
    {
        if (input is not null)
        {
            if (muted is not null) await obs.RequestAsync("SetInputMute", new JsonObject { ["inputName"] = input, ["inputMuted"] = muted.Value }, ct);
            if (volume_db is not null) await obs.RequestAsync("SetInputVolume", new JsonObject { ["inputName"] = input, ["inputVolumeDb"] = Math.Clamp(volume_db.Value, -100, 26) }, ct);
        }
        var list = await obs.RequestAsync("GetInputList", null, ct);
        var sb = new StringBuilder();
        foreach (var i in list.GetProperty("inputs").EnumerateArray())
        {
            var name = S(i, "inputName");
            if (input is not null && name != input) continue;
            JsonElement vol, mute, tracks;
            try
            {
                vol = await obs.RequestAsync("GetInputVolume", new JsonObject { ["inputName"] = name }, ct);
                mute = await obs.RequestAsync("GetInputMute", new JsonObject { ["inputName"] = name }, ct);
                tracks = await obs.RequestAsync("GetInputAudioTracks", new JsonObject { ["inputName"] = name }, ct);
            }
            catch (McpException) { continue; } // not an audio input
            var on = tracks.GetProperty("inputAudioTracks").EnumerateObject().Where(t => t.Value.GetBoolean()).Select(t => t.Name);
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{name}: {(B(mute, "inputMuted") ? "MUTED" : $"{D(vol, "inputVolumeDb"):0.0} dB")}  tracks {string.Join(',', on)}  ({S(i, "inputKind")})"));
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : "No audio inputs found.";
    }

    [McpServerTool(Name = "obs_screenshot")]
    [Description("Grab a picture of the current program output (or a given source/scene). Returns the image so Copilot can look at it, and saves it as PNG when path is given.")]
    public async Task<IEnumerable<ContentBlock>> Screenshot(
        [Description("Source or scene name (default: current program scene).")] string? source = null,
        [Description("Image width in px (height keeps aspect). Default 1280.")] int width = 1280,
        [Description("Optional file path to save the PNG.")] string? path = null,
        CancellationToken ct = default)
    {
        source ??= S(await obs.RequestAsync("GetCurrentProgramScene", null, ct), "sceneName");
        var video = await obs.RequestAsync("GetVideoSettings", null, ct);
        var height = (int)Math.Round(width * (double)I(video, "baseHeight") / I(video, "baseWidth"));
        var r = await obs.RequestAsync("GetSourceScreenshot", new JsonObject
        {
            ["sourceName"] = source, ["imageFormat"] = "png", ["imageWidth"] = width, ["imageHeight"] = height,
        }, ct);
        var data = S(r, "imageData");
        var bytes = Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);
        if (path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            await File.WriteAllBytesAsync(path, bytes, ct);
        }
        return [new TextContentBlock { Text = $"{source} ({width}x{height}){(path is null ? "" : " saved to " + path)}" }, ImageContentBlock.FromBytes(bytes, "image/png")];
    }

    [McpServerTool(Name = "obs_filters")]
    [Description("List the filters on a source (or scene) with enabled state, or enable/disable one.")]
    public async Task<string> Filters(
        [Description("Source or scene name.")] string source,
        [Description("Filter name to change.")] string? filter = null,
        [Description("Enable (true) / disable (false).")] bool? enabled = null,
        CancellationToken ct = default)
    {
        if (filter is not null && enabled is not null)
        {
            await obs.RequestAsync("SetSourceFilterEnabled", new JsonObject { ["sourceName"] = source, ["filterName"] = filter, ["filterEnabled"] = enabled.Value }, ct);
            return $"{source} / {filter}: {(enabled.Value ? "enabled" : "disabled")}";
        }
        var r = await obs.RequestAsync("GetSourceFilterList", new JsonObject { ["sourceName"] = source }, ct);
        var rows = r.GetProperty("filters").EnumerateArray().Select(f => $"{(B(f, "filterEnabled") ? "on " : "off")} {S(f, "filterName")} ({S(f, "filterKind")})").ToList();
        return rows.Count > 0 ? string.Join('\n', rows) : $"{source} has no filters.";
    }

    [McpServerTool(Name = "obs_profiles")]
    [Description("List profiles and scene collections (current marked); switch by passing profile and/or scene_collection.")]
    public async Task<string> Profiles(string? profile = null, string? scene_collection = null, CancellationToken ct = default)
    {
        if (profile is not null) await obs.RequestAsync("SetCurrentProfile", new JsonObject { ["profileName"] = profile }, ct);
        if (scene_collection is not null) await obs.RequestAsync("SetCurrentSceneCollection", new JsonObject { ["sceneCollectionName"] = scene_collection }, ct);
        var p = await obs.RequestAsync("GetProfileList", null, ct);
        var c = await obs.RequestAsync("GetSceneCollectionList", null, ct);
        string Row(JsonElement list, string cur, string arr) => string.Join('\n', list.GetProperty(arr).EnumerateArray()
            .Select(x => x.GetString()!).Select(n => (n == S(list, cur) ? "▶ " : "  ") + n));
        return $"Profiles:\n{Row(p, "currentProfileName", "profiles")}\nScene collections:\n{Row(c, "currentSceneCollectionName", "sceneCollections")}";
    }

    [McpServerTool(Name = "obs_record_folder")]
    [Description("Get or set the folder OBS records into.")]
    public async Task<string> RecordFolder([Description("New folder (omit to read).")] string? path = null, CancellationToken ct = default)
    {
        if (path is not null)
        {
            Directory.CreateDirectory(path);
            await obs.RequestAsync("SetRecordDirectory", new JsonObject { ["recordDirectory"] = Path.GetFullPath(path) }, ct);
        }
        return S(await obs.RequestAsync("GetRecordDirectory", null, ct), "recordDirectory");
    }

    [McpServerTool(Name = "obs_hotkeys")]
    [Description("List OBS hotkey names, or trigger one by name (e.g. 'OBSBasic.Screenshot', 'ReplayBuffer.Save').")]
    public async Task<string> Hotkeys(
        [Description("Hotkey name to trigger. Omit to list.")] string? trigger = null,
        [Description("Substring filter for the list.")] string? search = null,
        CancellationToken ct = default)
    {
        if (trigger is not null)
        {
            await obs.RequestAsync("TriggerHotkeyByName", new JsonObject { ["hotkeyName"] = trigger }, ct);
            return $"Triggered {trigger}.";
        }
        var r = await obs.RequestAsync("GetHotkeyList", null, ct);
        var names = r.GetProperty("hotkeys").EnumerateArray().Select(h => h.GetString()!)
            .Where(n => search is null || n.Contains(search, StringComparison.OrdinalIgnoreCase));
        return string.Join('\n', names);
    }

    [McpServerTool(Name = "obs_stream")]
    [Description("Streaming: start | stop | toggle | status.")]
    public async Task<string> Stream([Description("start | stop | toggle | status")] string action = "status", CancellationToken ct = default)
    {
        switch (action.ToLowerInvariant())
        {
            case "start": await obs.RequestAsync("StartStream", null, ct); return "Stream starting.";
            case "stop": await obs.RequestAsync("StopStream", null, ct); return "Stream stopped.";
            case "toggle": return B(await obs.RequestAsync("ToggleStream", null, ct), "outputActive") ? "Stream starting." : "Stream stopped.";
            case "status":
                var s = await obs.RequestAsync("GetStreamStatus", null, ct);
                return B(s, "outputActive") ? $"LIVE {S(s, "outputTimecode")}, skipped {I(s, "outputSkippedFrames")}/{I(s, "outputTotalFrames")} frames" : "Not streaming.";
            default: throw new McpException("action must be start, stop, toggle or status.");
        }
    }

    [McpServerTool(Name = "obs_request")]
    [Description("Send any obs-websocket v5 request (full protocol: https://github.com/obsproject/obs-websocket/blob/master/docs/generated/protocol.md), e.g. GetInputSettings, SetInputSettings, SetSceneItemTransform, StartVirtualCam, SetCurrentSceneTransition, TriggerMediaInputAction, OpenInputPropertiesDialog, GetProfileParameter/SetProfileParameter (Output settings), SetStudioModeEnabled. Returns the response JSON.")]
    public async Task<string> Request(
        [Description("Request type, e.g. \"GetInputSettings\".")] string request_type,
        [Description("Request data object, e.g. {\"inputName\":\"Mic/Aux\"}.")] JsonElement? data = null,
        CancellationToken ct = default)
    {
        JsonObject? d = data is { ValueKind: JsonValueKind.Object } o ? JsonNode.Parse(o.GetRawText())!.AsObject() : null;
        var r = await obs.RequestAsync(request_type, d, ct);
        return JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true });
    }

    private async Task<bool> WaitActiveAsync(string statusRequest, bool active, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            if (B(await obs.RequestAsync(statusRequest, null, ct), "outputActive") == active) return true;
            await Task.Delay(250, ct);
        }
        return false;
    }

    private async Task<JsonElement?> Try(string request, CancellationToken ct)
    {
        try { return await obs.RequestAsync(request, null, ct); }
        catch (McpException) { return null; }
    }

    private static string S(JsonElement e, string p, string fallback = "")
        => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
    private static bool B(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;
    private static double D(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    private static int I(JsonElement e, string p) => (int)D(e, p);
    private static string Fps(JsonElement v) => (D(v, "fpsNumerator") / Math.Max(1, D(v, "fpsDenominator"))).ToString("0.##", CultureInfo.InvariantCulture);
}
