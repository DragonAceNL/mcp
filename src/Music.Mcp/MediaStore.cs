using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Music.Mcp;

/// <summary>One track or sound effect as read from an Uppbeat page (by the browser extension or by Copilot).</summary>
public sealed record CollectedItem
{
    public string? Kind { get; init; }          // music | sfx
    public string? Key { get; init; }           // site path, e.g. /music/tracks/abbynoise/last-stand
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? ArtistUrl { get; init; }
    public string? Image { get; init; }
    public string[]? Tags { get; init; }
    public int? DurationSec { get; init; }
    public string? PreviewUrl { get; init; }
    public string? Description { get; init; }
    public bool Played { get; init; }
}

public sealed record Asset(
    int Id, string Source, string Kind, string Key, string Title, string? Artist, string? ArtistUrl, string Url,
    string? PreviewUrl, string? Image, int? DurationSec, string? Tags, string? Description,
    DateTime FirstSeenUtc, DateTime LastSeenUtc, int SeenCount, int PlayCount, bool Liked, byte? Rating, string? Notes,
    string? DownloadedFile, string? CreditText, int UseCount, string? CollectedBy)
{
    public string Length => DurationSec is { } s ? $"{s / 60}:{s % 60:00}" : "?";
}

public sealed record SearchFilter
{
    public string? Query { get; init; }
    public string? Kind { get; init; }
    public int? MinSec { get; init; }
    public int? MaxSec { get; init; }
    public bool LikedOnly { get; init; }
    public bool DownloadedOnly { get; init; }
    public bool UnusedOnly { get; init; }
    public bool WithPreviewOnly { get; init; }
    public string Sort { get; init; } = "best";
    public int Limit { get; init; } = 30;
    public int Offset { get; init; }
}

/// <summary>The media library in SQL Server: everything we looked at on Uppbeat, what we liked, downloaded and used.</summary>
public sealed class MediaStore(MusicSettings settings)
{
    public const string Site = "https://uppbeat.io";

    private Task? _schema;
    private readonly object _gate = new();

    /// <summary>Creates the database and tables once per process; every query waits for it.</summary>
    public Task EnsureSchemaAsync(CancellationToken ct)
    {
        lock (_gate) return _schema is { IsFaulted: false } s ? s : _schema = CreateSchemaAsync();
    }

