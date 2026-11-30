namespace Ao3Tracker.Api.Models;

/// <summary>
/// How this instance sends email: one SMTP account for the whole deployment, entered by an admin
/// under System → Email. Its only use today is password reset links.
///
/// A singleton row like <see cref="Ao3InstanceCredential"/>, and for the same reasons: it is a fact
/// about the deployment, the password is Data-Protection-encrypted at rest, and nothing returns it
/// to a client once saved. With no row, the instance cannot send mail, and the sign-in page offers
/// no "Forgot password?" link at all.
/// </summary>
public class EmailSettings
{
    /// <summary>Always <see cref="SingletonId"/>; a check constraint enforces it.</summary>
    public int Id { get; set; } = SingletonId;

    public const int SingletonId = 1;

    /// <summary>For Gmail, <c>smtp.gmail.com</c>.</summary>
    public string SmtpHost { get; set; } = null!;

    /// <summary>587 (STARTTLS) or 465 (TLS from the first byte). Either is encrypted.</summary>
    public int SmtpPort { get; set; }

    /// <summary>The account to sign in to the mail server as. For Gmail, the full address.</summary>
    public string SmtpUsername { get; set; } = null!;

    /// <summary>Data-Protection-encrypted. For Gmail, an app password. Never returned to a client.</summary>
    public string EncryptedSmtpPassword { get; set; } = null!;

    /// <summary>
    /// The address mail is sent from. Optional: when blank, <see cref="SmtpUsername"/> is used, which
    /// is what Gmail requires anyway (it rewrites any other From to the account's own address).
    /// </summary>
    public string? FromAddress { get; set; }

    /// <summary>
    /// The address this site is reached at, e.g. <c>https://ships.example.com</c>, with no trailing
    /// slash. Reset links are built on it.
    ///
    /// Saved rather than taken from each request's Host header: that header is whatever the sender
    /// says it is, so building links from it would let anyone ask for a reset of someone else's
    /// account that points at a site of their own, and collect the token when the owner clicks it
    /// (password reset poisoning).
    /// </summary>
    public string SiteAddress { get; set; } = null!;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
