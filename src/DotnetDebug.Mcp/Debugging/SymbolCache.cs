using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace DotnetDebug.Mcp.Debugging;

/// <summary>
/// Reads portable PDBs (on-disk next to the module or embedded) to translate
/// between source <c>file:line</c> and <c>(methodToken, ilOffset)</c>, expose a
/// module's managed entry-point token, and recover local-variable names.
/// One instance is owned per <see cref="DebugSession"/> and cached by module path.
/// </summary>
internal sealed class SymbolCache : IDisposable
{
    private sealed record Entry(PEReader Pe, MetadataReaderProvider? PdbProvider, MetadataReader? Pdb, int EntryPointToken);

    private readonly Dictionary<string, Entry?> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    private Entry? GetOrLoad(string? modulePath)
    {
        if (string.IsNullOrEmpty(modulePath) || !File.Exists(modulePath))
            return null;

        lock (_gate)
        {
            if (_byPath.TryGetValue(modulePath, out var cached))
                return cached;

            Entry? entry = null;
            try
            {
                var pe = new PEReader(File.OpenRead(modulePath));
                var entryToken = pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;
                var (provider, reader) = LoadPdb(pe, modulePath);
                entry = new Entry(pe, provider, reader, entryToken);
            }
            catch
            {
                entry = null;
            }

            _byPath[modulePath] = entry;
            return entry;
        }
    }

    private static (MetadataReaderProvider?, MetadataReader?) LoadPdb(PEReader pe, string modulePath)
    {
        ImmutableArray<DebugDirectoryEntry> entries;
        try { entries = pe.ReadDebugDirectory(); }
        catch { return (null, null); }

        foreach (var e in entries)
        {
            if (e.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
            {
                var provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(e);
                return (provider, provider.GetMetadataReader());
            }
        }

        // Fall back to a side-by-side .pdb file.
        var pdbPath = Path.ChangeExtension(modulePath, ".pdb");
        if (File.Exists(pdbPath))
        {
            try
            {
                var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(pdbPath));
                return (provider, provider.GetMetadataReader());
            }
            catch
            {
                return (null, null);
            }
        }

        return (null, null);
    }

    /// <summary>Managed entry-point method token (0x06xxxxxx), or 0 if none.</summary>
    public int GetEntryPointToken(string? modulePath)
    {
        var entry = GetOrLoad(modulePath);
        if (entry is null)
            return 0;
        return IsMethodDef(entry.EntryPointToken) ? entry.EntryPointToken : 0;
    }

    /// <summary>Maps a source file+line to a method token and IL offset within <paramref name="modulePath"/>.</summary>
    public (int MethodToken, int IlOffset, int ResolvedLine)? FindByLine(string? modulePath, string file, int line)
    {
        var entry = GetOrLoad(modulePath);
        var pdb = entry?.Pdb;
        if (pdb is null)
            return null;

        var wantName = Path.GetFileName(file);
        (int token, int offset, int startLine)? best = null;

        foreach (var mdih in pdb.MethodDebugInformation)
        {
            MethodDebugInformation mdi;
            try { mdi = pdb.GetMethodDebugInformation(mdih); }
            catch { continue; }

            if (mdi.Document.IsNil && mdi.SequencePointsBlob.IsNil)
                continue;

            foreach (var sp in mdi.GetSequencePoints())
            {
                if (sp.IsHidden)
                    continue;
                if (!DocumentMatches(pdb, sp.Document, file, wantName))
                    continue;
                if (sp.StartLine < line)
                    continue;

                var token = MetadataTokens.GetToken(mdih.ToDefinitionHandle());
                if (best is null || sp.StartLine < best.Value.startLine)
                    best = (token, sp.Offset, sp.StartLine);

                if (sp.StartLine == line)
                    break;
            }
        }

        return best is null ? null : (best.Value.token, best.Value.offset, best.Value.startLine);
    }

