using System.Runtime.InteropServices;
using ClrDebug;

namespace DotnetDebug.Mcp.Debugging;

/// <summary>
/// ICorDebug-detail helpers for <see cref="DebugSession"/>: enumeration wrappers,
/// frame/thread description, metadata name lookup, and value formatting. Every
/// helper is defensive — ICorDebug throws readily when the target moves — so
/// inspection degrades gracefully instead of tearing down the session.
/// </summary>
public sealed partial class DebugSession
{
    private static IEnumerable<CorDebugChain> EnumerateChains(CorDebugThread thread)
    {
        try { return thread.Chains; }
        catch { return Array.Empty<CorDebugChain>(); }
    }

    private static IEnumerable<CorDebugFrame> EnumerateFrames(CorDebugChain chain)
    {
        try { return chain.Frames; }
        catch { return Array.Empty<CorDebugFrame>(); }
    }

    private static IEnumerable<CorDebugThread> EnumerateThreads(CorDebugProcess process)
    {
        try { return process.Threads; }
        catch { return Array.Empty<CorDebugThread>(); }
    }

    private static IEnumerable<CorDebugValue> EnumerateArguments(CorDebugILFrame frame)
    {
        try { return frame.EnumerateArguments(); }
        catch { return Array.Empty<CorDebugValue>(); }
    }

    private static IEnumerable<CorDebugValue> EnumerateLocals(CorDebugILFrame frame)
    {
        try { return frame.EnumerateLocalVariables(); }
        catch { return Array.Empty<CorDebugValue>(); }
    }

    private static int? ThreadId(CorDebugThread thread)
    {
        try { return thread.Id; }
        catch { return null; }
    }

    private CorDebugThread? FirstManagedThread(CorDebugProcess process)
    {
        CorDebugThread? fallback = null;
        foreach (var thread in EnumerateThreads(process))
        {
            fallback ??= thread;
            try { if (thread.ActiveFrame is CorDebugILFrame) return thread; }
            catch { /* no managed frame on this thread */ }
        }
        return fallback;
    }

    private CorDebugThread? GetThreadById(CorDebugProcess process, int id)
    {
        foreach (var thread in EnumerateThreads(process))
        {
            if (ThreadId(thread) == id) return thread;
        }
        return null;
    }

    private CorDebugILFrame? NthManagedFrame(CorDebugThread thread, int n)
    {
        var i = 0;
        foreach (var chain in EnumerateChains(thread))
        {
            bool managed;
            try { managed = chain.IsManaged; } catch { continue; }
            if (!managed) continue;
            foreach (var frame in EnumerateFrames(chain))
            {
                if (frame is CorDebugILFrame ilf)
                {
                    if (i == n) return ilf;
                    i++;
                }
            }
        }
        return null;
    }

    private FrameInfo? DescribeFrame(CorDebugFrame frame, int index)
    {
        var loc = DescribeLocation(frame);
        return loc is null ? null : new FrameInfo(index, loc.Function, loc.Module, loc.File, loc.Line);
    }

    private SourceLocation? DescribeLocation(CorDebugFrame frame)
    {
        CorDebugFunction function;
        try { function = frame.Function; }
        catch { return null; }

        var module = function.Module;
        string path;
        try { path = module.Name; } catch { path = string.Empty; }
        var token = TokenOf(function);

        int? il = null;
        if (frame is CorDebugILFrame ilf)
        {
            try { il = (int)ilf.IP.pnOffset; }
            catch { /* no IP */ }
        }

        var func = MethodName(function);
        string? file = null;
        var line = 0;
        if (il.HasValue)
        {
            var mapped = _symbols.FindLocation(path, token, il.Value);
            if (mapped is not null) { file = mapped.Value.File; line = mapped.Value.Line; }
        }

        return new SourceLocation(file, line, func, Path.GetFileName(path));
    }

    private SourceLocation? GetLocation(CorDebugThread thread)
    {
        CorDebugFrame? active = null;
        try { active = thread.ActiveFrame; } catch { }
        if (active is CorDebugILFrame) return DescribeLocation(active);

        foreach (var chain in EnumerateChains(thread))
        {
            bool managed;
            try { managed = chain.IsManaged; } catch { continue; }
            if (!managed) continue;
            foreach (var frame in EnumerateFrames(chain))
            {
                if (frame is CorDebugILFrame) return DescribeLocation(frame);
            }
        }
        return null;
    }

    private (string Type, string Message) GetExceptionInfo(CorDebugThread thread)
    {
        try
        {
            var ex = thread.CurrentException;
            if (ex is not null)
            {
                var (type, _) = FormatValue(ex);
                return (type, string.Empty);
            }
        }
        catch { }
        return ("System.Exception", string.Empty);
    }

    private static int TokenOf(CorDebugFunction function)
    {
        try { return (int)function.Token.Value; }
        catch { return 0; }
    }

    private string MethodName(CorDebugFunction function)
    {
        try
        {
            var module = function.Module;
            var import = module.GetMetaDataInterface<MetaDataImport>();
            var mp = import.GetMethodProps(function.Token);
            var methodName = mp.szMethod ?? "?";
            var typeProps = import.GetTypeDefProps(mp.pClass);
            var typeName = typeProps.szTypeDef ?? "?";
            return $"{typeName}.{methodName}";
        }
        catch
        {
            return $"0x{TokenOf(function):X8}";
        }
    }

