using System.Collections;
using System.ComponentModel;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Server;

namespace HMailServer.Mcp;

/// <summary>
/// Administer and inspect the hMailServer instance that backs the seeder's shared 2FA mailbox.
/// Configuration goes through hMailServer's COM admin API (driven over WinRM on the host); message
/// forensics read the hMailServer backend database directly. Mutating tools require confirm=true.
/// </summary>
[McpServerToolType]
public sealed class HMailTools(HMailState state)
{
    // ---- Status / logging -------------------------------------------------

    [McpServerTool(Name = "hmail_status")]
    [Description("hMailServer version, domain count, and current logging flags. Read-only (COM).")]
    public Task<string> Status(CancellationToken ct = default) => state.ComAsync("""
        $l = $app.Settings.Logging
        $ver = $null
        try { $ver = $app.Version } catch {}
        if (-not $ver) { try { $ver = $app.ServerVersion } catch {} }
        [pscustomobject]@{
          ok=$true; host=$env:COMPUTERNAME; version=$ver; domainCount=$app.Domains.Count
          logging=[pscustomobject]@{ enabled=$l.Enabled; smtp=$l.LogSMTP; imap=$l.LogIMAP; pop3=$l.LogPOP3
            tcpip=$l.LogTCPIP; application=$l.LogApplication; debug=$l.LogDebug }
        }
        """, null, ct);

    [McpServerTool(Name = "hmail_logging_get")]
    [Description("Read the full hMailServer logging configuration. Read-only (COM).")]
    public Task<string> LoggingGet(CancellationToken ct = default) => state.ComAsync("""
        $l = $app.Settings.Logging
        [pscustomobject]@{ enabled=$l.Enabled; smtp=$l.LogSMTP; imap=$l.LogIMAP; pop3=$l.LogPOP3
          tcpip=$l.LogTCPIP; awstats=$l.LogAWStats; application=$l.LogApplication; debug=$l.LogDebug
          separate=$l.Separate; liveLog=$l.LiveLogEnabled }
        """, null, ct);

    [McpServerTool(Name = "hmail_logging_set")]
    [Description("Enable/disable hMailServer logging and per-protocol flags (SMTP/IMAP/POP3/TCPIP/application/debug) and 'separate' files. Pass only the flags you want to change. Requires confirm=true to persist; otherwise returns a preview.")]
    public Task<string> LoggingSet(
        [Description("Master logging on/off")] bool? enabled = null,
        [Description("Log SMTP")] bool? smtp = null,
        [Description("Log IMAP")] bool? imap = null,
        [Description("Log POP3")] bool? pop3 = null,
        [Description("Log raw TCP/IP")] bool? tcpip = null,
        [Description("Log application events")] bool? application = null,
        [Description("Log debug detail")] bool? debug = null,
        [Description("Write a separate file per protocol")] bool? separate = null,
        [Description("Must be true to persist the change")] bool confirm = false,
        CancellationToken ct = default)
    {
        var a = Ht(("confirm", confirm));
        AddIf(a, "enabled", enabled); AddIf(a, "smtp", smtp); AddIf(a, "imap", imap); AddIf(a, "pop3", pop3);
        AddIf(a, "tcpip", tcpip); AddIf(a, "application", application); AddIf(a, "debug", debug); AddIf(a, "separate", separate);
        return state.ComAsync("""
            $l = $app.Settings.Logging
            $snap = { param($x) [pscustomobject]@{ enabled=$x.Enabled; smtp=$x.LogSMTP; imap=$x.LogIMAP; pop3=$x.LogPOP3
              tcpip=$x.LogTCPIP; application=$x.LogApplication; debug=$x.LogDebug; separate=$x.Separate } }
            $before = & $snap $l
            if ($A.confirm) {
              if ($A.ContainsKey('enabled'))     { $l.Enabled = [bool]$A.enabled }
              if ($A.ContainsKey('smtp'))        { $l.LogSMTP = [bool]$A.smtp }
              if ($A.ContainsKey('imap'))        { $l.LogIMAP = [bool]$A.imap }
              if ($A.ContainsKey('pop3'))        { $l.LogPOP3 = [bool]$A.pop3 }
              if ($A.ContainsKey('tcpip'))       { $l.LogTCPIP = [bool]$A.tcpip }
              if ($A.ContainsKey('application')) { $l.LogApplication = [bool]$A.application }
              if ($A.ContainsKey('debug'))       { $l.LogDebug = [bool]$A.debug }
              if ($A.ContainsKey('separate'))    { $l.Separate = [bool]$A.separate }
              $l.Save()
            }
            [pscustomobject]@{ applied=[bool]$A.confirm; before=$before; after=(& $snap $l) }
            """, a, ct);
    }

