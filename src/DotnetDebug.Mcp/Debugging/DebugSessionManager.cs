using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DotnetDebug.Mcp.Debugging;

/// <summary>
/// Owns every concurrent <see cref="DebugSession"/>. Sessions are keyed by a
/// short id ("s1", "s2", …) so an agent can drive several debuggees at once and
/// route each tool call to the right one.
/// </summary>
public sealed class DebugSessionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, DebugSession> _sessions = new();
    private readonly ILoggerFactory _loggerFactory;
    private int _counter;

    public DebugSessionManager(ILoggerFactory loggerFactory) => _loggerFactory = loggerFactory;

    public IReadOnlyCollection<DebugSession> Sessions => _sessions.Values.ToList();

    public async Task<(DebugSession Session, StopInfo Status)> LaunchAsync(
        string program, string[] args, string? cwd,
        IReadOnlyDictionary<string, string>? env, bool stopAtEntry, TimeSpan timeout, CancellationToken ct)
    {
        var session = NewSession();
        try
        {
            var status = await session.LaunchAsync(program, args, cwd, env, stopAtEntry, timeout, ct);
            return (session, status);
        }
        catch
        {
            _sessions.TryRemove(session.Id, out _);
            session.Dispose();
            throw;
        }
    }

    public async Task<(DebugSession Session, StopInfo Status)> AttachAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        var session = NewSession();
        try
        {
            var status = await session.AttachAsync(pid, timeout, ct);
            return (session, status);
        }
        catch
        {
            _sessions.TryRemove(session.Id, out _);
            session.Dispose();
            throw;
        }
    }

    private DebugSession NewSession()
    {
        var id = $"s{Interlocked.Increment(ref _counter)}";
        var session = new DebugSession(id, _loggerFactory.CreateLogger($"DebugSession.{id}"));
        _sessions[id] = session;
        return session;
    }

    /// <summary>Resolves a session by id, or the only session when the id is omitted.</summary>
    public DebugSession Resolve(string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            return _sessions.TryGetValue(id, out var s)
                ? s
                : throw new KeyNotFoundException($"No session '{id}'. Active: {ActiveIds()}");
        }

        var all = _sessions.Values.ToList();
        return all.Count switch
        {
            1 => all[0],
            0 => throw new InvalidOperationException("No active debug sessions. Launch or attach first."),
            _ => throw new InvalidOperationException($"Multiple sessions active ({ActiveIds()}); pass a session id."),
        };
    }

    public void Close(string id, bool terminate)
    {
        if (!_sessions.TryRemove(id, out var session))
            return;
        if (terminate) session.Terminate();
        else session.Detach();
        session.Dispose();
    }

    private string ActiveIds() => _sessions.Count == 0 ? "(none)" : string.Join(", ", _sessions.Keys.OrderBy(k => k));

    /// <summary>Enumerates running managed (.NET) processes that can be attached to.</summary>
    public static IReadOnlyList<ManagedProcessInfo> ListManagedProcesses()
    {
        var self = Environment.ProcessId;
        var list = new List<ManagedProcessInfo>();
        foreach (var p in Process.GetProcesses())
        {
            if (p.Id == self) { p.Dispose(); continue; }
            try
            {
                if (!IsManaged(p)) continue;
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }
                list.Add(new ManagedProcessInfo(p.Id, p.ProcessName, path));
            }
            catch { /* access denied / exited */ }
            finally { p.Dispose(); }
        }
        return list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsManaged(Process process)
    {
        try
        {
            foreach (ProcessModule module in process.Modules)
            {
                var name = module.ModuleName;
                if (string.Equals(name, "coreclr.dll", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "clr.dll", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
        {
            try { session.Dispose(); } catch { }
        }
        _sessions.Clear();
    }
}
