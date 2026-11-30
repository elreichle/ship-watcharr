using System.Text;
using Ao3Tracker.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ao3Tracker.Api.Services.Email;

/// <summary>
/// Emails a password reset link to the account someone names on the "Forgot password?" page.
///
/// The token is Identity's own: signed with Data Protection, valid for
/// <see cref="TokenLifespan"/>, and tied to the account's security stamp — which
/// <see cref="UserManager{TUser}.ResetPasswordAsync"/> changes, so a link stops working the moment
/// it has been used, and every other link sent before it does too.
/// </summary>
public class PasswordResetMailer
{
    public static readonly TimeSpan TokenLifespan = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after one email the same account gets no other. Without it, anyone who knows a
    /// username could fill its owner's inbox, one click at a time. The per-address rate limit on the
    /// endpoint caps how many accounts one sender can do that to.
    /// </summary>
    public static readonly TimeSpan PerAccountCooldown = TimeSpan.FromMinutes(2);

    private readonly UserManager<ApplicationUser> _users;
    private readonly EmailSettingsStore _settings;
    private readonly IEmailSender _sender;
    private readonly IMemoryCache _cache;
    private readonly ILogger<PasswordResetMailer> _logger;

    public PasswordResetMailer(
        UserManager<ApplicationUser> users,
        EmailSettingsStore settings,
        IEmailSender sender,
        IMemoryCache cache,
        ILogger<PasswordResetMailer> logger)
    {
        _users = users;
        _settings = settings;
        _sender = sender;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Sends a link to every account the text names — by username, or else by email, since an
    /// address is not unique here and someone may share one across accounts. Names nothing, or an
    /// account with no address, and nothing is sent; the caller says the same thing either way.
    /// A failed send is logged for the admin, never reported to the person asking.
    /// </summary>
    public async Task RequestAsync(string usernameOrEmail, CancellationToken ct = default)
    {
        var connection = await _settings.GetConnectionAsync(ct);
        if (connection is null) return;

        foreach (var user in await FindAccountsAsync(usernameOrEmail.Trim(), ct))
        {
            if (string.IsNullOrWhiteSpace(user.Email)) continue;

            var cooldownKey = $"password-reset-sent:{user.Id}";
            if (_cache.TryGetValue(cooldownKey, out _)) continue;
            _cache.Set(cooldownKey, true, PerAccountCooldown);

            var token = await _users.GeneratePasswordResetTokenAsync(user);
            var link = BuildLink(connection.SiteAddress, user.Id, token);

            try
            {
                await _sender.SendAsync(connection, BuildMessage(user, link), ct);
                _logger.LogInformation("Password reset link emailed for account {UserId}", user.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Could not email a password reset link for account {UserId}. Check System → Email", user.Id);
            }
        }
    }

    /// <summary>
    /// Identity's tokens are base64 with <c>+</c>, <c>/</c> and <c>=</c> in them, which some mail
    /// clients mangle in a link even when percent-encoded. Base64url has none of the three.
    /// </summary>
    internal static string BuildLink(string siteAddress, string userId, string token) =>
        $"{siteAddress}/reset-password?user={Uri.EscapeDataString(userId)}"
        + $"&token={WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token))}";

    /// <summary>The token as Identity issued it, or null if the link's copy is not even base64url.</summary>
    public static string? DecodeToken(string encoded)
    {
        try
        {
            return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(encoded));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<List<ApplicationUser>> FindAccountsAsync(string usernameOrEmail, CancellationToken ct)
    {
        if (usernameOrEmail.Length == 0) return [];

        var byName = await _users.FindByNameAsync(usernameOrEmail);
        if (byName is not null) return [byName];

        // Not FindByEmailAsync: it throws when two accounts share an address, which is allowed here.
        var normalized = _users.NormalizeEmail(usernameOrEmail);
        return await _users.Users.Where(u => u.NormalizedEmail == normalized).ToListAsync(ct);
    }

    private static EmailMessage BuildMessage(ApplicationUser user, string link) => new(
        user.Email!,
        "Reset your Ship Watcharr password",
        $"""
        Someone asked to reset the password for the Ship Watcharr account "{user.UserName}".

        To choose a new password, open this link within the next hour:

        {link}

        The link works once. If you did not ask for this, ignore this email: your password stays
        as it is.
        """);
}
