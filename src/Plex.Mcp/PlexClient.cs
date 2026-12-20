using System.Net;
using System.Text;
using System.Text.Json;
using Mcp.Common.Config;
using Mcp.Common.Net;
using ModelContextProtocol;

namespace Plex.Mcp;

/// <summary>
/// Thin client over the Plex Media Server HTTP API (<c>http://host:32400</c>).
/// JSON is requested with <c>Accept: application/json</c>; the token goes in the
/// <c>X-Plex-Token</c> header. The token is read on every call (not at startup) so the
/// server starts without one (<c>/identity</c> needs no token) and a token pasted into
/// the token file works without restarting the server.
/// </summary>
public sealed class PlexClient
{
    public const string TokenHelp =
        "No Plex token. Put your X-Plex-Token in the file named by PLEX_TOKEN_FILE (or set PLEX_TOKEN). " +
        "How to find it: https://support.plex.tv/articles/204059436-finding-an-authentication-token-x-plex-token/ " +
        "(Plex Web → any item → ⋯ → Get Info → View XML → copy the X-Plex-Token=… value from the address bar).";

    private readonly JsonHttpClient _http;
    private readonly string? _tokenFile;
    private readonly string? _inlineToken;
    public string BaseUrl { get; }

    public PlexClient(string baseUrl, string? tokenFile, string? inlineToken, TimeSpan? timeout)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        _tokenFile = tokenFile;
        _inlineToken = inlineToken;
        _http = new JsonHttpClient(
            baseUrl: BaseUrl,
            timeout: timeout,
            defaultHeaders: new[]
            {
                new KeyValuePair<string, string>("Accept", "application/json"),
                new KeyValuePair<string, string>("X-Plex-Product", "plex-mcp"),
                new KeyValuePair<string, string>("X-Plex-Client-Identifier", "plex-mcp-" + Environment.MachineName.ToLowerInvariant()),
            });
    }

    public static PlexClient FromEnv()
    {
        var baseUrl = EnvConfig.GetOr("PLEX_URL", "http://dragon-nas:32400");
        var timeoutMs = EnvConfig.GetInt("PLEX_TIMEOUT_MS", 15000);
        var client = new PlexClient(baseUrl, EnvConfig.Get("PLEX_TOKEN_FILE"), EnvConfig.Get("PLEX_TOKEN"), TimeSpan.FromMilliseconds(timeoutMs));
        EnvConfig.Warn($"plex-mcp: {client.BaseUrl} (token {(client.TryToken() is null ? "not set yet" : "set")})");
        return client;
    }

    /// <summary>The token, or null when none is configured (placeholders in angle brackets count as none).</summary>
    public string? TryToken()
    {
        string? t = null;
        if (_tokenFile is not null && File.Exists(_tokenFile))
            t = EnvConfig.ReadSecretFile(_tokenFile);
        if (string.IsNullOrWhiteSpace(t)) t = _inlineToken?.Trim();
        return string.IsNullOrWhiteSpace(t) || t.StartsWith('<') ? null : t;
    }

    private string Token() => TryToken() ?? throw new McpException(TokenHelp);

    /// <summary>Send a request; returns the raw body. Non-2xx throws an MCP-visible error.</summary>
    public async Task<string> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null,
        bool auth = true, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var req = new HttpRequestMessage(method, pathAndQuery.TrimStart('/')) { Content = content };
        if (auth) req.Headers.TryAddWithoutValidation("X-Plex-Token", Token());
        HttpStatusCode status;
        string text;
        try
        {
            (status, text) = await _http.SendAsync(req, ct, timeout).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new McpException($"Cannot reach Plex at {BaseUrl} ({e.Message}). Check PLEX_URL.");
        }
        catch (TimeoutException e)
        {
            throw new McpException(e.Message);
        }
        if ((int)status is < 200 or >= 300)
        {
            var hint = status == HttpStatusCode.Unauthorized ? " (401 Unauthorized — check the X-Plex-Token in PLEX_TOKEN_FILE)" : "";
            throw new McpException($"Plex {method} /{pathAndQuery.TrimStart('/')}: HTTP {(int)status} {status}{hint}: {Trunc(StripHtml(text), 300)}");
        }
        return text;
    }

    /// <summary>GET a path and return its <c>MediaContainer</c> (or the root element if there is none).</summary>
    public async Task<JsonElement> GetAsync(string pathAndQuery, bool auth = true, CancellationToken ct = default)
    {
        var body = await SendAsync(HttpMethod.Get, pathAndQuery, null, auth, null, ct).ConfigureAwait(false);
        return Container(body);
    }

    public Task<string> PutAsync(string pathAndQuery, CancellationToken ct = default)
        => SendAsync(HttpMethod.Put, pathAndQuery, null, true, null, ct);

    public Task<string> PostAsync(string pathAndQuery, HttpContent? content = null, TimeSpan? timeout = null, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, pathAndQuery, content, true, timeout, ct);

    public static JsonElement Container(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return default;
        var el = JsonHttpClient.TryParseJson(body)
            ?? throw new McpException($"Plex did not answer JSON: {Trunc(StripHtml(body), 200)}");
        return el.ValueKind == JsonValueKind.Object && el.TryGetProperty("MediaContainer", out var mc) ? mc : el;
    }

    /// <summary>Build "path?k=v&amp;…" with URL-encoding; null values are left out.</summary>
    public static string Url(string path, params (string Key, string? Value)[] query)
    {
        var parts = query.Where(q => q.Value is not null)
            .Select(q => Uri.EscapeDataString(q.Key) + "=" + Uri.EscapeDataString(q.Value!));
        var qs = string.Join('&', parts);
        if (qs.Length == 0) return path;
        return path + (path.Contains('?') ? "&" : "?") + qs;
    }

    public static ByteArrayContent ImageContent(byte[] bytes, string fileName)
    {
        var c = new ByteArrayContent(bytes);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        c.Headers.TryAddWithoutValidation("Content-Type", ext switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "image/jpeg",
        });
        return c;
    }

    private static string StripHtml(string s) => System.Text.RegularExpressions.Regex.Replace(s, "<[^>]+>", " ").Trim();
    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    public static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");
}
