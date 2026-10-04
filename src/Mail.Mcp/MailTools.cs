using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Mail.Mcp;

/// <summary>
/// Read/search the shared RSI mailbox (the IMAP account that receives every account's 2FA code).
/// Built to diagnose seeder 2FA issues: see exactly which codes exist for an account, when they
/// arrived, and drain stale ones. Only RSI's own authentication mail is considered.
/// </summary>
[McpServerToolType]
public sealed class MailTools(MailState state)
{
    private const string RsiSender = "robertsspaceindustries";

    [McpServerTool(Name = "mail_status")]
    [Description("Connect to the mailbox and report host/user and the current inbox message count.")]
    public async Task<string> Status(CancellationToken ct = default)
    {
        using var c = await state.ConnectAsync(ct);
        var inbox = c.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        int count = inbox.Count;
        await c.DisconnectAsync(true, ct);
        return Json(new { ok = true, host = state.Host, port = state.Port, useSsl = state.UseSsl, user = state.User, inbox = count });
    }

    [McpServerTool(Name = "mail_codes")]
    [Description("List the RSI 2FA codes addressed to a specific account (newest first): uid, dateUtc, to, subject, extracted code. Read-only.")]
    public async Task<string> Codes(
        [Description("Account email (or local part) the code was sent to, e.g. senator1358@romulans.org")] string account,
        [Description("Only mail delivered within this many minutes (default 180)")] int sinceMinutes = 180,
        [Description("Max messages to return (default 25)")] int max = 25,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account)) throw new McpException("account is required.");
        string localPart = LocalPart(account);
        using var c = await state.ConnectAsync(ct);
        var inbox = c.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        var uids = await inbox.SearchAsync(RsiSince(sinceMinutes), ct);

        var rows = new List<(DateTime Date, object Row)>();
        foreach (var uid in uids)
        {
            var m = await inbox.GetMessageAsync(uid, ct);
            if (!IsForAccount(m, localPart, account)) continue;
            rows.Add((m.Date.UtcDateTime, new
            {
                uid = uid.Id,
                dateUtc = m.Date.UtcDateTime,
                to = string.Join(", ", m.To.Mailboxes.Select(x => x.Address)),
                subject = m.Subject,
                code = ExtractCode(m.HtmlBody ?? m.TextBody),
            }));
        }
        await c.DisconnectAsync(true, ct);
        var ordered = rows.OrderByDescending(r => r.Date).Take(max).Select(r => r.Row).ToList();
        return Json(new { account, localPart, matched = ordered.Count, codes = ordered });
    }

    [McpServerTool(Name = "mail_recent")]
    [Description("List recent RSI authentication mail across the whole shared mailbox (every account): uid, dateUtc, to, subject, code. Useful to spot cross-account traffic. Read-only.")]
    public async Task<string> Recent(
        [Description("Only mail delivered within this many minutes (default 120)")] int sinceMinutes = 120,
        [Description("Max messages to return (default 40)")] int max = 40,
        CancellationToken ct = default)
    {
        using var c = await state.ConnectAsync(ct);
        var inbox = c.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        var uids = await inbox.SearchAsync(RsiSince(sinceMinutes), ct);

        var rows = new List<(DateTime Date, object Row)>();
        foreach (var uid in uids)
        {
            var m = await inbox.GetMessageAsync(uid, ct);
            rows.Add((m.Date.UtcDateTime, new
            {
                uid = uid.Id,
                dateUtc = m.Date.UtcDateTime,
                to = string.Join(", ", m.To.Mailboxes.Select(x => x.Address)),
                subject = m.Subject,
                code = ExtractCode(m.HtmlBody ?? m.TextBody),
            }));
        }
        await c.DisconnectAsync(true, ct);
        var ordered = rows.OrderByDescending(r => r.Date).Take(max).Select(r => r.Row).ToList();
        return Json(new { count = ordered.Count, mail = ordered });
    }

    [McpServerTool(Name = "mail_message")]
    [Description("Fetch one message by UID: From/To/Date/Subject, the extracted code, and a text snippet. Read-only.")]
    public async Task<string> Message(
        [Description("The message UID (from mail_codes/mail_recent)")] uint uid,
        CancellationToken ct = default)
    {
        using var c = await state.ConnectAsync(ct);
        var inbox = c.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
        var m = await inbox.GetMessageAsync(new UniqueId(uid), ct);
        await c.DisconnectAsync(true, ct);
        string text = m.TextBody ?? StripHtml(m.HtmlBody);
        return Json(new
        {
            uid,
            from = string.Join(", ", m.From.Mailboxes.Select(x => x.Address)),
            to = string.Join(", ", m.To.Mailboxes.Select(x => x.Address)),
            dateUtc = m.Date.UtcDateTime,
            subject = m.Subject,
            code = ExtractCode(m.HtmlBody ?? m.TextBody),
            snippet = text.Length > 600 ? text[..600] : text,
        });
    }

    [McpServerTool(Name = "mail_purge")]
    [Description("Delete (expunge) this account's RSI 2FA codes from the shared mailbox — drains stale codes. Destructive: requires confirm=true.")]
    public async Task<string> Purge(
        [Description("Account email (or local part) whose codes to delete")] string account,
        [Description("Must be true to actually delete")] bool confirm = false,
        [Description("Only consider mail delivered within this many minutes (default 1440)")] int sinceMinutes = 1440,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account)) throw new McpException("account is required.");
        string localPart = LocalPart(account);
        using var c = await state.ConnectAsync(ct);
        var inbox = c.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct);
        var uids = await inbox.SearchAsync(RsiSince(sinceMinutes), ct);

        var mine = new List<UniqueId>();
        foreach (var uid in uids)
        {
            var m = await inbox.GetMessageAsync(uid, ct);
            if (IsForAccount(m, localPart, account)) mine.Add(uid);
        }
        if (confirm && mine.Count > 0)
        {
            await inbox.AddFlagsAsync(mine, MessageFlags.Deleted, silent: true, ct);
            await inbox.ExpungeAsync(ct);
        }
        await c.DisconnectAsync(true, ct);
        return Json(new { account, matched = mine.Count, deleted = confirm ? mine.Count : 0, confirm });
    }

    private static SearchQuery RsiSince(int sinceMinutes)
    {
        DateTime since = DateTime.UtcNow.AddMinutes(-Math.Abs(sinceMinutes));
        return SearchQuery.DeliveredAfter(since).And(SearchQuery.FromContains(RsiSender));
    }

    private static string LocalPart(string email)
    {
        int at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }

    private static bool IsForAccount(MimeMessage message, string localPart, string accountEmail)
    {
        foreach (MailboxAddress mb in message.To.Mailboxes.Concat(message.Cc.Mailboxes))
        {
            if (string.Equals(mb.Address, accountEmail, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(LocalPart(mb.Address ?? ""), localPart, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(mb.Name) && mb.Name.Equals(localPart, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // Same extraction the seeder uses: RSI codes are 6 chars mixing letters and digits, preferring the
    // bold <strong> box, then the first code-shaped token in the text.
    // Extract the 6-char RSI login code from its known place in the mail: "...valid for N minutes only:
    // <br><br><strong …>CODE</strong>". Anchored structurally and taken verbatim — NOT requiring a digit
    // (≈1 in 7 codes is all letters). Returns null for any other RSI mail (e.g. marketing).
    private static string? ExtractCode(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        Match m = Regex.Match(html,
            @"valid for\s+\d+\s+minutes?\s+only:\s*(?:<br\s*/?>\s*)*<strong[^>]*>\s*([A-Za-z0-9]{6})\s*</strong>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (m.Success) return m.Groups[1].Value.ToUpperInvariant();

        m = Regex.Match(html, @"<strong[^>]*font-size:\s*30px[^>]*>\s*([A-Za-z0-9]{6})\s*</strong>", RegexOptions.IgnoreCase);
        if (m.Success) return m.Groups[1].Value.ToUpperInvariant();

        string text = System.Net.WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " "));
        m = Regex.Match(text, @"valid for\s+\d+\s+minutes?\s+only:\s*([A-Za-z0-9]{6})\b", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string StripHtml(string? html)
        => string.IsNullOrEmpty(html) ? "" : System.Net.WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")).Trim();

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static string Json(object o) => JsonSerializer.Serialize(o, Indented);
}