    /// <summary>Maps a method token + IL offset back to a source file and line.</summary>
    public (string File, int Line)? FindLocation(string? modulePath, int methodToken, int ilOffset)
    {
        var entry = GetOrLoad(modulePath);
        var pdb = entry?.Pdb;
        if (pdb is null || !IsMethodDef(methodToken))
            return null;

        MethodDebugInformationHandle mdih;
        try { mdih = MetadataTokens.MethodDebugInformationHandle(methodToken & 0xFFFFFF); }
        catch { return null; }

        MethodDebugInformation mdi;
        try { mdi = pdb.GetMethodDebugInformation(mdih); }
        catch { return null; }

        (string file, int line)? best = null;
        foreach (var sp in mdi.GetSequencePoints())
        {
            if (sp.IsHidden || sp.Offset > ilOffset)
                continue;
            var doc = pdb.GetDocument(sp.Document);
            var name = pdb.GetString(doc.Name);
            best = (name, sp.StartLine);
        }

        return best is null ? null : (best.Value.file, best.Value.line);
    }

    /// <summary>Local-variable names by slot index for a method, from the PDB local scopes.</summary>
    public Dictionary<int, string> GetLocalNames(string? modulePath, int methodToken)
    {
        var result = new Dictionary<int, string>();
        var entry = GetOrLoad(modulePath);
        var pdb = entry?.Pdb;
        if (pdb is null || !IsMethodDef(methodToken))
            return result;

        MethodDefinitionHandle methodHandle;
        try { methodHandle = MetadataTokens.MethodDefinitionHandle(methodToken & 0xFFFFFF); }
        catch { return result; }

        LocalScopeHandleCollection scopes;
        try { scopes = pdb.GetLocalScopes(methodHandle); }
        catch { return result; }

        foreach (var scopeHandle in scopes)
        {
            var scope = pdb.GetLocalScope(scopeHandle);
            foreach (var lvHandle in scope.GetLocalVariables())
            {
                var lv = pdb.GetLocalVariable(lvHandle);
                if ((lv.Attributes & LocalVariableAttributes.DebuggerHidden) != 0)
                    continue;
                result[lv.Index] = pdb.GetString(lv.Name);
            }
        }

        return result;
    }

    private static bool DocumentMatches(MetadataReader pdb, DocumentHandle handle, string file, string wantName)
    {
        if (handle.IsNil)
            return false;
        var doc = pdb.GetDocument(handle);
        var name = pdb.GetString(doc.Name);
        if (string.Equals(Path.GetFileName(name), wantName, StringComparison.OrdinalIgnoreCase))
        {
            // If the caller supplied a rooted path, require the tail to match too.
            if (Path.IsPathRooted(file))
                return name.EndsWith(file, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(name, file, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(Path.GetFileName(name), wantName, StringComparison.OrdinalIgnoreCase);
            return true;
        }
        return false;
    }

    private static bool IsMethodDef(int token) => unchecked((uint)token & 0xFF000000) == 0x06000000;

    /// <summary>Parameter names for a method (prefixed with "this" for instance methods), from module metadata.</summary>
    public List<string> GetParameterNames(string? modulePath, int methodToken)
    {
        var names = new List<string>();
        var entry = GetOrLoad(modulePath);
        if (entry is null || !IsMethodDef(methodToken))
            return names;

        MetadataReader md;
        try { md = entry.Pe.GetMetadataReader(); }
        catch { return names; }

        try
        {
            var handle = MetadataTokens.MethodDefinitionHandle(methodToken & 0xFFFFFF);
            var method = md.GetMethodDefinition(handle);
            if ((method.Attributes & System.Reflection.MethodAttributes.Static) == 0)
                names.Add("this");
            foreach (var ph in method.GetParameters())
            {
                var p = md.GetParameter(ph);
                if (p.SequenceNumber == 0)
                    continue; // return parameter
                names.Add(md.GetString(p.Name));
            }
        }
        catch
        {
            // Best effort — callers fall back to positional names.
        }
        return names;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _byPath.Values)
            {
                entry?.PdbProvider?.Dispose();
                entry?.Pe.Dispose();
            }
            _byPath.Clear();
        }
    }
}
