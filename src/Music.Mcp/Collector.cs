using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Music.Mcp;

/// <summary>
/// Local HTTP endpoint on http://localhost:{port}/ (only this PC): POST /collect from the browser extension, GET /listen
/// (listening page over the library), POST /rate (★ and rating from that page), GET /status. Writes require the header
/// X-Collector: romulans, so other web pages can't post into the library. When another instance already owns the port
/// (several VS Code windows), this one stays quiet and the other serves.
/// </summary>
public sealed class Collector(MediaStore store, MusicSettings settings) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static bool Listening { get; private set; }
    public static DateTime? LastCollectUtc { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await store.EnsureSchemaAsync(stoppingToken); }
        catch (Exception e) { Console.Error.WriteLine($"music: database not ready: {e.Message}"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            using var http = new HttpListener();
            http.Prefixes.Add(settings.BaseUrl + "/");
            try { http.Start(); }
            catch (HttpListenerException)
            {
                Listening = false;
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
                continue;
            }
            Listening = true;
            using var reg = stoppingToken.Register(http.Stop);
            while (!stoppingToken.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await http.GetContextAsync(); }
                catch (Exception) when (stoppingToken.IsCancellationRequested) { break; }
                catch (HttpListenerException) { break; }
                _ = Task.Run(() => HandleAsync(ctx, stoppingToken), stoppingToken);
            }
            Listening = false;
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            var path = req.Url?.AbsolutePath ?? "/";
            if (req.HttpMethod == "POST" && req.Headers["X-Collector"] != "romulans")
            {
                await Send(res, 403, "text/plain", "missing X-Collector header");
                return;
            }
            switch (req.HttpMethod, path)
            {
                case ("POST", "/collect"):
                {
                    var body = await JsonSerializer.DeserializeAsync<CollectBody>(req.InputStream, Json, ct);
                    var (added, updated) = await store.UpsertAsync(body?.Items ?? [], body?.By is "copilot" ? "copilot" : "extension", body?.Url, ct);
                    LastCollectUtc = DateTime.UtcNow;
                    await Send(res, 200, "application/json", JsonSerializer.Serialize(new { @new = added, updated }));
                    break;
                }
                case ("POST", "/rate"):
                {
                    var b = await JsonSerializer.DeserializeAsync<RateBody>(req.InputStream, Json, ct);
                    if (b is null) { await Send(res, 400, "text/plain", "bad body"); return; }
                    await store.UpdateAsync(b.Id, b.Liked, b.Rating is { } r ? (byte)Math.Clamp(r, 0, 5) : null, b.Notes, null, null, ct);
                    await Send(res, 204, "text/plain", "");
                    break;
                }
                case ("GET", "/listen"):
                {
                    var q = req.QueryString;
                    var filter = new SearchFilter
                    {
                        Query = q["q"], Kind = q["kind"],
                        MinSec = int.TryParse(q["min"], out var mn) ? mn : null, MaxSec = int.TryParse(q["max"], out var mx) ? mx : null,
                        LikedOnly = q["liked"] == "1", DownloadedOnly = q["downloaded"] == "1", UnusedOnly = q["unused"] == "1",
                        WithPreviewOnly = q["preview"] == "1", Sort = q["sort"] ?? "best", Limit = int.TryParse(q["limit"], out var l) ? l : 300,
                        Offset = int.TryParse(q["offset"], out var o) ? o : 0,
                    };
                    var (items, total) = await store.SearchCountAsync(filter, ct);
                    await Send(res, 200, "text/html; charset=utf-8", ListenPage.Render(items, filter, q["title"], total));
                    break;
                }
                case ("GET", "/status"):
                    await Send(res, 200, "text/plain; charset=utf-8", await store.StatsAsync(ct));
                    break;
                default:
                    await Send(res, 404, "text/plain", "not found");
                    break;
            }
        }
        catch (Exception e)
        {
            try { await Send(res, 500, "text/plain", e.Message); } catch { }
        }
    }

    private static async Task Send(HttpListenerResponse res, int status, string type, string body)
    {
        res.StatusCode = status;
        res.ContentType = type;
        res.Headers["Cache-Control"] = "no-store";
        var bytes = Encoding.UTF8.GetBytes(body);
        res.ContentLength64 = bytes.Length;
        if (bytes.Length > 0) await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private sealed record CollectBody(string? By, string? Url, List<CollectedItem>? Items);
    private sealed record RateBody(int Id, bool? Liked, int? Rating, string? Notes);
}