    private List<string> GetParameterNames(CorDebugModule module, int methodToken)
    {
        try
        {
            var path = module.Name;
            return _symbols.GetParameterNames(path, methodToken);
        }
        catch
        {
            return new List<string>();
        }
    }

    private string ThreadStateText(CorDebugThread thread)
    {
        if (State == SessionState.Paused && ThreadId(thread) == _activeThreadId)
            return "stopped";
        try
        {
            var us = thread.UserState;
            if ((us & CorDebugUserState.USER_STOPPED) != 0 ||
                (us & CorDebugUserState.USER_STOP_REQUESTED) != 0 ||
                (us & CorDebugUserState.USER_SUSPENDED) != 0)
                return "stopped";
            if ((us & CorDebugUserState.USER_WAIT_SLEEP_JOIN) != 0)
                return "waiting";
            if ((us & CorDebugUserState.USER_UNSTARTED) != 0)
                return "unstarted";
        }
        catch { }
        return State == SessionState.Paused ? "stopped" : "running";
    }

    // ── Value formatting ─────────────────────────────────────────────────────

    private (string Type, string Value) FormatValue(CorDebugValue value)
    {
        try
        {
            var v = value;
            if (v is CorDebugReferenceValue reference)
            {
                if (reference.IsNull) return (TypeName(v), "null");
                v = reference.Dereference();
            }

            switch (v)
            {
                case CorDebugStringValue s:
                {
                    var len = s.Length;
                    var text = s.GetString(len + 1) ?? string.Empty;
                    if (text.Length > 200) text = text[..200] + "…";
                    return ("System.String", $"\"{text}\"");
                }
                case CorDebugBoxValue box:
                    return FormatValue(box.Object);
                case CorDebugArrayValue arr:
                {
                    var type = TypeName(v);
                    int count;
                    try { count = arr.Count; } catch { count = -1; }
                    return (type, count < 0 ? "[]" : $"[{count}]");
                }
                case CorDebugGenericValue generic:
                    return FormatPrimitive(v, generic);
                case CorDebugObjectValue:
                {
                    var type = TypeName(v);
                    return (type, $"{{{type}}}");
                }
                default:
                    return (TypeName(v), "<value>");
            }
        }
        catch
        {
            return ("?", "<error>");
        }
    }

    private (string Type, string Value) FormatPrimitive(CorDebugValue value, CorDebugGenericValue generic)
    {
        CorElementType et;
        int size;
        try { et = value.Type; size = value.Size; }
        catch { return (TypeName(value), "<value>"); }

        var buffer = new byte[Math.Max(size, 8)];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try { generic.GetValue(handle.AddrOfPinnedObject()); }
        catch { return (PrimitiveTypeName(et), "<value>"); }
        finally { handle.Free(); }

        var text = et switch
        {
            CorElementType.Boolean => (buffer[0] != 0).ToString(),
            CorElementType.Char => ((char)BitConverter.ToUInt16(buffer)).ToString(),
            CorElementType.I1 => ((sbyte)buffer[0]).ToString(),
            CorElementType.U1 => buffer[0].ToString(),
            CorElementType.I2 => BitConverter.ToInt16(buffer).ToString(),
            CorElementType.U2 => BitConverter.ToUInt16(buffer).ToString(),
            CorElementType.I4 => BitConverter.ToInt32(buffer).ToString(),
            CorElementType.U4 => BitConverter.ToUInt32(buffer).ToString(),
            CorElementType.I8 => BitConverter.ToInt64(buffer).ToString(),
            CorElementType.U8 => BitConverter.ToUInt64(buffer).ToString(),
            CorElementType.R4 => BitConverter.ToSingle(buffer).ToString(),
            CorElementType.R8 => BitConverter.ToDouble(buffer).ToString(),
            CorElementType.I => BitConverter.ToInt64(buffer).ToString(),
            CorElementType.U => BitConverter.ToUInt64(buffer).ToString(),
            _ => "<value>",
        };
        return (PrimitiveTypeName(et), text);
    }

    private static string PrimitiveTypeName(CorElementType et) => et switch
    {
        CorElementType.Boolean => "System.Boolean",
        CorElementType.Char => "System.Char",
        CorElementType.I1 => "System.SByte",
        CorElementType.U1 => "System.Byte",
        CorElementType.I2 => "System.Int16",
        CorElementType.U2 => "System.UInt16",
        CorElementType.I4 => "System.Int32",
        CorElementType.U4 => "System.UInt32",
        CorElementType.I8 => "System.Int64",
        CorElementType.U8 => "System.UInt64",
        CorElementType.R4 => "System.Single",
        CorElementType.R8 => "System.Double",
        CorElementType.I => "System.IntPtr",
        CorElementType.U => "System.UIntPtr",
        _ => "System.ValueType",
    };

    private string TypeName(CorDebugValue value)
    {
        try
        {
            var exact = value.ExactType;
            var cls = exact.Class;
            var module = cls.Module;
            var import = module.GetMetaDataInterface<MetaDataImport>();
            var props = import.GetTypeDefProps(cls.Token);
            return props.szTypeDef ?? "?";
        }
        catch
        {
            return "?";
        }
    }
}