    // ---- Logs -------------------------------------------------------------

    [McpServerTool(Name = "hmail_logs_tail")]
    [Description("Tail the newest hMailServer log file on the host. kind filters by protocol (smtp/imap/pop3/application/tcpip/error) when 'separate' logging is on; otherwise uses the combined log. Read-only.")]
    public Task<string> LogsTail(
        [Description("Protocol filter: smtp|imap|pop3|application|tcpip|error|any (default any)")] string kind = "any",
        [Description("Number of trailing lines (default 200)")] int lines = 200,
        [Description("Optional regex to keep only matching lines")] string? contains = null,
        CancellationToken ct = default)
    {
        var a = Ht(("kind", kind), ("lines", lines));
        if (!string.IsNullOrWhiteSpace(contains)) a["contains"] = contains;
        return state.PsAsync("""
            $ini = Get-Content 'C:\Program Files (x86)\hMailServer\Bin\hMailServer.ini' -ErrorAction SilentlyContinue
            $line = $ini | Where-Object { $_ -like 'LogFolder=*' } | Select-Object -First 1
            $folder = if ($line) { ($line -replace '^LogFolder=','').Trim() } else { 'C:\Program Files (x86)\hMailServer\Logs' }
            $kind = [string]$A.kind
            $files = Get-ChildItem -Path $folder -Filter 'hmailserver_*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending
            if ($kind -and $kind -ne 'any') { $files = $files | Where-Object { $_.Name -match $kind } }
            $file = $files | Select-Object -First 1
            if (-not $file) {
              return [pscustomobject]@{ folder=$folder; file=$null; note='no matching log file (logging disabled, or not separated by type)' }
            }
            # hMailServer keeps the active log open; read it with shared access and tail from the end
            # (seek the last ~2 MB for big daily logs instead of loading the whole file).
            $fs = [System.IO.FileStream]::new($file.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
            $len = $fs.Length; $seeked = $false
            if ($len -gt 2MB) { [void]$fs.Seek(-2MB, [System.IO.SeekOrigin]::End); $seeked = $true }
            $sr = [System.IO.StreamReader]::new($fs)
            $text = $sr.ReadToEnd(); $sr.Close(); $fs.Close()
            $content = $text -split "`r?`n"
            if ($seeked -and $content.Count -gt 1) { $content = $content[1..($content.Count-1)] }
            if ($A.contains) { $content = $content | Where-Object { $_ -match [string]$A.contains } }
            $n = [int]$A.lines
            if ($content.Count -gt $n) { $content = $content[($content.Count-$n)..($content.Count-1)] }
            [pscustomobject]@{ folder=$folder; file=$file.Name; lastWrite=$file.LastWriteTime; lineCount=@($content).Count; lines=@($content) }
            """, a, ct);
    }

    // ---- Message-store forensics (SQL) ------------------------------------

    [McpServerTool(Name = "hmail_messages")]
    [Description("Query the hMailServer message store. mode=recent lists messages (filter by sinceMinutes/fromLike/folder); mode=summary gives per-mailbox/folder counts with oldest/newest. Read-only SQL.")]
    public Task<string> Messages(
        [Description("recent|summary (default recent)")] string mode = "recent",
        [Description("Only messages newer than this many minutes (0 = no limit)")] int sinceMinutes = 120,
        [Description("SQL LIKE pattern on the sender, e.g. %robertsspaceindustries% (optional)")] string? fromLike = null,
        [Description("Folder name filter, e.g. INBOX (optional)")] string? folder = null,
        [Description("Max rows (default 100)")] int max = 100,
        CancellationToken ct = default)
    {
        if (mode.Equals("summary", StringComparison.OrdinalIgnoreCase))
        {
            const string summary = """
                SELECT a.accountaddress, f.foldername, COUNT(*) AS msgs,
                       MIN(m.messagecreatetime) AS oldest, MAX(m.messagecreatetime) AS newest
                FROM hm_messages m
                JOIN hm_accounts a ON a.accountid = m.messageaccountid
                LEFT JOIN hm_imapfolders f ON f.folderid = m.messagefolderid
                GROUP BY a.accountaddress, f.foldername
                ORDER BY COUNT(*) DESC
                """;
            return state.QueryAsync(summary, null, max, ct);
        }

        const string recent = """
            SELECT TOP (@n) a.accountaddress, f.foldername, m.messagefrom, m.messagecreatetime,
                   m.messageuid, m.messagesize
            FROM hm_messages m
            JOIN hm_accounts a ON a.accountid = m.messageaccountid
            LEFT JOIN hm_imapfolders f ON f.folderid = m.messagefolderid
            WHERE (@min = 0 OR m.messagecreatetime > DATEADD(minute, -@min, GETDATE()))
              AND (@from IS NULL OR m.messagefrom LIKE @from)
              AND (@folder IS NULL OR f.foldername = @folder)
            ORDER BY m.messagecreatetime DESC
            """;
        return state.QueryAsync(recent, cmd =>
        {
            cmd.Parameters.Add(new SqlParameter("@n", max));
            cmd.Parameters.Add(new SqlParameter("@min", Math.Max(0, sinceMinutes)));
            cmd.Parameters.Add(new SqlParameter("@from", (object?)fromLike ?? DBNull.Value));
            cmd.Parameters.Add(new SqlParameter("@folder", (object?)folder ?? DBNull.Value));
        }, max, ct);
    }

