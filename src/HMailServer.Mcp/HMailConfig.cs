using Mcp.Common.Config;

namespace HMailServer.Mcp;

/// <summary>
/// Resolves the hMailServer target from the environment.
///  WinRM (COM admin API + log files):
///    HMAIL_HOST (default DRAGON-DB), HMAIL_WINRM_PORT (5985), HMAIL_AUTH (Kerberos),
///    HMAIL_USER + HMAIL_PASSWORD(_FILE) for explicit creds (omit for integrated Kerberos),
///    HMAIL_USE_SSL, HMAIL_SKIP_CERT_CHECK, HMAIL_CONFIGURATION_NAME.
///  COM admin auth:
///    HMAIL_ADMIN_PASSWORD or HMAIL_ADMIN_PASSWORD_FILE (the hMailServer "Administrator" password).
///  Forensics SQL:
///    HMAIL_DB_CONNECTION (defaults to the DRAGON_MAIL DB on the host via integrated security).
/// </summary>
internal static class HMailConfig
{
    public static HMailState Resolve()
    {
        string host = EnvConfig.GetOr("HMAIL_HOST", "DRAGON-DB");
        bool ssl = EnvConfig.Get("HMAIL_USE_SSL") is "1" or "true" or "True";
        int port = EnvConfig.GetInt("HMAIL_WINRM_PORT", ssl ? 5986 : 5985);
        string? user = EnvConfig.Get("HMAIL_USER");
        string? winrmPw = EnvConfig.Get("HMAIL_PASSWORD")
            ?? (EnvConfig.Get("HMAIL_PASSWORD_FILE") is { } pf ? EnvConfig.ReadSecretFile(pf) : null);

        var winrm = new WinRmConfig(
            Host: host,
            Port: port,
            UseSsl: ssl,
            Username: user,
            Password: winrmPw,
            Auth: EnvConfig.GetOr("HMAIL_AUTH", "Kerberos"),
            ConfigurationName: EnvConfig.Get("HMAIL_CONFIGURATION_NAME"),
            SkipCertCheck: EnvConfig.Get("HMAIL_SKIP_CERT_CHECK") is "1" or "true" or "True");

        string? adminPw = EnvConfig.Get("HMAIL_ADMIN_PASSWORD")
            ?? (EnvConfig.Get("HMAIL_ADMIN_PASSWORD_FILE") is { } af ? EnvConfig.ReadSecretFile(af) : null);
        if (adminPw is null)
            EnvConfig.Warn("HMAIL_ADMIN_PASSWORD(_FILE) not set — COM config tools will be unavailable (SQL/log tools still work).");

        string dbConn = EnvConfig.GetOr(
            "HMAIL_DB_CONNECTION",
            $"Server={host};Database=DRAGON_MAIL;Integrated Security=true;TrustServerCertificate=true");

        return new HMailState(new WinRmSession(winrm), adminPw, dbConn);
    }
}
