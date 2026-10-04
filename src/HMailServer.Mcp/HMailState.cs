using System.Collections;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace HMailServer.Mcp;

/// <summary>
/// Runtime state for the hMailServer MCP: a WinRM session to the host (used to drive hMailServer's
/// COM admin API and to read its on-disk logs) plus a direct SQL connection to the hMailServer
/// backend database (used for fast, read-only message-store forensics).
/// </summary>
public sealed class HMailState(WinRmSession session, string? adminPassword, string dbConnection) : IDisposable
{
    public string Host => session.Host;
    public bool HasAdminPassword => !string.IsNullOrEmpty(adminPassword);

    /// <summary>
    /// Run a PowerShell snippet on the host with the hMailServer COM app authenticated as
    /// Administrator and exposed as <c>$app</c>. The snippet's final emitted object is returned as
    /// JSON. Caller input is passed through <c>$A</c> (a hashtable) — never string-interpolated.
    /// </summary>
    public async Task<string> ComAsync(string body, Hashtable? args = null, CancellationToken ct = default)
    {
        if (!HasAdminPassword)
            return Error("hMailServer Administrator password is not configured (set HMAIL_ADMIN_PASSWORD_FILE).");

        string wrapper = $$"""
            param($Pw, $A)
            $ErrorActionPreference = 'Stop'
            if (-not $A) { $A = @{} }
            $app = New-Object -ComObject 'hMailServer.Application'
            $admin = $app.Authenticate('Administrator', $Pw)
            if (-not $admin) { throw 'hMailServer Administrator authentication failed (check the password file).' }
            {{body}}
            """;

        PsResult r = await session.InvokeAsync(
            ps => ps.AddScript(wrapper).AddParameter("Pw", adminPassword).AddParameter("A", args ?? new Hashtable()),
            json: true, ct: ct);
        return r.Error is null ? EnsureJson(r.Text) : Error(r.Error);
    }

    /// <summary>Run a raw PowerShell snippet on the host (no COM); its final object is returned as JSON.</summary>
    public async Task<string> PsAsync(string body, Hashtable? args = null, CancellationToken ct = default)
    {
        string wrapper = $$"""
            param($A)
            $ErrorActionPreference = 'Stop'
            if (-not $A) { $A = @{} }
            {{body}}
            """;
        PsResult r = await session.InvokeAsync(
            ps => ps.AddScript(wrapper).AddParameter("A", args ?? new Hashtable()),
            json: true, ct: ct);
        return r.Error is null ? EnsureJson(r.Text) : Error(r.Error);
    }

    /// <summary>Run a read-only SQL query against the hMailServer backend DB; rows returned as JSON.</summary>
    public async Task<string> QueryAsync(string sql, Action<SqlCommand>? bind, int maxRows, CancellationToken ct = default)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var c = new SqlConnection(dbConnection);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 30;
        bind?.Invoke(cmd);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct) && rows.Count < maxRows)
        {
            var row = new Dictionary<string, object?>(r.FieldCount);
            for (int i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(row);
        }
        return JsonSerializer.Serialize(new { rowCount = rows.Count, rows }, Indented);
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // The remote ConvertTo-Json -Compress returns a single line; keep it as-is but guard empties.
    private static string EnsureJson(string text)
        => string.IsNullOrWhiteSpace(text) ? "{}" : text;

    public static string Error(string message)
        => JsonSerializer.Serialize(new { error = message }, Indented);

    public void Dispose() => session.Dispose();
}
