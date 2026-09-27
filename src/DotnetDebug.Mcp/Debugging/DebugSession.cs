using System.Diagnostics;
using ClrDebug;
using Microsoft.Extensions.Logging;

namespace DotnetDebug.Mcp.Debugging;

/// <summary>
/// A single ICorDebug debugging session bound to one debuggee process. Each
/// session owns its own <see cref="CorDebug"/> instance and managed callback, so
/// many sessions can run concurrently and independently. All ICorDebug control
/// calls (Continue/Stop/Step) are made outside <see cref="_gate"/> because they
/// can synchronously dispatch callbacks that need the state locks.
/// </summary>
public sealed partial class DebugSession : IDisposable
{
    private sealed class Bp
    {
        public required int Id;
        public required string File;
        public required int RequestedLine;
        public bool Bound;
        public int? ResolvedLine;
        public string? Module;
        public string? Error;
        public CorDebugFunctionBreakpoint? Native;
    }

    public string Id { get; }

    private readonly ILogger _logger;
    private readonly SymbolCache _symbols = new();
    private readonly object _gate = new();       // guards ICorDebug object references
    private readonly object _stateGate = new();   // guards session state fields

    private DbgShim? _dbgShim;
    private CorDebug? _corDebug;
    private CorDebugProcess? _process;
    private Process? _child;                       // launched child (for I/O + kill fallback)
    private CorDebugManagedCallback? _callback;

    // Modules seen via OnLoadModule, used for breakpoint binding and symbol lookup.
    private readonly List<(string Path, CorDebugModule Module)> _modules = new();
    private readonly List<Bp> _breakpoints = new();
    private int _nextBpId = 1;

    // Launch/startup coordination.
    private IntPtr _startupToken;
    private RuntimeStartupCallback? _startupDelegate;   // keep alive for native side
    private TaskCompletionSource<bool>? _startupTcs;
    private bool _stopAtEntry;
    private bool _entryHandled;
    private int _pid;

    // State.
    private SessionState _state = SessionState.Starting;
    private PauseReason _reason = PauseReason.None;
    private int? _activeThreadId;
    private SourceLocation? _location;
    private string? _exType;
    private string? _exMessage;
    private int? _exitCode;
    private StopInfo _lastStop;
    private TaskCompletionSource<StopInfo> _stopTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DebugSession(string id, ILogger logger)
    {
        Id = id;
        _logger = logger;
        _lastStop = new StopInfo(SessionState.Starting, PauseReason.None, null, null, null, null, null);
    }

    public int Pid => _pid;

    // ── Launch / Attach ──────────────────────────────────────────────────────

    public async Task<StopInfo> AttachAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        _pid = pid;
        await Task.Run(() =>
        {
            _dbgShim = DbgShimLoader.Load();
            var clrs = _dbgShim.EnumerateCLRs(pid);
            if (clrs.Items.Length == 0)
                throw new InvalidOperationException($"Process {pid} has no loaded CLR (not a .NET process?).");

            var runtime = clrs.Items[0];
            var version = _dbgShim.CreateVersionStringFromModule(pid, runtime.Path);
            var corDebug = _dbgShim.CreateDebuggingInterfaceFromVersionEx(CorDebugInterfaceVersion.CorDebugVersion_4_0, version);
            corDebug.Initialize();
            _callback = BuildCallback();
            corDebug.SetManagedHandler(_callback);
            lock (_gate) _corDebug = corDebug;

            var process = corDebug.DebugActiveProcess(pid, win32Attach: false);
            lock (_gate) _process = process;
        }, ct);

