using Mcp.Common.Config;
using Microsoft.Data.SqlClient;

namespace Mail.Mcp;

/// <summary>
/// Resolves the mailbox connection from the environment. Two modes:
///  1. Direct: MAIL_HOST/MAIL_PORT/MAIL_USESSL + MAIL_USER + MAIL_PASS(or MAIL_PASS_FILE).
///  2. From the PlayerAuctions DB: MAIL_DB_CONNECTION + MAIL_FIELD_KEY(or MAIL_FIELD_KEY_FILE) —
///     reads the mail.* rows from AppSettings and decrypts user/pass with the shared field key.
///     This gives the MCP the exact same credentials the seeder uses.
/// </summary>
internal static class MailConfig
{
    public static MailState Resolve()
    {
        string? host = EnvConfig.Get("MAIL_HOST");
        int port = EnvConfig.GetInt("MAIL_PORT", 143);
        bool useSsl = bool.TryParse(EnvConfig.GetOr("MAIL_USESSL", "false"), out var s) && s;
        string? user = EnvConfig.Get("MAIL_USER");
        string? pass = EnvConfig.Get("MAIL_PASS")
            ?? (EnvConfig.Get("MAIL_PASS_FILE") is { } pf ? EnvConfig.ReadSecretFile(pf) : null);

        if (user is null || pass is null)
        {
            string? dbConn = EnvConfig.Get("MAIL_DB_CONNECTION");
            string? keyB64 = EnvConfig.Get("MAIL_FIELD_KEY")
                ?? (EnvConfig.Get("MAIL_FIELD_KEY_FILE") is { } kf ? EnvConfig.ReadSecretFile(kf) : null);
            if (dbConn is null || keyB64 is null)
                EnvConfig.Fail("Set MAIL_USER + MAIL_PASS(_FILE), or MAIL_DB_CONNECTION + MAIL_FIELD_KEY(_FILE) to read creds from the DB.");

            var settings = LoadFromDb(dbConn!, Convert.FromBase64String(keyB64!));
            host ??= settings.GetValueOrDefault("mail.host");
            if (settings.TryGetValue("mail.port", out var p) && int.TryParse(p, out var dp)) port = dp;
            if (settings.TryGetValue("mail.usessl", out var u) && bool.TryParse(u, out var du)) useSsl = du;
            user ??= settings.GetValueOrDefault("mail.user");
            pass ??= settings.GetValueOrDefault("mail.pass");
        }

        if (string.IsNullOrEmpty(host)) EnvConfig.Fail("MAIL_HOST is not set (and not found in the DB).");
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass)) EnvConfig.Fail("Mail user/password could not be resolved.");

        return new MailState { Host = host!, Port = port, UseSsl = useSsl, User = user!, Password = pass! };
    }

    private static Dictionary<string, string> LoadFromDb(string conn, byte[] key)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var c = new SqlConnection(conn);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT [Key],[Value] FROM AppSettings WHERE [Key] LIKE 'mail.%'";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string k = r.GetString(0);
            string v = r.IsDBNull(1) ? "" : r.GetString(1);
            // user/pass are field-encrypted; host/port/usessl are plaintext.
            if (k is "mail.user" or "mail.pass") v = FieldCipher.Decrypt(key, v);
            result[k] = v;
        }
        return result;
    }
}