    [McpServerTool(Name = "hmail_logon_failures")]
    [Description("Recent IMAP/SMTP/POP3 logon failures recorded by hMailServer (hm_logon_failures). Read-only SQL.")]
    public Task<string> LogonFailures(
        [Description("Max rows (default 50)")] int max = 50,
        CancellationToken ct = default)
        => state.QueryAsync("SELECT TOP (@n) * FROM hm_logon_failures",
            cmd => cmd.Parameters.Add(new SqlParameter("@n", max)), max, ct);

    [McpServerTool(Name = "hmail_query")]
    [Description("Run a read-only SELECT/WITH query against the hMailServer backend database (DRAGON_MAIL). Only SELECT and WITH statements are allowed.")]
    public Task<string> Query(
        [Description("A single read-only SQL SELECT/WITH statement")] string sql,
        [Description("Max rows (default 200)")] int max = 200,
        CancellationToken ct = default)
    {
        string t = sql.TrimStart();
        if (!(t.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || t.StartsWith("WITH", StringComparison.OrdinalIgnoreCase)))
            return Task.FromResult(HMailState.Error("Only SELECT/WITH queries are allowed."));
        if (t.Contains(';') && t.TrimEnd().IndexOf(';') < t.TrimEnd().Length - 1)
            return Task.FromResult(HMailState.Error("Only a single statement is allowed."));
        return state.QueryAsync(sql, null, max, ct);
    }

    // ---- Accounts ---------------------------------------------------------

    [McpServerTool(Name = "hmail_accounts")]
    [Description("List hMailServer mailboxes (address, active, max size MB), optionally filtered to one domain. Read-only (COM).")]
    public Task<string> Accounts(
        [Description("Only this domain, e.g. romulans.org (optional)")] string? domain = null,
        [Description("Max accounts (default 200)")] int max = 200,
        CancellationToken ct = default)
    {
        var a = Ht(("max", max));
        if (!string.IsNullOrWhiteSpace(domain)) a["domain"] = domain;
        return state.ComAsync("""
            $max = if ($A.ContainsKey('max')) { [int]$A.max } else { 200 }
            $rows = New-Object System.Collections.ArrayList
            for ($di=0; $di -lt $app.Domains.Count; $di++) {
              $d = $app.Domains.Item($di)
              if ($A.domain -and ($d.Name -ne [string]$A.domain)) { continue }
              for ($ai=0; $ai -lt $d.Accounts.Count; $ai++) {
                if ($rows.Count -ge $max) { break }
                $ac = $d.Accounts.Item($ai)
                [void]$rows.Add([pscustomobject]@{ domain=$d.Name; address=$ac.Address; active=$ac.Active; maxSizeMB=$ac.MaxSize })
              }
            }
            [pscustomobject]@{ count=$rows.Count; accounts=$rows }
            """, a, ct);
    }