        SetRunning();
        // An attach leaves the process running; surface the current status.
        return Status();
    }

    public async Task<StopInfo> LaunchAsync(
        string program, string[] args, string? cwd,
        IReadOnlyDictionary<string, string>? env, bool stopAtEntry, TimeSpan timeout, CancellationToken ct)
    {
        _stopAtEntry = stopAtEntry;
        _dbgShim = DbgShimLoader.Load();

        var isDll = program.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var startInfo = new ProcessStartInfo
        {
            FileName = isDll ? "dotnet" : program,
            WorkingDirectory = string.IsNullOrEmpty(cwd) ? Path.GetDirectoryName(Path.GetFullPath(program)) : cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (isDll)
            startInfo.ArgumentList.Add(program);
        foreach (var a in args)
            startInfo.ArgumentList.Add(a);
        if (env is not null)
            foreach (var (k, v) in env)
                startInfo.Environment[k] = v;

        _startupTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _child = new Process { StartInfo = startInfo };
        _child.Start();
        _pid = _child.Id;

        _startupDelegate = OnRuntimeStartup;
        _startupToken = _dbgShim.RegisterForRuntimeStartup(_pid, _startupDelegate, IntPtr.Zero);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await _startupTcs.Task.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            TryUnregisterStartup();
            try { _child.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException($"Timed out waiting for the CLR in '{program}' to start.");
        }

        if (stopAtEntry)
        {
            // Wait until the entry breakpoint is hit (or the process exits).
            return await WaitAsync((int)timeout.TotalMilliseconds, ct);
        }

        return Status();
    }

    private void OnRuntimeStartup(CorDebug? pCordb, IntPtr parameter, HRESULT hr)
    {
        try
        {
            if (hr != HRESULT.S_OK || pCordb is null)
            {
                _startupTcs?.TrySetException(new InvalidOperationException($"CLR startup failed: {hr}"));
                return;
            }

            pCordb.Initialize();
            _callback = BuildCallback();
            pCordb.SetManagedHandler(_callback);
            lock (_gate) _corDebug = pCordb;

            var process = pCordb.DebugActiveProcess(_pid, win32Attach: false);
            lock (_gate) _process = process;

            SetRunning();
            _startupTcs?.TrySetResult(true);
        }
        catch (Exception ex)
        {
            _startupTcs?.TrySetException(ex);
        }
    }

    // ── Managed callback wiring ──────────────────────────────────────────────

    private CorDebugManagedCallback BuildCallback()
    {
        var cb = new CorDebugManagedCallback();

        cb.OnCreateProcess += (_, e) => Continue(e.Controller);
        cb.OnCreateAppDomain += (_, e) => { try { e.AppDomain.Attach(); } catch { } Continue(e.Controller); };
        cb.OnExitAppDomain += (_, e) => Continue(e.Controller);
        cb.OnLoadAssembly += (_, e) => Continue(e.Controller);
        cb.OnUnloadAssembly += (_, e) => Continue(e.Controller);
        cb.OnNameChange += (_, e) => Continue(e.Controller);
        cb.OnCreateThread += (_, e) => Continue(e.Controller);
        cb.OnExitThread += (_, e) => Continue(e.Controller);

        cb.OnLoadModule += (_, e) => { OnModuleLoaded(e.Module); Continue(e.Controller); };
        cb.OnUnloadModule += (_, e) => Continue(e.Controller);

        cb.OnBreakpoint += (_, e) =>
        {
            var reason = _stopAtEntry && !_entryHandled ? PauseReason.Entry : PauseReason.Breakpoint;
            _entryHandled = true;
            var loc = GetLocation(e.Thread);
            SetPaused(reason, ThreadId(e.Thread), loc, null, null);
        };

        cb.OnStepComplete += (_, e) =>
        {
            var loc = GetLocation(e.Thread);
            SetPaused(PauseReason.Step, ThreadId(e.Thread), loc, null, null);
        };

        cb.OnException2 += (_, e) =>
        {
            var unhandled = e.EventType == CorDebugExceptionCallbackType.DEBUG_EXCEPTION_UNHANDLED;
            if (!unhandled)
            {
                // Let first-chance exceptions flow; only stop the world when unhandled.
                Continue(e.Controller);
                return;
            }
            var (exType, exMsg) = GetExceptionInfo(e.Thread);
            var loc = GetLocation(e.Thread);
            SetPaused(PauseReason.Exception, ThreadId(e.Thread), loc, exType, exMsg);
        };

        cb.OnExitProcess += (_, e) =>
        {
            int? code = null;
            try { code = _child?.HasExited == true ? _child.ExitCode : null; } catch { }
            SetExited(code);
        };

        return cb;
    }

    private void OnModuleLoaded(CorDebugModule module)
    {
        string path;
        try { path = module.Name; } catch { return; }

        lock (_gate)
            _modules.Add((path, module));

        // Bind any pending source breakpoints that live in this module.
        lock (_breakpoints)
        {
            foreach (var bp in _breakpoints.Where(b => !b.Bound))
                TryBind(bp, path, module);
        }

        // Set the entry-point breakpoint the first time the entry module loads.
        if (_stopAtEntry && !_entryHandled)
        {
            var token = _symbols.GetEntryPointToken(path);
            if (token != 0)
            {
                try
                {
                    var fn = module.GetFunctionFromToken(new mdMethodDef(token));
                    var native = fn.ILCode.CreateBreakpoint(0);
                    native.Activate(true);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[{Id}] failed to set entry breakpoint", Id);
                }
            }
        }
    }

    private void Continue(CorDebugController controller)
    {
        try { controller.Continue(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "[{Id}] Continue in callback failed", Id); }
    }

    // ── Control ──────────────────────────────────────────────────────────────

    public void Resume()
    {
        CorDebugProcess process;
        lock (_gate)
        {
            if (_process is null) throw new InvalidOperationException("Session is not attached.");
            process = _process;
        }
        if (State != SessionState.Paused) throw new InvalidOperationException("Session is not paused.");
        SetRunning();
        process.Continue(false);
    }

    public bool Pause()
    {
        CorDebugProcess process;
        lock (_gate)
        {
            if (_process is null) return false;
            process = _process;
        }
        if (State != SessionState.Running) return false;
        try { process.Stop(3000); }
        catch (Exception ex) { _logger.LogDebug(ex, "[{Id}] Stop failed", Id); return false; }

        // Pick an active managed thread for context.
        var thread = FirstManagedThread(process);
        var loc = thread is null ? null : GetLocation(thread);
        SetPaused(PauseReason.UserPause, thread is null ? null : ThreadId(thread), loc, null, null);
        return true;
    }

    public void Step(StepKind kind)
    {
        CorDebugProcess process;
        CorDebugThread thread;
        lock (_gate)
        {
            if (_process is null) throw new InvalidOperationException("Session is not attached.");
            process = _process;
            if (_activeThreadId is null) throw new InvalidOperationException("No active thread.");
            thread = GetThreadById(process, _activeThreadId.Value)
                     ?? throw new InvalidOperationException("Active thread not found.");
        }
        if (State != SessionState.Paused) throw new InvalidOperationException("Session is not paused.");

        if (thread.ActiveFrame is not CorDebugILFrame frame)
            throw new InvalidOperationException("Active frame is not managed; cannot step.");

        var stepper = frame.CreateStepper();
        switch (kind)
        {
            case StepKind.In: stepper.Step(true); break;
            case StepKind.Over: stepper.Step(false); break;
            case StepKind.Out: stepper.StepOut(); break;
        }

        SetRunning();
        process.Continue(false);
    }

    public async Task<StopInfo> WaitAsync(int timeoutMs, CancellationToken ct)
    {
        Task<StopInfo> task;
        lock (_stateGate)
        {
            if (_state is SessionState.Paused or SessionState.Exited)
                return _lastStop;
            task = _stopTcs.Task;
        }
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct);
        }
        catch (TimeoutException)
        {
            return Status();
        }
    }

    // ── Breakpoints ──────────────────────────────────────────────────────────

    public BreakpointInfo AddBreakpoint(string file, int line)
    {
        var bp = new Bp { Id = _nextBpId++, File = file, RequestedLine = line };
        lock (_breakpoints)
            _breakpoints.Add(bp);

        List<(string Path, CorDebugModule Module)> modulesSnapshot;
        lock (_gate)
            modulesSnapshot = _modules.ToList();

        foreach (var (path, module) in modulesSnapshot)
        {
            if (TryBind(bp, path, module))
                break;
        }

        if (!bp.Bound && bp.Error is null)
            bp.Error = "Pending: no loaded module contains this source line yet.";
        return ToInfo(bp);
    }

    private bool TryBind(Bp bp, string modulePath, CorDebugModule module)
    {
        var hit = _symbols.FindByLine(modulePath, bp.File, bp.RequestedLine);
        if (hit is null)
            return false;
        try
        {
            var fn = module.GetFunctionFromToken(new mdMethodDef(hit.Value.MethodToken));
            var native = fn.ILCode.CreateBreakpoint(hit.Value.IlOffset);
            native.Activate(true);
            bp.Native = native;
            bp.Bound = true;
            bp.ResolvedLine = hit.Value.ResolvedLine;
            bp.Module = Path.GetFileName(modulePath);
            bp.Error = null;
            return true;
        }
        catch (Exception ex)
        {
            bp.Error = $"Binding failed: {ex.Message}";
            return false;
        }
    }

    public bool RemoveBreakpoint(int id)
    {
        Bp? bp;
        lock (_breakpoints)
        {
            bp = _breakpoints.FirstOrDefault(b => b.Id == id);
            if (bp is null) return false;
            _breakpoints.Remove(bp);
        }
        try { bp.Native?.Activate(false); } catch { }
        return true;
    }

    public IReadOnlyList<BreakpointInfo> ListBreakpoints()
    {
        lock (_breakpoints)
            return _breakpoints.Select(ToInfo).ToList();
    }

    private static BreakpointInfo ToInfo(Bp b) =>
        new(b.Id, b.File, b.RequestedLine, b.Bound, b.ResolvedLine, b.Module, b.Error);

    // ── Inspection ───────────────────────────────────────────────────────────

    public IReadOnlyList<FrameInfo> StackTrace(int? threadId, int maxFrames)
    {
        var frames = new List<FrameInfo>();
        CorDebugProcess process;
        lock (_gate)
        {
            if (_process is null) return frames;
            process = _process;
        }
        var thread = threadId is null ? FirstManagedThread(process) : GetThreadById(process, threadId.Value);
        if (thread is null) return frames;

        var index = 0;
        foreach (var chain in EnumerateChains(thread))
        {
            bool managed;
            try { managed = chain.IsManaged; } catch { continue; }
            if (!managed) continue;

            foreach (var frame in EnumerateFrames(chain))
            {
                if (index >= maxFrames) return frames;
                var info = DescribeFrame(frame, index);
                if (info is not null) { frames.Add(info); index++; }
            }
        }
        return frames;
    }

    public IReadOnlyList<ThreadInfo> Threads()
    {
        var list = new List<ThreadInfo>();
        CorDebugProcess process;
        lock (_gate)
        {
            if (_process is null) return list;
            process = _process;
        }
        foreach (var thread in EnumerateThreads(process))
        {
            int tid;
            try { tid = thread.Id; } catch { continue; }
            var loc = GetLocation(thread);
            var state = ThreadStateText(thread);
            list.Add(new ThreadInfo(tid, state, tid == _activeThreadId, loc?.Function, loc?.File, loc?.Line ?? 0));
        }
        return list;
    }

    public IReadOnlyList<VarInfo> Variables(int? threadId, int frameIndex)
    {
        var list = new List<VarInfo>();
        CorDebugProcess process;
        lock (_gate)
        {
            if (_process is null) return list;
            process = _process;
        }
        var thread = threadId is null ? FirstManagedThread(process) : GetThreadById(process, threadId.Value);
        if (thread is null) return list;

        var frame = NthManagedFrame(thread, frameIndex);
        if (frame is null) return list;

        var function = frame.Function;
        var module = function.Module;
        string modulePath;
        try { modulePath = module.Name; } catch { modulePath = string.Empty; }
        var methodToken = TokenOf(function);

        // Arguments.
        var paramNames = GetParameterNames(module, methodToken);
        var argIndex = 0;
        foreach (var value in EnumerateArguments(frame))
        {
            var name = argIndex < paramNames.Count ? paramNames[argIndex] : $"arg{argIndex}";
            var kind = argIndex == 0 && name == "this" ? "this" : "arg";
            var (type, text) = FormatValue(value);
            list.Add(new VarInfo(name, kind, type, text));
            argIndex++;
        }

        // Locals.
        var localNames = _symbols.GetLocalNames(modulePath, methodToken);
        var localIndex = 0;
        foreach (var value in EnumerateLocals(frame))
        {
            var name = localNames.TryGetValue(localIndex, out var n) ? n : $"local{localIndex}";
            var (type, text) = FormatValue(value);
            list.Add(new VarInfo(name, "local", type, text));
            localIndex++;
        }

        return list;
    }

    // ── Teardown ─────────────────────────────────────────────────────────────

    public void Detach()
    {
        CorDebugProcess? process;
        lock (_gate) process = _process;
        try { if (State == SessionState.Paused) process?.Continue(false); } catch { }
        try { process?.Detach(); } catch (Exception ex) { _logger.LogDebug(ex, "[{Id}] Detach failed", Id); }
        Cleanup();
        SetExited(null);
    }

    public void Terminate()
    {
        CorDebugProcess? process;
        lock (_gate) process = _process;
        try
        {
            if (State == SessionState.Paused && _reason != PauseReason.Exception)
                process?.Continue(false);
        }
        catch { }
        try { process?.Terminate(0); }
        catch
        {
            try { _child?.Kill(entireProcessTree: true); } catch { }
        }
        Cleanup();
        SetExited(_exitCode);
    }

    private void Cleanup()
    {
        TryUnregisterStartup();
        try { _corDebug?.Terminate(); } catch { }
        lock (_gate)
        {
            _corDebug = null;
            _process = null;
            _modules.Clear();
        }
    }

    private void TryUnregisterStartup()
    {
        if (_startupToken != IntPtr.Zero)
        {
            try { _dbgShim?.UnregisterForRuntimeStartup(_startupToken); } catch { }
            _startupToken = IntPtr.Zero;
        }
        _startupDelegate = null;
    }

    public void Dispose()
    {
        try { Terminate(); } catch { }
        _symbols.Dispose();
        try { _child?.Dispose(); } catch { }
    }

    // ── State helpers ────────────────────────────────────────────────────────

    public SessionState State { get { lock (_stateGate) return _state; } }

    public StopInfo Status()
    {
        lock (_stateGate)
            return new StopInfo(_state, _reason, _activeThreadId, _location, _exType, _exMessage, _exitCode);
    }

    private void SetRunning()
    {
        lock (_stateGate)
        {
            _state = SessionState.Running;
            _reason = PauseReason.None;
            _activeThreadId = null;
            _location = null;
            _exType = null;
            _exMessage = null;
            _stopTcs = new TaskCompletionSource<StopInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void SetPaused(PauseReason reason, int? threadId, SourceLocation? location, string? exType, string? exMessage)
    {
        TaskCompletionSource<StopInfo> tcs;
        StopInfo stop;
        lock (_stateGate)
        {
            _state = SessionState.Paused;
            _reason = reason;
            _activeThreadId = threadId;
            _location = location;
            _exType = exType;
            _exMessage = exMessage;
            stop = new StopInfo(_state, _reason, _activeThreadId, _location, _exType, _exMessage, null);
            _lastStop = stop;
            tcs = _stopTcs;
        }
        tcs.TrySetResult(stop);
    }

    private void SetExited(int? code)
    {
        TaskCompletionSource<StopInfo> tcs;
        StopInfo stop;
        lock (_stateGate)
        {
            _state = SessionState.Exited;
            _reason = PauseReason.None;
            _activeThreadId = null;
            _location = null;
            _exitCode = code;
            stop = new StopInfo(_state, _reason, null, null, _exType, _exMessage, code);
            _lastStop = stop;
            tcs = _stopTcs;
        }
        tcs.TrySetResult(stop);
    }
}
