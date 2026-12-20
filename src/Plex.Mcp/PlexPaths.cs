using ModelContextProtocol;

namespace Plex.Mcp;

/// <summary>Pure helpers: Plex type numbers and mapping Windows (UNC) paths to the server's own paths.</summary>
public static class PlexPaths
{
    private static readonly Dictionary<string, int> TypeNumbers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["movie"] = 1, ["show"] = 2, ["season"] = 3, ["episode"] = 4, ["trailer"] = 5, ["person"] = 7,
        ["artist"] = 8, ["album"] = 9, ["track"] = 10, ["photoalbum"] = 12, ["photo"] = 13, ["clip"] = 14,
        ["playlist"] = 15, ["collection"] = 18,
    };

    public static int TypeNumber(string type)
        => TypeNumbers.TryGetValue(type, out var n) ? n
            : throw new McpException($"Unknown Plex type '{type}'. Known: {string.Join(", ", TypeNumbers.Keys)}.");

    /// <summary>
    /// Turn a path into the path the Plex server sees. Server paths (starting with '/' or a drive letter)
    /// are returned unchanged. A UNC path <c>\\host\share\rest</c> is mapped onto the library location that
    /// contains a <c>share</c> folder, e.g. <c>\\Dragon-nas\CIG\CIG videos\Show</c> with location
    /// <c>/volume1/CIG/CIG videos</c> → <c>/volume1/CIG/CIG videos/Show</c>.
    /// </summary>
    public static string ToServerPath(string path, IReadOnlyList<string> locations)
    {
        path = path.Trim();
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return path;
        var segs = path.TrimStart('\\').Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 2) throw new McpException($"'{path}' is not a \\\\host\\share\\… path.");
        var share = segs[1];
        var rest = segs.Skip(2).ToArray();
        foreach (var loc in locations)
        {
            var sep = loc.Contains('\\') && !loc.Contains('/') ? '\\' : '/';
            var ls = loc.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var idx = Array.FindIndex(ls, s => s.Equals(share, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;
            var root = (loc.StartsWith(sep) ? sep.ToString() : "") + string.Join(sep, ls.Take(idx + 1));
            return rest.Length == 0 ? root : root + sep + string.Join(sep, rest);
        }
        throw new McpException($"Cannot map '{path}' to a server path: no library location contains a '{share}' folder. " +
            $"Locations: {string.Join(", ", locations)}. Pass the server path instead.");
    }
}