    [McpServerTool(Name = "hmail_account_set")]
    [Description("Create/update/delete a mailbox or reset its password. action=add|update|resetpassword|delete. Requires confirm=true to persist.")]
    public Task<string> AccountSet(
        [Description("add|update|resetpassword|delete")] string action,
        [Description("Domain the mailbox belongs to, e.g. romulans.org")] string domain,
        [Description("Full mailbox address, e.g. donotreply@romulans.org")] string address,
        [Description("Password (for add/update/resetpassword)")] string? password = null,
        [Description("Active flag (for add/update)")] bool? active = null,
        [Description("Mailbox size cap in MB, 0 = unlimited (for add/update)")] int? maxSizeMb = null,
        [Description("Must be true to persist")] bool confirm = false,
        CancellationToken ct = default)
    {
        var a = Ht(("action", action), ("domain", domain), ("address", address), ("confirm", confirm));
        if (password is not null) a["password"] = password;
        AddIf(a, "active", active);
        if (maxSizeMb.HasValue) a["maxSizeMb"] = maxSizeMb.Value;
        return state.ComAsync("""
            $d = $app.Domains.ItemByName([string]$A.domain)
            $action = [string]$A.action
            switch ($action) {
              'add' {
                $ac = $d.Accounts.Add(); $ac.Address = [string]$A.address
                if ($A.ContainsKey('password') -and $A.password) { $ac.Password = [string]$A.password }
                if ($A.ContainsKey('active')) { $ac.Active = [bool]$A.active } else { $ac.Active = $true }
                if ($A.ContainsKey('maxSizeMb')) { $ac.MaxSize = [int]$A.maxSizeMb }
                if ($A.confirm) { $ac.Save() }
              }
              'update' {
                $ac = $d.Accounts.ItemByAddress([string]$A.address)
                if ($A.ContainsKey('active')) { $ac.Active = [bool]$A.active }
                if ($A.ContainsKey('maxSizeMb')) { $ac.MaxSize = [int]$A.maxSizeMb }
                if ($A.ContainsKey('password') -and $A.password) { $ac.Password = [string]$A.password }
                if ($A.confirm) { $ac.Save() }
              }
              'resetpassword' {
                $ac = $d.Accounts.ItemByAddress([string]$A.address); $ac.Password = [string]$A.password
                if ($A.confirm) { $ac.Save() }
              }
              'delete' {
                $ac = $d.Accounts.ItemByAddress([string]$A.address)
                if ($A.confirm) { $ac.Delete() }
              }
              default { throw "unknown action '$action' (add|update|resetpassword|delete)" }
            }
            [pscustomobject]@{ applied=[bool]$A.confirm; action=$action; domain=[string]$A.domain; address=[string]$A.address }
            """, a, ct);
    }

    // ---- Domains / aliases ------------------------------------------------

    [McpServerTool(Name = "hmail_domains")]
    [Description("List hMailServer domains with their active flag, account count, and address aliases. Read-only (COM).")]
    public Task<string> Domains(CancellationToken ct = default) => state.ComAsync("""
        $rows = New-Object System.Collections.ArrayList
        for ($di=0; $di -lt $app.Domains.Count; $di++) {
          $d = $app.Domains.Item($di)
          $aliases = New-Object System.Collections.ArrayList
          for ($i=0; $i -lt $d.Aliases.Count; $i++) {
            $al = $d.Aliases.Item($i)
            [void]$aliases.Add([pscustomobject]@{ name=$al.Name; value=$al.Value; active=$al.Active })
          }
          [void]$rows.Add([pscustomobject]@{ name=$d.Name; active=$d.Active; accounts=$d.Accounts.Count; aliases=$aliases })
        }
        [pscustomobject]@{ count=$rows.Count; domains=$rows }
        """, null, ct);

    [McpServerTool(Name = "hmail_domain_set")]
    [Description("Manage domains and address aliases. action=add-domain|remove-domain|add-alias|remove-alias. Requires confirm=true to persist.")]
    public Task<string> DomainSet(
        [Description("add-domain|remove-domain|add-alias|remove-alias")] string action,
        [Description("The domain name, e.g. romulans.org")] string domain,
        [Description("Alias address (for add-alias/remove-alias), e.g. foo@romulans.org")] string? alias = null,
        [Description("Alias target address (for add-alias), e.g. donotreply@romulans.org")] string? value = null,
        [Description("Must be true to persist")] bool confirm = false,
        CancellationToken ct = default)
    {
        var a = Ht(("action", action), ("domain", domain), ("confirm", confirm));
        if (alias is not null) a["alias"] = alias;
        if (value is not null) a["value"] = value;
        return state.ComAsync("""
            $action = [string]$A.action
            switch ($action) {
              'add-domain' {
                $d = $app.Domains.Add(); $d.Name = [string]$A.domain; $d.Active = $true
                if ($A.confirm) { $d.Save() }
              }
              'remove-domain' {
                $d = $app.Domains.ItemByName([string]$A.domain)
                if ($A.confirm) { $d.Delete() }
              }
              'add-alias' {
                $d = $app.Domains.ItemByName([string]$A.domain)
                $al = $d.Aliases.Add(); $al.Name = [string]$A.alias; $al.Value = [string]$A.value; $al.Active = $true
                if ($A.confirm) { $al.Save() }
              }
              'remove-alias' {
                $d = $app.Domains.ItemByName([string]$A.domain); $target = $null
                for ($i=0; $i -lt $d.Aliases.Count; $i++) { $x = $d.Aliases.Item($i); if ($x.Name -eq [string]$A.alias) { $target = $x; break } }
                if (-not $target) { throw "alias '$($A.alias)' not found on $($A.domain)" }
                if ($A.confirm) { $target.Delete() }
              }
              default { throw "unknown action '$action'" }
            }
            [pscustomobject]@{ applied=[bool]$A.confirm; action=$action; domain=[string]$A.domain; alias=$A.alias }
            """, a, ct);
    }

