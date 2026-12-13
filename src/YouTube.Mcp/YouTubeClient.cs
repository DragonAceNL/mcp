using System.Net;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTubeAnalytics.v2;
using Mcp.Common.Config;
using ModelContextProtocol;

namespace YouTube.Mcp;

/// <summary>
/// OAuth-authorised access to the YouTube Data API v3 and YouTube Analytics API v2 for
/// the signed-in channel. The refresh token is created once by <c>YouTube.Mcp auth</c>
/// (browser sign-in) and stored in <see cref="TokenDir"/>; the server only loads it.
/// </summary>
public sealed class YouTubeClient
{
    public static readonly string[] Scopes =
    [
        YouTubeService.Scope.YoutubeForceSsl,
        YouTubeAnalyticsService.Scope.YtAnalyticsReadonly,
        YouTubeAnalyticsService.Scope.YtAnalyticsMonetaryReadonly,
    ];

    private const string UserKey = "default";
    private const string AppName = "youtube-mcp";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private YouTubeService? _yt;
    private YouTubeAnalyticsService? _analytics;
    private string? _channelId;

    public string ClientSecretFile { get; }
    public string TokenDir { get; }

    public YouTubeClient(string clientSecretFile, string tokenDir)
    {
        ClientSecretFile = clientSecretFile;
        TokenDir = tokenDir;
    }

    public static YouTubeClient FromEnv()
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".youtube-mcp");
        var dir = EnvConfig.GetOr("YOUTUBE_TOKEN_DIR", home);
        var secret = EnvConfig.GetOr("YOUTUBE_CLIENT_SECRET_FILE", Path.Combine(home, "client_secret.json"));
        return new YouTubeClient(secret, dir);
    }

    private static string AuthCommand => $"dotnet \"{typeof(YouTubeClient).Assembly.Location}\" auth";

    private ClientSecrets LoadSecrets()
    {
        if (!File.Exists(ClientSecretFile))
            throw new McpException($"OAuth client file not found: {ClientSecretFile}. Download the Desktop-app OAuth client JSON from Google Cloud Console and point YOUTUBE_CLIENT_SECRET_FILE at it.");
        using var s = File.OpenRead(ClientSecretFile);
        return GoogleClientSecrets.FromStream(s).Secrets;
    }

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (_yt is not null) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_yt is not null) return;
            var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
            {
                ClientSecrets = LoadSecrets(),
                Scopes = Scopes,
                DataStore = new FileDataStore(TokenDir, fullPath: true),
            });
            var token = await flow.LoadTokenAsync(UserKey, ct)
                ?? throw new McpException($"Not signed in to YouTube. Run once in a terminal: {AuthCommand}");
            var init = new BaseClientService.Initializer
            {
                HttpClientInitializer = new UserCredential(flow, UserKey, token),
                ApplicationName = AppName,
            };
            _analytics = new YouTubeAnalyticsService(init);
            _yt = new YouTubeService(init);
        }
        finally { _gate.Release(); }
    }

    public async Task<YouTubeService> YouTubeAsync(CancellationToken ct)
    {
        await EnsureAsync(ct);
        return _yt!;
    }

    public async Task<YouTubeAnalyticsService> AnalyticsAsync(CancellationToken ct)
    {
        await EnsureAsync(ct);
        return _analytics!;
    }

    /// <summary>Id of the signed-in channel (cached; 1 quota unit on first use).</summary>
    public async Task<string> ChannelIdAsync(CancellationToken ct)
    {
        if (_channelId is not null) return _channelId;
        var yt = await YouTubeAsync(ct);
        var req = yt.Channels.List("id");
        req.Mine = true;
        var res = await req.ExecuteAsync(ct);
        return _channelId = res.Items?.FirstOrDefault()?.Id
            ?? throw new McpException("The signed-in Google account has no YouTube channel.");
    }

    /// <summary>
    /// Runs an API call and turns Google errors into <see cref="McpException"/>s with a
    /// readable message (the MCP client only shows the message of those).
    /// </summary>
    public async Task<T> Run<T>(Func<YouTubeService, Task<T>> call, CancellationToken ct)
    {
        var yt = await YouTubeAsync(ct);
        return await Guard(() => call(yt));
    }

    public async Task<T> RunAnalytics<T>(Func<YouTubeAnalyticsService, Task<T>> call, CancellationToken ct)
    {
        var a = await AnalyticsAsync(ct);
        return await Guard(() => call(a));
    }

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (GoogleApiException e)
        {
            var reason = e.Error?.Errors?.FirstOrDefault()?.Reason;
            var hint = reason switch
            {
                "quotaExceeded" or "dailyLimitExceeded" => " — daily API quota used up; it resets at midnight Pacific time.",
                "insufficientPermissions" or "ACCESS_TOKEN_SCOPE_INSUFFICIENT" => $" — the stored sign-in lacks a scope; run: {AuthCommand} --reset",
                _ when e.HttpStatusCode == HttpStatusCode.Unauthorized => $" — sign-in rejected; run: {AuthCommand} --reset",
                _ => "",
            };
            throw new McpException($"YouTube API {(int)e.HttpStatusCode}{(reason is null ? "" : $" ({reason})")}: {e.Error?.Message ?? e.Message}{hint}", e);
        }
        catch (TokenResponseException e)
        {
            throw new McpException($"Refreshing the YouTube sign-in failed ({e.Error?.Error}); it was probably revoked or expired. Run: {AuthCommand} --reset", e);
        }
    }

    /// <summary>The <c>auth</c> command: browser sign-in, stores the refresh token, prints the channel.</summary>
    public async Task<int> AuthorizeInteractiveAsync(bool reset)
    {
        try
        {
            var store = new FileDataStore(TokenDir, fullPath: true);
            if (reset) await store.ClearAsync();
            Console.WriteLine($"Client file: {ClientSecretFile}");
            Console.WriteLine($"Token store: {TokenDir}");
            Console.WriteLine("Opening the browser for Google sign-in — pick the account/brand account that owns the channel…");
            var cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(LoadSecrets(), Scopes, UserKey, CancellationToken.None, store);
            using var yt = new YouTubeService(new BaseClientService.Initializer { HttpClientInitializer = cred, ApplicationName = AppName });
            var req = yt.Channels.List("snippet");
            req.Mine = true;
            var ch = (await req.ExecuteAsync()).Items?.FirstOrDefault();
            Console.WriteLine(ch is null
                ? "Signed in, but this account has no YouTube channel. Run again with --reset and pick the channel's account."
                : $"Signed in as channel \"{ch.Snippet.Title}\" ({ch.Id}). The MCP server can now be used.");
            return ch is null ? 1 : 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"ERROR: {e.Message}");
            return 1;
        }
    }
}
