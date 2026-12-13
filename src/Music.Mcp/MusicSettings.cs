using Mcp.Common.Config;

namespace Music.Mcp;

public sealed record MusicSettings
{
    public required string Connection { get; init; }
    public required string Database { get; init; }
    public required int Port { get; init; }
    public required string MusicDir { get; init; }

    public string BaseUrl => $"http://localhost:{Port}";

    public static MusicSettings FromEnv()
    {
        var conn = EnvConfig.GetOr("MUSIC_DB_CONNECTION",
            "Server=DRAGON-DB;Database=ROMULANSMEDIA;Integrated Security=true;TrustServerCertificate=true");
        var db = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(conn).InitialCatalog;
        if (string.IsNullOrWhiteSpace(db)) EnvConfig.Fail("MUSIC_DB_CONNECTION must name a database (Database=…).");
        return new MusicSettings
        {
            Connection = conn,
            Database = db,
            Port = EnvConfig.GetInt("MUSIC_COLLECT_PORT", 8766),
            MusicDir = EnvConfig.GetOr("MUSIC_DIR",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Music")),
        };
    }
}
