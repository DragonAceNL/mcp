using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace Mail.Mcp;

/// <summary>Process-wide IMAP connection parameters for the shared RSI mailbox.</summary>
public sealed class MailState
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required bool UseSsl { get; init; }
    public required string User { get; init; }
    public required string Password { get; init; }

    /// <summary>Open an authenticated IMAP connection. Caller disposes.</summary>
    public async Task<ImapClient> ConnectAsync(CancellationToken ct)
    {
        var client = new ImapClient();
        await client.ConnectAsync(
            Host, Port,
            UseSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable,
            ct);
        await client.AuthenticateAsync(User, Password, ct);
        return client;
    }
}