    private async Task CreateSchemaAsync()
    {
        var ct = CancellationToken.None;
        var master = new SqlConnectionStringBuilder(settings.Connection) { InitialCatalog = "master" }.ConnectionString;
        await using (var c = new SqlConnection(master))
        {
            await c.OpenAsync(ct);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"IF DB_ID(@db) IS NULL EXEC('CREATE DATABASE [{settings.Database.Replace("]", "]]")}]')";
            cmd.Parameters.AddWithValue("@db", settings.Database);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var c = await OpenRawAsync(ct))
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
            IF OBJECT_ID('dbo.Assets') IS NULL
            CREATE TABLE dbo.Assets (
                Id int IDENTITY PRIMARY KEY,
                Source nvarchar(20) NOT NULL,
                Kind nvarchar(10) NOT NULL,
                SourceKey nvarchar(400) NOT NULL,
                Title nvarchar(300) NOT NULL,
                Artist nvarchar(200) NULL,
                ArtistUrl nvarchar(400) NULL,
                Url nvarchar(500) NOT NULL,
                PreviewUrl nvarchar(800) NULL,
                ImageUrl nvarchar(800) NULL,
                DurationSec int NULL,
                Tags nvarchar(600) NULL,
                Description nvarchar(1000) NULL,
                FirstSeenUtc datetime2 NOT NULL,
                LastSeenUtc datetime2 NOT NULL,
                SeenCount int NOT NULL DEFAULT 0,
                PlayCount int NOT NULL DEFAULT 0,
                LastPlayedUtc datetime2 NULL,
                Liked bit NOT NULL DEFAULT 0,
                Rating tinyint NULL,
                Notes nvarchar(1000) NULL,
                DownloadedFile nvarchar(500) NULL,
                DownloadedUtc datetime2 NULL,
                CreditText nvarchar(1000) NULL,
                CollectedBy nvarchar(20) NULL,
                CONSTRAINT UX_Assets_Source_Key UNIQUE (Source, SourceKey));
            IF OBJECT_ID('dbo.AssetUses') IS NULL
            CREATE TABLE dbo.AssetUses (
                Id int IDENTITY PRIMARY KEY,
                AssetId int NOT NULL REFERENCES dbo.Assets(Id),
                Video nvarchar(400) NOT NULL,
                Notes nvarchar(500) NULL,
                UsedUtc datetime2 NOT NULL);
            IF OBJECT_ID('dbo.CollectLog') IS NULL
            CREATE TABLE dbo.CollectLog (
                Id int IDENTITY PRIMARY KEY,
                AtUtc datetime2 NOT NULL,
                CollectedBy nvarchar(20) NOT NULL,
                PageUrl nvarchar(800) NULL,
                Items int NOT NULL,
                NewItems int NOT NULL);
            """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Insert or refresh items; only non-empty values overwrite what we already have.</summary>
    public async Task<(int New, int Updated)> UpsertAsync(IEnumerable<CollectedItem> items, string collectedBy, string? pageUrl, CancellationToken ct)
    {
        int added = 0, updated = 0;
        await using var c = await OpenAsync(ct);
        foreach (var it in items)
        {
            var key = NormalizeKey(it.Key);
            if (key is null || string.IsNullOrWhiteSpace(it.Title)) continue;
            var kind = it.Kind is "sfx" or "music" ? it.Kind : key.StartsWith("/sfx/", StringComparison.Ordinal) ? "sfx" : "music";
            var tags = it.Tags is { Length: > 0 } ? string.Join(", ", it.Tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)) : null;
            await using var cmd = c.CreateCommand();
            cmd.CommandText = """
                DECLARE @now datetime2 = SYSUTCDATETIME();
                UPDATE dbo.Assets SET
                    Title = @title, Artist = COALESCE(@artist, Artist), ArtistUrl = COALESCE(@artistUrl, ArtistUrl),
                    PreviewUrl = COALESCE(@preview, PreviewUrl), ImageUrl = COALESCE(@image, ImageUrl),
                    DurationSec = COALESCE(@dur, DurationSec),
                    Tags = CASE WHEN @tags IS NOT NULL AND (Tags IS NULL OR LEN(@tags) >= LEN(Tags)) THEN @tags ELSE Tags END,
                    Description = COALESCE(@desc, Description),
                    LastSeenUtc = @now, SeenCount = SeenCount + 1,
                    PlayCount = PlayCount + @played, LastPlayedUtc = CASE WHEN @played = 1 THEN @now ELSE LastPlayedUtc END
                WHERE Source = 'uppbeat' AND SourceKey = @key;
                IF @@ROWCOUNT = 0
                BEGIN
                    INSERT dbo.Assets (Source, Kind, SourceKey, Title, Artist, ArtistUrl, Url, PreviewUrl, ImageUrl, DurationSec, Tags,
                        Description, FirstSeenUtc, LastSeenUtc, SeenCount, PlayCount, LastPlayedUtc, CollectedBy)
                    VALUES ('uppbeat', @kind, @key, @title, @artist, @artistUrl, @url, @preview, @image, @dur, @tags, @desc,
                        @now, @now, 1, @played, CASE WHEN @played = 1 THEN @now END, @by);
                    SELECT 1;
                END
                ELSE SELECT 0;
                """;
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@title", Clip(it.Title.Trim(), 300));
            cmd.Parameters.AddWithValue("@artist", Db(Clip(it.Artist, 200)));
            cmd.Parameters.AddWithValue("@artistUrl", Db(Abs(it.ArtistUrl)));
            cmd.Parameters.AddWithValue("@url", Site + key);
            cmd.Parameters.AddWithValue("@preview", Db(Abs(it.PreviewUrl)));
            cmd.Parameters.AddWithValue("@image", Db(Abs(it.Image)));
            cmd.Parameters.AddWithValue("@dur", it.DurationSec is > 0 ? it.DurationSec : DBNull.Value);
            cmd.Parameters.AddWithValue("@tags", Db(Clip(tags, 600)));
            cmd.Parameters.AddWithValue("@desc", Db(Clip(it.Description, 1000)));
            cmd.Parameters.AddWithValue("@played", it.Played ? 1 : 0);
            cmd.Parameters.AddWithValue("@by", collectedBy);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1) added++; else updated++;
        }
        await ExecAsync("INSERT dbo.CollectLog (AtUtc, CollectedBy, PageUrl, Items, NewItems) VALUES (SYSUTCDATETIME(), @by, @page, @n, @new)",
            new() { ["@by"] = collectedBy, ["@page"] = Db(Clip(pageUrl, 800)), ["@n"] = added + updated, ["@new"] = added }, ct);
        return (added, updated);
    }

    public async Task<List<Asset>> SearchAsync(SearchFilter f, CancellationToken ct) => (await SearchCountAsync(f, ct)).Items;

    /// <summary>One page of results plus how many match in total.</summary>
    public async Task<(List<Asset> Items, int Total)> SearchCountAsync(SearchFilter f, CancellationToken ct)
    {
        var where = new List<string>();
        var p = new Dictionary<string, object>();
        var i = 0;
        foreach (var word in (f.Query ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = "@w" + i++;
            where.Add($"(a.Title LIKE {name} OR a.Artist LIKE {name} OR a.Tags LIKE {name} OR a.Description LIKE {name} OR a.Notes LIKE {name})");
            p[name] = "%" + word.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
        }
        if (f.Kind is "music" or "sfx") { where.Add("a.Kind = @kind"); p["@kind"] = f.Kind; }
        if (f.MinSec is { } mn) { where.Add("a.DurationSec >= @min"); p["@min"] = mn; }
        if (f.MaxSec is { } mx) { where.Add("a.DurationSec <= @max"); p["@max"] = mx; }
        if (f.LikedOnly) where.Add("a.Liked = 1");
        if (f.DownloadedOnly) where.Add("a.DownloadedFile IS NOT NULL");
        if (f.UnusedOnly) where.Add("NOT EXISTS (SELECT 1 FROM dbo.AssetUses u WHERE u.AssetId = a.Id)");
        if (f.WithPreviewOnly) where.Add("a.PreviewUrl IS NOT NULL");
        var order = f.Sort switch
        {
            "recent" => "a.LastSeenUtc DESC",
            "new" => "a.FirstSeenUtc DESC",
            "plays" => "a.PlayCount DESC, a.LastSeenUtc DESC",
            "duration" => "a.DurationSec",
            "title" => "a.Title",
            _ => "a.Liked DESC, ISNULL(a.Rating,0) DESC, CASE WHEN a.DownloadedFile IS NULL THEN 0 ELSE 1 END DESC, a.PlayCount DESC, a.LastSeenUtc DESC",
        };
        var filter = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
        var total = await ScalarAsync($"SELECT COUNT(*) FROM dbo.Assets a {filter}", p, ct);
        p["@limit"] = Math.Clamp(f.Limit, 1, 1000);
        p["@offset"] = Math.Max(0, f.Offset);
        var sql = $"SELECT {Columns} FROM dbo.Assets a {filter} ORDER BY {order}, a.Id OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY";
        return (await QueryAsync(sql, p, ct), total);
    }

    public async Task<Asset?> GetAsync(string idOrKey, CancellationToken ct)
    {
        if (int.TryParse(idOrKey, out var id))
            return (await QueryAsync($"SELECT {Columns} FROM dbo.Assets a WHERE a.Id = @id", new() { ["@id"] = id }, ct)).FirstOrDefault();
        var key = NormalizeKey(idOrKey);
        return key is null ? null
            : (await QueryAsync($"SELECT {Columns} FROM dbo.Assets a WHERE a.SourceKey = @k", new() { ["@k"] = key }, ct)).FirstOrDefault();
    }

    public async Task UpdateAsync(int id, bool? liked, byte? rating, string? notes, string? credit, string? downloadedFile, CancellationToken ct)
    {
        var sets = new List<string>();
        var p = new Dictionary<string, object> { ["@id"] = id };
        if (liked is not null) { sets.Add("Liked = @liked"); p["@liked"] = liked.Value; }
        if (rating is not null) { sets.Add("Rating = @rating"); p["@rating"] = rating.Value == 0 ? DBNull.Value : rating.Value; }
        if (notes is not null) { sets.Add("Notes = @notes"); p["@notes"] = notes.Length == 0 ? DBNull.Value : Clip(notes, 1000)!; }
        if (credit is not null) { sets.Add("CreditText = @credit"); p["@credit"] = credit.Length == 0 ? DBNull.Value : Clip(credit.Trim(), 1000)!; }
        if (downloadedFile is not null)
        {
            sets.Add("DownloadedFile = @file, DownloadedUtc = CASE WHEN @file IS NULL THEN NULL ELSE SYSUTCDATETIME() END");
            p["@file"] = downloadedFile.Length == 0 ? DBNull.Value : downloadedFile;
        }
        if (sets.Count == 0) return;
        await ExecAsync($"UPDATE dbo.Assets SET {string.Join(", ", sets)} WHERE Id = @id", p, ct);
    }

    public Task AddUseAsync(int id, string video, string? notes, CancellationToken ct)
        => ExecAsync("INSERT dbo.AssetUses (AssetId, Video, Notes, UsedUtc) VALUES (@id, @video, @notes, SYSUTCDATETIME())",
            new() { ["@id"] = id, ["@video"] = Clip(video, 400)!, ["@notes"] = Db(Clip(notes, 500)) }, ct);

    public async Task<List<(Asset Asset, string Video, DateTime UsedUtc)>> UsesAsync(string? video, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {Columns}, u.Video, u.UsedUtc FROM dbo.AssetUses u JOIN dbo.Assets a ON a.Id = u.AssetId " +
                          (video is null ? "" : "WHERE u.Video LIKE @v ") + "ORDER BY u.UsedUtc DESC";
        if (video is not null) cmd.Parameters.AddWithValue("@v", "%" + video + "%");
        var list = new List<(Asset, string, DateTime)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add((Read(r), r.GetString(24), r.GetDateTime(25)));
        return list;
    }

    public async Task<string> StatsAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT Kind, COUNT(*), SUM(CASE WHEN Liked=1 THEN 1 ELSE 0 END), SUM(CASE WHEN DownloadedFile IS NOT NULL THEN 1 ELSE 0 END),
                   SUM(CASE WHEN PreviewUrl IS NOT NULL THEN 1 ELSE 0 END) FROM dbo.Assets GROUP BY Kind;
            SELECT TOP 5 CollectedBy, AtUtc, Items, NewItems, PageUrl FROM dbo.CollectLog ORDER BY Id DESC;
            SELECT COUNT(*) FROM dbo.AssetUses;
            """;
        var sb = new StringBuilder();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            sb.AppendLine($"{r.GetString(0),-5} {r.GetInt32(1),6} items  ★ {r.GetInt32(2)}  downloaded {r.GetInt32(3)}  with preview {r.GetInt32(4)}");
        if (sb.Length == 0) sb.AppendLine("The library is empty.");
        await r.NextResultAsync(ct);
        sb.AppendLine("Last collected:");
        while (await r.ReadAsync(ct))
            sb.AppendLine($"  {r.GetDateTime(1).ToLocalTime():yyyy-MM-dd HH:mm} by {r.GetString(0)}: {r.GetInt32(2)} items ({r.GetInt32(3)} new)  {(r.IsDBNull(4) ? "" : r.GetString(4))}");
        await r.NextResultAsync(ct);
        if (await r.ReadAsync(ct)) sb.AppendLine($"Uses recorded: {r.GetInt32(0)}");
        return sb.ToString().TrimEnd();
    }

    public async Task<List<Asset>> WithoutFileAsync(CancellationToken ct)
        => await QueryAsync($"SELECT {Columns} FROM dbo.Assets a WHERE a.DownloadedFile IS NULL", new(), ct);

    /// <summary>"/music/tracks/a/b" from a full URL, a path, or "uppbeat.io/t/a/b" (the short credit link).</summary>
    public static string? NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var u)) s = u.AbsolutePath;
        else if (s.StartsWith("uppbeat.io", StringComparison.OrdinalIgnoreCase)) s = s[10..];
        s = s.Split('?', '#')[0].TrimEnd('/');
        if (s.StartsWith("/t/", StringComparison.Ordinal)) s = "/music/tracks/" + s[3..];
        return s.StartsWith("/music/tracks/", StringComparison.Ordinal) || s.StartsWith("/sfx/", StringComparison.Ordinal) ? s.ToLowerInvariant() : null;
    }

    private const string Columns = """
        a.Id, a.Source, a.Kind, a.SourceKey, a.Title, a.Artist, a.ArtistUrl, a.Url, a.PreviewUrl, a.ImageUrl, a.DurationSec, a.Tags,
        a.Description, a.FirstSeenUtc, a.LastSeenUtc, a.SeenCount, a.PlayCount, a.Liked, a.Rating, a.Notes, a.DownloadedFile,
        a.CreditText, (SELECT COUNT(*) FROM dbo.AssetUses x WHERE x.AssetId = a.Id), a.CollectedBy
        """;

    private static Asset Read(SqlDataReader r) => new(
        r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), Str(r, 5), Str(r, 6), r.GetString(7),
        Str(r, 8), Str(r, 9), r.IsDBNull(10) ? null : r.GetInt32(10), Str(r, 11), Str(r, 12), r.GetDateTime(13), r.GetDateTime(14),
        r.GetInt32(15), r.GetInt32(16), r.GetBoolean(17), r.IsDBNull(18) ? null : r.GetByte(18), Str(r, 19), Str(r, 20), Str(r, 21),
        r.GetInt32(22), Str(r, 23));

    private async Task<List<Asset>> QueryAsync(string sql, Dictionary<string, object> p, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
        var list = new List<Asset>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(Read(r));
        return list;
    }

    private async Task<int> ScalarAsync(string sql, Dictionary<string, object> p, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private async Task ExecAsync(string sql, Dictionary<string, object>? p, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        if (p is not null) foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        return await OpenRawAsync(ct);
    }

    private async Task<SqlConnection> OpenRawAsync(CancellationToken ct)
    {
        var c = new SqlConnection(settings.Connection);
        await c.OpenAsync(ct);
        return c;
    }

    private static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static object Db(string? s) => string.IsNullOrWhiteSpace(s) ? DBNull.Value : s;
    private static string? Clip(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
    private static string? Abs(string? url) => string.IsNullOrWhiteSpace(url) ? null : url.StartsWith('/') ? Site + url : url;
}
