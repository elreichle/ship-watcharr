using System.ComponentModel.DataAnnotations;

namespace Ao3Tracker.Api.Dtos;

/// <summary>
/// The saved mail settings, minus the password, which is never sent back. Every field but
/// <see cref="IsConfigured"/> is null when nothing is saved.
/// </summary>
public record EmailSettingsDto(
    bool IsConfigured,
    string? SmtpHost,
    int? SmtpPort,
    string? SmtpUsername,
    string? FromAddress,
    string? SiteAddress,
    DateTime? UpdatedAt);

/// <summary>A blank <see cref="SmtpPassword"/> keeps the stored one.</summary>
public record SaveEmailSettingsRequest(
    [Required] string SmtpHost,
    [Range(1, 65535)] int SmtpPort,
    [Required] string SmtpUsername,
    string? SmtpPassword,
    string? FromAddress,
    [Required] string SiteAddress);

/// <summary>Where the test goes. Blank sends it to the admin's own account email.</summary>
public record SendTestEmailRequest(string? To);

public record PasswordResetAvailabilityDto(bool Available);

public record RequestPasswordResetRequest([Required] string UsernameOrEmail);

public record CompletePasswordResetRequest(
    [Required] string UserId,
    [Required] string Token,
    [Required, MinLength(8)] string NewPassword);
