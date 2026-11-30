using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Ao3Tracker.Api.Services.Email;

public record EmailMessage(string To, string Subject, string TextBody);

/// <summary>
/// Sends one plain-text email over SMTP. A seam so tests can capture what would have been sent
/// instead of talking to a mail server.
/// </summary>
public interface IEmailSender
{
    /// <exception cref="Exception">Whatever the mail server or the network said. Callers decide what to show.</exception>
    Task SendAsync(SmtpConnection connection, EmailMessage message, CancellationToken ct = default);
}

/// <summary>
/// MailKit rather than <c>System.Net.Mail.SmtpClient</c>, which Microsoft no longer recommends and
/// which cannot speak TLS-from-the-first-byte, the only kind port 465 offers.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    public async Task SendAsync(SmtpConnection connection, EmailMessage message, CancellationToken ct = default)
    {
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(connection.FromAddress));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new TextPart("plain") { Text = message.TextBody };

        using var client = new SmtpClient { Timeout = 30_000 };

        // Never plain text: 465 is TLS from the first byte, and anything else must upgrade with
        // STARTTLS or the connection fails. (SecureSocketOptions.Auto would quietly carry on
        // unencrypted with a server that does not offer STARTTLS, and send the password in the clear.)
        var security = connection.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(connection.Host, connection.Port, security, ct);
        await client.AuthenticateAsync(connection.Username, connection.Password, ct);
        // MailKit 5 moved the MimeMessage overload to an extension, which the client's own
        // SendAsync(ISendRequest) overloads hide unless it is called by name.
        await IMailTransportExtensions.SendAsync(client, mime, ct);
        await client.DisconnectAsync(quit: true, ct);
    }
}