    // ---- Generic settings -------------------------------------------------

    [McpServerTool(Name = "hmail_settings_get")]
    [Description("Read a value from hMailServer Settings by dotted path, e.g. 'Logging.Enabled' or 'MaxMessageSize'. Use leaf (scalar) paths. Read-only (COM).")]
    public Task<string> SettingsGet(
        [Description("Dotted property path under hMailServer.Settings")] string path,
        CancellationToken ct = default)
        => state.ComAsync("""
            $o = $app.Settings
            foreach ($p in ([string]$A.path).Split('.')) { if ($p) { $o = $o.$p } }
            [pscustomobject]@{ path=[string]$A.path; value=$o }
            """, Ht(("path", path)), ct);

    [McpServerTool(Name = "hmail_settings_set")]
    [Description("Set a scalar hMailServer Settings value by dotted path (best-effort; the parent object is Saved if it supports it). Requires confirm=true.")]
    public Task<string> SettingsSet(
        [Description("Dotted property path under hMailServer.Settings, e.g. MaxMessageSize")] string path,
        [Description("New value (string/number/boolean)")] string value,
        [Description("Must be true to persist")] bool confirm = false,
        CancellationToken ct = default)
        => state.ComAsync("""
            $parts = ([string]$A.path).Split('.')
            $o = $app.Settings
            for ($i=0; $i -lt $parts.Count-1; $i++) { $o = $o.$($parts[$i]) }
            $leaf = $parts[$parts.Count-1]
            $before = $o.$leaf
            $after = $before
            if ($A.confirm) {
              $o.$leaf = $A.value
              if ($o.PSObject.Methods.Name -contains 'Save') { $o.Save() }
              $after = $o.$leaf
            }
            [pscustomobject]@{ applied=[bool]$A.confirm; path=[string]$A.path; before=$before; after=$after }
            """, Ht(("path", path), ("value", value), ("confirm", confirm)), ct);

    // ---- Rules / spam filtering -------------------------------------------

    [McpServerTool(Name = "hmail_rules_get")]
    [Description("List hMailServer global rules with their criteria and actions (enum values are raw hMailServer constants). Read-only (COM).")]
    public Task<string> RulesGet(CancellationToken ct = default) => state.ComAsync("""
        $rules = $app.Rules
        $out = New-Object System.Collections.ArrayList
        for ($i=0; $i -lt $rules.Count; $i++) {
          $r = $rules.Item($i)
          $crit = New-Object System.Collections.ArrayList
          for ($c=0; $c -lt $r.Criterias.Count; $c++) {
            $x = $r.Criterias.Item($c)
            [void]$crit.Add([pscustomobject]@{ usePredefined=$x.UsePredefined; field=$x.PredefinedField; header=$x.HeaderField; matchType=$x.MatchType; value=$x.MatchValue })
          }
          $acts = New-Object System.Collections.ArrayList
          for ($a=0; $a -lt $r.Actions.Count; $a++) {
            $y = $r.Actions.Item($a)
            [void]$acts.Add([pscustomobject]@{ type=$y.Type; value=$y.Value; imapFolder=$y.IMAPFolder })
          }
          [void]$out.Add([pscustomobject]@{ name=$r.Name; active=$r.Active; useAND=$r.UseAND; criteria=$crit; actions=$acts })
        }
        [pscustomobject]@{ count=$out.Count; rules=$out }
        """, null, ct);

