using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotnetDebug.Mcp.Debugging;
using ModelContextProtocol.Server;

namespace DotnetDebug.Mcp;

/// <summary>
/// MCP tools for interactive .NET debugging via ICorDebug. All responses are
/// compact JSON so an agent can parse state without scraping prose. Every tool
/// takes an optional <c>session</c> id; when only one session exists it may be
/// omitted. Multiple sessions can run at once — launch/attach return the id to
/// pass back in.
/// </summary>
[McpServerToolType]
public sealed class DebugTools(DebugSessionManager manager)
{
    private const string SessionDesc = "Debug session id (e.g. \"s1\"). Optional when exactly one session is active.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    // ── Discovery ────────────────────────────────────────────────────────────

    [McpServerTool(Name = "debug_list_processes")]
    [Description("List running managed (.NET) processes that can be attached to, with pid, name, and path.")]
    public string ListProcesses()
        => Json(DebugSessionManager.ListManagedProcesses());

    [McpServerTool(Name = "debug_list_sessions")]
    [Description("List active debug sessions with their id, target pid, and current state.")]
    public string ListSessions()
        => Json(manager.Sessions.Select(s => new { session = s.Id, pid = s.Pid, state = s.State.ToString() }));

    // ── Start / attach ───────────────────────────────────────────────────────

