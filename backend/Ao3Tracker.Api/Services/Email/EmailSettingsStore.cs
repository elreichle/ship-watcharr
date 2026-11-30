using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Api.Services.Email;

/// <summary>What an admin may see of the saved settings: everything except the password.</summary>
public record EmailSettingsSummary(
    string SmtpHost,
    int SmtpPort,
    string SmtpUsername,
    string? FromAddress,
    string SiteAddress,
    DateTime UpdatedAt);

/// <summary>Everything a send needs, password decrypted. Never let this leave the backend.</summary>
public record SmtpConnection(
    string Host,
    int Port,
    string Username,
    string Password,
    string FromAddress,
    string SiteAddress);

/// <summary>What an admin saves. A null password keeps the one already stored.</summary>
public record EmailSettingsInput(
    string SmtpHost,
    int SmtpPort,
    string SmtpUsername,
    string? SmtpPassword,
    string? FromAddress,
    string SiteAddress);

/// <summary>
/// Reads and writes the instance's one mail account, encrypting its password at rest with Data
/// Protection the way <see cref="Credentials.Ao3InstanceCredentialStore"/> does the AO3 login.
/// </summary>
public class EmailSettingsStore
{
    /// <summary>Changing this string orphans every saved password; the admin would have to re-enter it.</summary>
    internal const string Purpose = "Ao3Tracker.EmailSettings.v1";

    private readonly AppDbContext _db;
    private readonly IDataProtector _protector;

    public EmailSettingsStore(AppDbContext db, IDataProtectionProvider dataProtectionProvider)
    {
        _db = db;
        _protector = dataProtectionProvider.CreateProtector(Purpose);
    }

    public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => _db.EmailSettings.AnyAsync(ct);

    public async Task<EmailSettingsSummary?> GetSummaryAsync(CancellationToken ct = default)
    {
        var row = await FindAsync(track: false, ct);
        return row is null
            ? null
            : new EmailSettingsSummary(row.SmtpHost, row.SmtpPort, row.SmtpUsername, row.FromAddress, row.SiteAddress, row.UpdatedAt);
    }

    public async Task<SmtpConnection?> GetConnectionAsync(CancellationToken ct = default)
    {
        var row = await FindAsync(track: false, ct);
        if (row is null) return null;

        return new SmtpConnection(
            row.SmtpHost,
            row.SmtpPort,
            row.SmtpUsername,
            _protector.Unprotect(row.EncryptedSmtpPassword),
            string.IsNullOrWhiteSpace(row.FromAddress) ? row.SmtpUsername : row.FromAddress,
            row.SiteAddress);
    }

    /// <exception cref="InvalidOperationException">No password given and none stored yet.</exception>
    public async Task SaveAsync(EmailSettingsInput input, CancellationToken ct = default)
    {
        var row = await FindAsync(track: true, ct);

        if (row is null)
        {
            if (input.SmtpPassword is null)
                throw new InvalidOperationException("A password is required the first time email is set up.");

            row = new EmailSettings();
            _db.EmailSettings.Add(row);
        }

        row.SmtpHost = input.SmtpHost;
        row.SmtpPort = input.SmtpPort;
        row.SmtpUsername = input.SmtpUsername;
        row.FromAddress = input.FromAddress;
        row.SiteAddress = input.SiteAddress;
        row.UpdatedAt = DateTime.UtcNow;

        // Left alone when not given, so changing the site address does not mean digging the app
        // password out again — the screen never shows it, so the admin may not have it to hand.
        if (input.SmtpPassword is not null)
            row.EncryptedSmtpPassword = _protector.Protect(input.SmtpPassword);

        await _db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(CancellationToken ct = default)
    {
        var row = await FindAsync(track: true, ct);
        if (row is null) return;

        _db.EmailSettings.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private Task<EmailSettings?> FindAsync(bool track, CancellationToken ct)
    {
        var query = track ? _db.EmailSettings : _db.EmailSettings.AsNoTracking();
        return query.FirstOrDefaultAsync(s => s.Id == EmailSettings.SingletonId, ct);
    }
}