internal static class ListenPage
{
    public static string Render(List<Asset> items, SearchFilter f, string? title, int total)
    {
        var data = JsonSerializer.Serialize(items.Select(a => new
        {
            a.Id, a.Kind, a.Title, a.Artist, a.Url, a.PreviewUrl, a.Image, a.DurationSec, a.Length, a.Tags, a.Description,
            a.Liked, a.Rating, Downloaded = a.DownloadedFile is not null, a.UseCount, a.PlayCount,
        }), new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var h = (string? s) => HtmlEncoder.Default.Encode(s ?? "");
        return Template
            .Replace("__TITLE__", h(title ?? (string.IsNullOrWhiteSpace(f.Query) ? "Music library" : $"Music library · {f.Query}")))
            .Replace("__Q__", h(f.Query))
            .Replace("__KIND__", h(f.Kind))
            .Replace("__TOTAL__", total.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("__OFFSET__", f.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("__LIMIT__", f.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("__DATA__", data);
    }

    private const string Template = """
<!doctype html><html lang=en><meta charset=utf-8><title>__TITLE__</title>
<style>
:root{--bg:#070d18;--panel:#0f1a2c;--line:#1f3352;--cyan:#38d6ff;--violet:#a78bfa;--gold:#f5c451;--txt:#e3ecf7;--mut:#8aa0bb}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--txt);font:15px/1.45 Segoe UI,system-ui,sans-serif}
.wrap{max-width:1250px;margin:0 auto;padding:24px 22px 60px}h1{margin:0 0 10px}
form{position:sticky;top:0;z-index:5;background:#070d18ee;padding:10px 0;display:flex;flex-wrap:wrap;gap:8px;align-items:center;border-bottom:1px solid var(--line);margin-bottom:14px}
input,select,button{font:inherit;color:var(--txt);background:#16243b;border:1px solid var(--line);border-radius:8px;padding:7px 11px}button{cursor:pointer}
.go{background:var(--cyan);color:#04121f;border:0;font-weight:600}.count{color:var(--mut);margin-left:auto}.count a{color:var(--cyan);margin-left:8px}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(360px,1fr));gap:9px}
.card{display:flex;gap:10px;align-items:center;background:var(--panel);border:1px solid var(--line);border-left:4px solid var(--cyan);border-radius:9px;padding:9px 11px}
.card.sfx{border-left-color:var(--violet)}.card.playing{box-shadow:0 0 0 2px var(--gold)}
.who{flex:1;min-width:0}.name{font-weight:600}.name a{color:var(--txt);text-decoration:none}.name a:hover{text-decoration:underline}
.meta{font-size:12px;color:var(--mut);overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.badge{font-size:11px;border:1px solid var(--line);border-radius:5px;padding:0 5px;margin-left:4px;color:var(--gold)}
.play{width:38px;height:38px;border-radius:50%;border:0;background:var(--cyan);color:#04121f;padding:0;flex:none}.play.off{background:#16243b;color:var(--mut)}
.fav{width:34px;height:34px;padding:0;font-size:18px;color:var(--mut);flex:none}.fav.on{color:var(--gold);border-color:var(--gold)}
.stars{font-size:13px;color:var(--mut);cursor:pointer;white-space:nowrap}.stars b{color:var(--gold);font-weight:400}
</style>
<div class=wrap>
<h1>__TITLE__</h1>
<form method=get action=/listen>
<input name=q value="__Q__" placeholder="mood, genre, tag, title…" size=24>
<select name=kind><option value="">Music + sound effects</option><option value=music>Music</option><option value=sfx>Sound effects</option></select>
<label><input type=checkbox name=liked value=1> ★ only</label>
<label><input type=checkbox name=downloaded value=1> downloaded</label>
<label><input type=checkbox name=unused value=1> not used yet</label>
<label><input type=checkbox name=preview value=1> playable here</label>
<button class=go>Search</button>
<span class=count id=count></span>
</form>
<div class=grid id=grid></div>
</div>
<script>
const V=__DATA__;const params=new URLSearchParams(location.search);
document.querySelector('[name=kind]').value=params.get('kind')||'';
for(const k of ['liked','downloaded','unused','preview'])document.querySelector(`[name=${k}]`).checked=params.get(k)==='1';
const TOTAL=__TOTAL__,OFF=__OFFSET__,LIM=__LIMIT__;
const pageLink=o=>{const p=new URLSearchParams(location.search);p.set('offset',o);return '?'+p};
{const c=document.getElementById('count');c.textContent=TOTAL+' items';
 if(TOTAL>V.length){c.append(' · showing '+(V.length?OFF+1:0)+'–'+(OFF+V.length));
  const nav=(label,o)=>{const a=document.createElement('a');a.href=pageLink(o);a.textContent=label;c.append(a)};
  if(OFF>0)nav('‹ previous',Math.max(0,OFF-LIM));if(OFF+V.length<TOTAL)nav('next ›',OFF+LIM)}}
const audio=new Audio();let cur=null;
const post=b=>fetch('/rate',{method:'POST',headers:{'Content-Type':'application/json','X-Collector':'romulans'},body:JSON.stringify(b)});
const esc=s=>(s||'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
const g=document.getElementById('grid');
for(const v of V){const c=document.createElement('div');c.className='card '+v.kind;
 const stars=n=>[1,2,3,4,5].map(i=>i<=(n||0)?'<b>★</b>':'☆').join('');
 c.innerHTML=`<button class="play${v.previewUrl?'':' off'}" title="${v.previewUrl?'Play preview':'No preview saved yet: play it once on Uppbeat'}">▶</button>
 <div class=who><div class=name><a href="${esc(v.url)}" target=_blank>${esc(v.title)}</a>${v.downloaded?'<span class=badge>downloaded</span>':''}${v.useCount?`<span class=badge>used ${v.useCount}×</span>`:''}</div>
 <div class=meta>${esc(v.artist)} · ${v.length} · ${v.kind==='sfx'?'sound effect':'music'}</div>
 <div class=meta title="${esc(v.description)}">${esc(v.tags)}</div>
 <div class=stars title="Rate">${stars(v.rating)}</div></div>
 <button class="fav${v.liked?' on':''}" title="Favourite">${v.liked?'★':'☆'}</button>`;
 const p=c.querySelector('.play');
 p.onclick=()=>{if(!v.previewUrl){window.open(v.url,'_blank');return}
  if(cur===c&&!audio.paused){audio.pause();c.classList.remove('playing');cur=null;return}
  if(cur)cur.classList.remove('playing');cur=c;c.classList.add('playing');audio.src=v.previewUrl;audio.play()};
 const f=c.querySelector('.fav');f.onclick=()=>{v.liked=!v.liked;f.classList.toggle('on',v.liked);f.textContent=v.liked?'★':'☆';post({id:v.id,liked:v.liked})};
 const s=c.querySelector('.stars');s.onclick=e=>{const r=s.getBoundingClientRect();const n=Math.min(5,Math.max(1,Math.ceil((e.clientX-r.left)/(r.width/5))));v.rating=v.rating===n?0:n;s.innerHTML=stars(v.rating);post({id:v.id,rating:v.rating})};
 g.appendChild(c)}
audio.onended=()=>{if(cur)cur.classList.remove('playing');cur=null};
</script></html>
""";
}

/// <summary>Standalone collector (no MCP): `Music.Mcp.dll serve`, for browsing while VS Code is closed.</summary>
public static class ServeMode
{
    public static bool Requested(string[] args) => args.Length > 0 && args[0] == "serve";
}
