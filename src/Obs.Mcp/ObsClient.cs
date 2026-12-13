using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace Obs.Mcp;

/// <summary>
/// Minimal obs-websocket v5 client (OBS 28+): Hello → Identify (SHA-256 challenge auth) → Request/RequestResponse,
/// with events delivered to <see cref="EventReceived"/>. Reconnects lazily on the next request after a drop.
/// </summary>
public sealed class ObsClient(ObsSettings settings) : IAsyncDisposable
{
    // EventSubscription bits: General (1) | Outputs (64).
    private const int Subscriptions = 1 | 64;

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _loopCts;

    public event Action<string, JsonElement>? EventReceived;
    public event Action? Connected;

    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public string Endpoint => $"ws://{settings.Host}:{settings.Port}";
    public string? ObsVersion { get; private set; }
    public string? WebSocketVersion { get; private set; }

    public static string AuthResponse(string password, string salt, string challenge)
    {
        var secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }

    public async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (IsConnected) return;
        await _connectLock.WaitAsync(ct);
        try
        {
            if (IsConnected) return;
            await ConnectCoreAsync(ct);
        }
        finally { _connectLock.Release(); }
    }

    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        _loopCts?.Cancel();
        _ws?.Dispose();
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("obswebsocket.json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await ws.ConnectAsync(new Uri(Endpoint), timeout.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw new McpException($"Cannot reach OBS at {Endpoint}. Is OBS running with Tools → WebSocket Server Settings → Enable WebSocket server on? ({e.Message})");
        }

        var hello = await ReceiveJsonAsync(ws, timeout.Token) ?? throw new McpException("OBS closed the connection during Hello.");
        var hd = hello.GetProperty("d");
        WebSocketVersion = hd.TryGetProperty("obsWebSocketVersion", out var v) ? v.GetString() : null;

        var identify = new JsonObject { ["rpcVersion"] = 1, ["eventSubscriptions"] = Subscriptions };
        if (hd.TryGetProperty("authentication", out var auth))
        {
            if (string.IsNullOrEmpty(settings.Password))
                throw new McpException("OBS requires a WebSocket password: set OBS_PASSWORD or OBS_PASSWORD_FILE.");
            identify["authentication"] = AuthResponse(settings.Password,
                auth.GetProperty("salt").GetString()!, auth.GetProperty("challenge").GetString()!);
        }
        await SendRawAsync(ws, new JsonObject { ["op"] = 1, ["d"] = identify }, timeout.Token);

        var identified = await ReceiveJsonAsync(ws, timeout.Token);
        if (identified is null || identified.Value.GetProperty("op").GetInt32() != 2)
        {
            var reason = ws.CloseStatusDescription ?? "unknown";
            ws.Dispose();
            throw new McpException($"OBS refused the connection: {reason} (wrong WebSocket password?)");
        }

        _ws = ws;
        _loopCts = new CancellationTokenSource();
        _ = Task.Run(() => ReceiveLoopAsync(ws, _loopCts.Token));

        var ver = await RequestAsync("GetVersion", null, ct);
        ObsVersion = ver.TryGetProperty("obsVersion", out var ov) ? ov.GetString() : null;
        Connected?.Invoke();
    }

    public async Task<JsonElement> RequestAsync(string requestType, JsonObject? data = null, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        var ws = _ws!;
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var d = new JsonObject { ["requestType"] = requestType, ["requestId"] = id };
            if (data is not null) d["requestData"] = data;
            await SendRawAsync(ws, new JsonObject { ["op"] = 6, ["d"] = d }, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using (timeout.Token.Register(() => tcs.TrySetException(new McpException($"OBS did not answer {requestType} within 30 s."))))
                return await tcs.Task;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task SendRawAsync(ClientWebSocket ws, JsonNode msg, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    private static async Task<JsonElement?> ReceiveJsonAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) break;
        }
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await ReceiveJsonAsync(ws, ct);
                if (msg is null) break;
                var op = msg.Value.GetProperty("op").GetInt32();
                var d = msg.Value.GetProperty("d");
                if (op == 7) Complete(d);
                else if (op == 5)
                {
                    var type = d.GetProperty("eventType").GetString()!;
                    var data = d.TryGetProperty("eventData", out var ed) ? ed : default;
                    try { EventReceived?.Invoke(type, data); }
                    catch (Exception e) { Console.Error.WriteLine($"obs event handler failed: {e.Message}"); }
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var p in _pending.Values)
                p.TrySetException(new McpException("Connection to OBS was lost (OBS closed?)."));
        }
    }

    private void Complete(JsonElement d)
    {
        if (!_pending.TryGetValue(d.GetProperty("requestId").GetString()!, out var tcs)) return;
        var status = d.GetProperty("requestStatus");
        if (status.GetProperty("result").GetBoolean())
        {
            tcs.TrySetResult(d.TryGetProperty("responseData", out var rd) ? rd : JsonDocument.Parse("{}").RootElement);
            return;
        }
        var code = status.GetProperty("code").GetInt32();
        var comment = status.TryGetProperty("comment", out var c) ? c.GetString() : null;
        tcs.TrySetException(new McpException($"OBS {d.GetProperty("requestType").GetString()} failed (code {code}){(comment is null ? "" : ": " + comment)}"));
    }

    public async ValueTask DisposeAsync()
    {
        _loopCts?.Cancel();
        if (_ws is { State: WebSocketState.Open } ws)
        {
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        }
        _ws?.Dispose();
    }
}