    [McpServerTool(Name = "hmail_spam_filter")]
    [Description("Install or remove a global rule that keeps only mail whose From header contains the allow token (default 'robertsspaceindustries', the RSI 2FA sender) or whose To header contains one of the allowTo addresses (default support@romulans.org), and DELETES everything else before it is stored. Idempotent. mode=install|remove. Requires confirm=true to apply; otherwise returns a preview + the resulting rule read-back.")]
    public Task<string> SpamFilter(
        [Description("install|remove (default install)")] string mode = "install",
        [Description("Keep mail whose From header contains this token (default robertsspaceindustries)")] string allow = "robertsspaceindustries",
        [Description("Also keep mail whose To header contains one of these addresses (comma-separated; default support@romulans.org; empty = none)")] string allowTo = "support@romulans.org",
        [Description("Rule name")] string ruleName = "Only allow RSI (2FA)",
        [Description("Must be true to apply the change")] bool confirm = false,
        CancellationToken ct = default)
    {
        var a = Ht(("mode", mode), ("allow", allow), ("allowTo", allowTo), ("ruleName", ruleName), ("confirm", confirm));
        // Enum values are authoritative hMailServer constants: eFTFrom=1, eFTTo=2, eMTNotContains=6, eRADeleteEmail=1.
        // All criteria ANDed: delete when the sender is not allowed AND no allowed address is in the To header. Not the recipient list:
        // with a catch-all (romulans.org -> donotreply@) the recipients are already rewritten when global rules run.
        return state.ComAsync("""
            $name = [string]$A.ruleName
            $allow = [string]$A.allow
            $allowTo = @(([string]$A.allowTo) -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
            $rules = $app.Rules
            $existing = $null
            for ($i=0; $i -lt $rules.Count; $i++) { $r = $rules.Item($i); if ($r.Name -eq $name) { $existing = $r; break } }

            if ([string]$A.mode -eq 'remove') {
              if ($existing -and $A.confirm) { $existing.Delete() }
              return [pscustomobject]@{ mode='remove'; ruleExisted=[bool]$existing; applied=[bool]$A.confirm; name=$name }
            }

            $planCrit = @("From (eFTFrom=1) NotContains (eMTNotContains=6) '$allow'") + @($allowTo | ForEach-Object { "To (eFTTo=2) NotContains '$_'" })
            $plan = [pscustomobject]@{ name=$name; active=$true; criteria=($planCrit -join ' AND '); action='Delete e-mail (eRADeleteEmail=1)' }
            if ($A.confirm) {
              if ($existing) { $existing.Delete() }
              $rule = $rules.Add()
              $rule.Name = $name
              $rule.Active = $true
              $rule.UseAND = $true
              $c = $rule.Criterias.Add()
              $c.UsePredefined = $true
              $c.PredefinedField = 1
              $c.MatchType = 6
              $c.MatchValue = $allow
              $c.Save()
              foreach ($to in $allowTo) {
                $c = $rule.Criterias.Add()
                $c.UsePredefined = $true
                $c.PredefinedField = 2
                $c.MatchType = 6
                $c.MatchValue = $to
                $c.Save()
              }
              $act = $rule.Actions.Add()
              $act.Type = 1
              $act.Save()
              $rule.Save()
            }
            $rb = $null
            $rules2 = $app.Rules
            for ($i=0; $i -lt $rules2.Count; $i++) {
              $r = $rules2.Item($i)
              if ($r.Name -ne $name) { continue }
              $crit = New-Object System.Collections.ArrayList
              for ($k=0; $k -lt $r.Criterias.Count; $k++) { $x=$r.Criterias.Item($k); [void]$crit.Add([pscustomobject]@{ field=$x.PredefinedField; matchType=$x.MatchType; value=$x.MatchValue }) }
              $acts = New-Object System.Collections.ArrayList
              for ($k=0; $k -lt $r.Actions.Count; $k++) { $y=$r.Actions.Item($k); [void]$acts.Add([pscustomobject]@{ type=$y.Type }) }
              $rb = [pscustomobject]@{ name=$r.Name; active=$r.Active; criteria=$crit; actions=$acts }
            }
            [pscustomobject]@{ mode='install'; applied=[bool]$A.confirm; plan=$plan; installed=$rb }
            """, a, ct);
    }

    // ---- helpers ----------------------------------------------------------

    private static Hashtable Ht(params (string Key, object Value)[] pairs)
    {
        var h = new Hashtable();
        foreach (var (k, v) in pairs) h[k] = v;
        return h;
    }

    private static void AddIf(Hashtable h, string key, bool? value)
    {
        if (value.HasValue) h[key] = value.Value;
    }
}
