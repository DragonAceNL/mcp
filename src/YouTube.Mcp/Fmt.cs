using Google.Apis.Util;
using ModelContextProtocol;
using Newtonsoft.Json;

namespace YouTube.Mcp;

internal static class Fmt
{
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Ignore,
    };

    /// <summary>Google API objects are Newtonsoft-annotated, so serialise them with Newtonsoft (drops nulls/etags noise).</summary>
    public static string Json(object? o) => JsonConvert.SerializeObject(o, JsonSettings);

    public static string Date(DateTimeOffset? d) => d?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'") ?? "-";

    public static string Trunc(string? s, int n)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", "").Replace('\n', ' ');
        return s.Length <= n ? s : s[..n] + "…";
    }

    public static string Num(ulong? n) => n?.ToString("N0") ?? "-";

    public static Repeatable<string> Ids(IEnumerable<string> ids) => new(ids);

    public static DateTimeOffset ParseTime(string value, string name)
    {
        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
            return t;
        throw new McpException($"{name}: '{value}' is not a valid date/time (use ISO 8601, e.g. 2026-12-20T19:00:00+01:00).");
    }

    public static string Privacy(string? value, string name = "privacy")
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "public" or "unlisted" or "private"
            ? v
            : throw new McpException($"{name} must be public, unlisted or private.");
    }

    public static void RequireConfirm(bool confirm, string what)
    {
        if (!confirm) throw new McpException($"This permanently deletes {what}. Call again with confirm=true to proceed.");
    }

    public static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        _ => "application/octet-stream",
    };

    public static FileStream OpenFile(string path)
    {
        if (!File.Exists(path)) throw new McpException($"File not found: {path}");
        return File.OpenRead(path);
    }
}
