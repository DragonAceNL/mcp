namespace DotnetDebug.Mcp.Debugging;

/// <summary>High-level lifecycle state of a single debug session.</summary>
public enum SessionState
{
    Starting,
    Running,
    Paused,
    Exited,
}

/// <summary>Why the debuggee is currently paused.</summary>
public enum PauseReason
{
    None,
    Entry,
    Breakpoint,
    Step,
    Exception,
    UserPause,
}

/// <summary>Requested stepping granularity.</summary>
public enum StepKind
{
    In,
    Over,
    Out,
}

/// <summary>A resolved source position.</summary>
public sealed record SourceLocation(string? File, int Line, string Function, string Module);

/// <summary>Snapshot describing why/where a session stopped, returned to the agent.</summary>
public sealed record StopInfo(
    SessionState State,
    PauseReason Reason,
    int? ThreadId,
    SourceLocation? Location,
    string? ExceptionType,
    string? ExceptionMessage,
    int? ExitCode);

/// <summary>A single managed stack frame.</summary>
public sealed record FrameInfo(int Index, string Function, string Module, string? File, int Line);

/// <summary>A managed thread in the debuggee.</summary>
public sealed record ThreadInfo(int Id, string State, bool IsActive, string? Function, string? File, int Line);

/// <summary>A local, argument, or <c>this</c> value.</summary>
public sealed record VarInfo(string Name, string Kind, string Type, string Value);

/// <summary>A source breakpoint and its binding status.</summary>
public sealed record BreakpointInfo(int Id, string File, int RequestedLine, bool Bound, int? ResolvedLine, string? Module, string? Error);

/// <summary>A candidate managed process to attach to.</summary>
public sealed record ManagedProcessInfo(int Pid, string Name, string? Path);