    [McpServerTool(Name = "debug_launch")]
    [Description("Launch a .NET program (an .exe, or a .dll run via 'dotnet') under the debugger and return a new session id. Set stopAtEntry to pause at the managed entry point so you can set breakpoints first.")]
    public async Task<string> Launch(
        [Description("Path to the executable or .dll to launch")] string program,
        [Description("Command-line arguments")] string[]? args = null,
        [Description("Working directory (defaults to the program's folder)")] string? cwd = null,
        [Description("Pause at the managed entry point (Main) so breakpoints can be set")] bool stopAtEntry = false,
        [Description("Timeout in milliseconds to wait for the CLR to start (default 30000)")] int timeoutMs = 30000,
        CancellationToken ct = default)
    {
        if (!File.Exists(program))
            return Json(new { error = $"Program not found: {program}" });
        try
        {
            var (session, status) = await manager.LaunchAsync(
                program, args ?? [], cwd, null, stopAtEntry, TimeSpan.FromMilliseconds(timeoutMs), ct);
            return Json(new { session = session.Id, pid = session.Pid, status });
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    [McpServerTool(Name = "debug_attach")]
    [Description("Attach the debugger to a running .NET process by pid and return a new session id.")]
    public async Task<string> Attach(
        [Description("Process id to attach to")] int pid,
        [Description("Timeout in milliseconds (default 30000)")] int timeoutMs = 30000,
        CancellationToken ct = default)
    {
        try
        {
            var (session, status) = await manager.AttachAsync(pid, TimeSpan.FromMilliseconds(timeoutMs), ct);
            return Json(new { session = session.Id, pid = session.Pid, status });
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    // ── Status / breakpoints ──────────────────────────────────────────────────

    [McpServerTool(Name = "debug_status")]
    [Description("Get a session's current state, pause reason, active thread, and source location.")]
    public string Status([Description(SessionDesc)] string? session = null)
        => Run(session, s => s.Status());

    [McpServerTool(Name = "debug_set_breakpoint")]
    [Description("Set a source breakpoint at file:line. Binds immediately if the module is loaded, otherwise stays pending until it loads.")]
    public string SetBreakpoint(
        [Description("Source file name or path (e.g. Program.cs)")] string file,
        [Description("1-based line number")] int line,
        [Description(SessionDesc)] string? session = null)
        => Run(session, s => s.AddBreakpoint(file, line));

    [McpServerTool(Name = "debug_list_breakpoints")]
    [Description("List a session's breakpoints and whether each is bound.")]
    public string ListBreakpoints([Description(SessionDesc)] string? session = null)
        => Run(session, s => s.ListBreakpoints());

    [McpServerTool(Name = "debug_remove_breakpoint")]
    [Description("Remove a breakpoint by its id.")]
    public string RemoveBreakpoint(
        [Description("Breakpoint id from debug_set_breakpoint")] int id,
        [Description(SessionDesc)] string? session = null)
        => Run(session, s => new { removed = s.RemoveBreakpoint(id) });

    // ── Execution control ─────────────────────────────────────────────────────

    [McpServerTool(Name = "debug_continue")]
    [Description("Resume a paused session. Use debug_wait afterward to block until the next stop.")]
    public string Continue([Description(SessionDesc)] string? session = null)
        => Run(session, s => { s.Resume(); return s.Status(); });

    [McpServerTool(Name = "debug_pause")]
    [Description("Pause a running session (break into the debugger).")]
    public string Pause([Description(SessionDesc)] string? session = null)
        => Run(session, s => new { paused = s.Pause(), status = s.Status() });

    [McpServerTool(Name = "debug_step")]
    [Description("Step the active thread. kind = in | over | out. Returns the stop location once the step completes.")]
    public async Task<string> Step(
        [Description("in | over | out")] string kind,
        [Description(SessionDesc)] string? session = null,
        [Description("Timeout in milliseconds to wait for the step to complete (default 15000)")] int timeoutMs = 15000,
        CancellationToken ct = default)
    {
        if (!TryParseStep(kind, out var stepKind))
            return Json(new { error = "kind must be one of: in, over, out" });
        try
        {
            var s = manager.Resolve(session);
            s.Step(stepKind);
            var stop = await s.WaitAsync(timeoutMs, ct);
            return Json(stop);
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    [McpServerTool(Name = "debug_wait")]
    [Description("Block until the session next pauses (breakpoint, step, unhandled exception) or exits, or until the timeout elapses.")]
    public async Task<string> Wait(
        [Description(SessionDesc)] string? session = null,
        [Description("Timeout in milliseconds (default 30000)")] int timeoutMs = 30000,
        CancellationToken ct = default)
    {
        try
        {
            var s = manager.Resolve(session);
            var stop = await s.WaitAsync(timeoutMs, ct);
            return Json(stop);
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    // ── Inspection ────────────────────────────────────────────────────────────

    [McpServerTool(Name = "debug_stacktrace")]
    [Description("Get the managed call stack of a thread (defaults to the active thread) while paused.")]
    public string StackTrace(
        [Description(SessionDesc)] string? session = null,
        [Description("Thread id (defaults to the active/paused thread)")] int? thread = null,
        [Description("Maximum frames to return (default 40)")] int maxFrames = 40)
        => Run(session, s => s.StackTrace(thread, maxFrames));

    [McpServerTool(Name = "debug_threads")]
    [Description("List the managed threads of a session with their state and current location.")]
    public string Threads([Description(SessionDesc)] string? session = null)
        => Run(session, s => s.Threads());

    [McpServerTool(Name = "debug_variables")]
    [Description("Get locals, arguments, and 'this' for a stack frame (default: top frame of the active thread) while paused.")]
    public string Variables(
        [Description(SessionDesc)] string? session = null,
        [Description("Thread id (defaults to the active thread)")] int? thread = null,
        [Description("Frame index, 0 = topmost (default 0)")] int frame = 0)
        => Run(session, s => s.Variables(thread, frame));

    // ── Teardown ──────────────────────────────────────────────────────────────

    [McpServerTool(Name = "debug_detach")]
    [Description("Detach the debugger and let the process keep running, then close the session.")]
    public string Detach([Description(SessionDesc)] string? session = null)
    {
        try
        {
            var s = manager.Resolve(session);
            manager.Close(s.Id, terminate: false);
            return Json(new { detached = s.Id });
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    [McpServerTool(Name = "debug_terminate")]
    [Description("Kill the debuggee and close the session.")]
    public string Terminate([Description(SessionDesc)] string? session = null)
    {
        try
        {
            var s = manager.Resolve(session);
            manager.Close(s.Id, terminate: true);
            return Json(new { terminated = s.Id });
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string Run<T>(string? session, Func<DebugSession, T> action)
    {
        try
        {
            var s = manager.Resolve(session);
            return Json(action(s));
        }
        catch (Exception ex)
        {
            return Json(new { error = ex.Message });
        }
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static bool TryParseStep(string kind, out StepKind stepKind)
    {
        switch (kind.Trim().ToLowerInvariant())
        {
            case "in": stepKind = StepKind.In; return true;
            case "over": stepKind = StepKind.Over; return true;
            case "out": stepKind = StepKind.Out; return true;
            default: stepKind = StepKind.Over; return false;
        }
    }
}
