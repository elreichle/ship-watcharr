using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Api.Services.PrivateFavorites;

/// <summary>
/// The PIN in front of a reader's private favorites: setting it, checking it, and remembering for a
/// while that this browser got it right.
/// </summary>
/// <remarks>
/// <para>The lock is the server's, not the page's. While a reader is locked, every query that lists
/// or opens works leaves their private favorites out (<see cref="WorkQueries.HiddenWorkIdsOf"/>),
/// so the browser never receives them and there is nothing for devtools to find.</para>
///
/// <para>An unlock is a cookie of its own, not a claim on the sign-in cookie. Identity rebuilds
/// that cookie's claims whenever it re-validates the security stamp, which would drop an unlock at
/// a time nobody chose. This cookie is encrypted and signed with Data Protection, carries who it is
/// for and the PIN stamp it was made against, and stops working after <see cref="UnlockLifetime"/>
/// whatever the browser does with it. It is a session cookie as well, so closing the browser locks
/// too.</para>
///
/// <para>Guesses are rationed before the PIN is checked rather than after it, in one UPDATE whose
/// WHERE clause holds the rule. Counting after the check would let a burst of parallel guesses all
/// be checked against the same "no failures yet" row.</para>
/// </remarks>
public sealed class PrivateFavoritesLock
{
    public const string CookieName = "Ao3Tracker.Private";

    /// <summary>How long an unlock lasts before the PIN is asked for again.</summary>
    public static readonly TimeSpan UnlockLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Wrong PINs in a row before checking stops for <see cref="LockoutLength"/>.</summary>
    public const int MaxFailedAttempts = 5;

    public static readonly TimeSpan LockoutLength = TimeSpan.FromMinutes(15);

    public const int MinPinLength = 4;
    public const int MaxPinLength = 12;

    private readonly AppDbContext _db;
    private readonly IPasswordHasher<ApplicationUser> _hasher;
    private readonly ITimeLimitedDataProtector _protector;
    private readonly TimeProvider _clock;

    public PrivateFavoritesLock(
        AppDbContext db,
        IPasswordHasher<ApplicationUser> hasher,
        IDataProtectionProvider protection,
        TimeProvider clock)
    {
        _db = db;
        _hasher = hasher;
        _protector = protection.CreateProtector("PrivateFavorites.Unlock.v1").ToTimeLimitedDataProtector();
        _clock = clock;
    }

    /// <summary>A PIN is digits only, <see cref="MinPinLength"/> to <see cref="MaxPinLength"/> of them.</summary>
    public static bool IsWellFormedPin(string? pin) =>
        pin is { Length: >= MinPinLength and <= MaxPinLength } && pin.All(char.IsAsciiDigit);

    /// <summary>
    /// Whether this request may see the reader's private favorites: an unlock cookie for this
    /// reader, still in date, made against the PIN they have now.
    /// </summary>
    public async Task<bool> IsUnlockedAsync(HttpContext http, string userId, CancellationToken ct)
    {
        var unlock = ReadCookie(http);
        if (unlock is null || unlock.Value.UserId != userId) return false;

        var stamp = await _db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.PrivatePinStamp)
            .FirstOrDefaultAsync(ct);

        return stamp is not null && stamp == unlock.Value.PinStamp;
    }

    /// <summary>When the unlock this request carries runs out, or null when it carries none that counts.</summary>
    public async Task<DateTimeOffset?> UnlockedUntilAsync(HttpContext http, string userId, CancellationToken ct)
    {
        if (!await IsUnlockedAsync(http, userId, ct)) return null;
        return ReadCookie(http)?.Expires;
    }

    /// <summary>
    /// Sets, or replaces, the reader's PIN. Replacing it re-locks every browser that had unlocked
    /// with the old one. This browser is unlocked with the new one, since the reader has just
    /// proved they know their password.
    /// </summary>
    public async Task SetPinAsync(HttpContext http, ApplicationUser user, string pin, CancellationToken ct)
    {
        user.PrivatePinHash = _hasher.HashPassword(user, pin);
        user.PrivatePinStamp = Guid.NewGuid().ToString("N");
        user.PrivatePinFailedCount = 0;
        user.PrivatePinLockedUntil = null;

        await _db.Users
            .Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PrivatePinHash, user.PrivatePinHash)
                .SetProperty(u => u.PrivatePinStamp, user.PrivatePinStamp)
                .SetProperty(u => u.PrivatePinFailedCount, 0)
                .SetProperty(u => u.PrivatePinLockedUntil, (DateTime?)null), ct);

        WriteCookie(http, user.Id, user.PrivatePinStamp);
    }

    /// <summary>Checks a PIN and, when it is right, unlocks this browser.</summary>
    public async Task<UnlockOutcome> UnlockAsync(HttpContext http, string userId, string pin, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;

        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return new UnlockOutcome.Wrong(0);
        if (user.PrivatePinHash is null || user.PrivatePinStamp is null) return new UnlockOutcome.NoPin();

        // Spend one guess before looking at the PIN. Nothing matches once the reader is locked out
        // or has already spent every guess, so a parallel burst gets at most the guesses left.
        var reserved = await _db.Users
            .Where(u => u.Id == userId
                && (u.PrivatePinLockedUntil == null || u.PrivatePinLockedUntil <= now)
                && u.PrivatePinFailedCount < MaxFailedAttempts)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PrivatePinFailedCount, u => u.PrivatePinFailedCount + 1)
                .SetProperty(u => u.PrivatePinLockedUntil, (DateTime?)null), ct);

        if (reserved == 0) return new UnlockOutcome.LockedOut(await LockedUntilAsync(userId, now, ct));

        var verdict = string.IsNullOrEmpty(pin)
            ? PasswordVerificationResult.Failed
            : _hasher.VerifyHashedPassword(user, user.PrivatePinHash, pin);

        if (verdict == PasswordVerificationResult.Failed)
        {
            // The guess that spent the last one starts the lockout and gives the guesses back for
            // after it.
            var lockedUntil = now + LockoutLength;
            var started = await _db.Users
                .Where(u => u.Id == userId && u.PrivatePinFailedCount >= MaxFailedAttempts)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.PrivatePinFailedCount, 0)
                    .SetProperty(u => u.PrivatePinLockedUntil, lockedUntil), ct);

            if (started > 0) return new UnlockOutcome.LockedOut(lockedUntil);

            var spent = await _db.Users
                .Where(u => u.Id == userId)
                .Select(u => u.PrivatePinFailedCount)
                .FirstOrDefaultAsync(ct);

            return new UnlockOutcome.Wrong(Math.Max(0, MaxFailedAttempts - spent));
        }

        await _db.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PrivatePinFailedCount, 0), ct);

        WriteCookie(http, userId, user.PrivatePinStamp);
        return new UnlockOutcome.Unlocked(_clock.GetUtcNow() + UnlockLifetime);
    }

    /// <summary>Locks this browser again. Other browsers keep their unlocks until they run out.</summary>
    public static void Lock(HttpContext http) =>
        http.Response.Cookies.Delete(CookieName, CookieOptions(http));

    /// <summary>When checking resumes, for a reader who is locked out now.</summary>
    public async Task<DateTime?> LockedUntilAsync(string userId, DateTime now, CancellationToken ct)
    {
        var until = await _db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.PrivatePinLockedUntil)
            .FirstOrDefaultAsync(ct);

        return until > now ? until : null;
    }

    private void WriteCookie(HttpContext http, string userId, string pinStamp)
    {
        var expires = _clock.GetUtcNow() + UnlockLifetime;
        var value = _protector.Protect($"{userId}\n{pinStamp}", expires);
        http.Response.Cookies.Append(CookieName, value, CookieOptions(http));
    }

    private (string UserId, string PinStamp, DateTimeOffset Expires)? ReadCookie(HttpContext http)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var raw) || string.IsNullOrEmpty(raw)) return null;

        try
        {
            var payload = _protector.Unprotect(raw, out var expires);
            var parts = payload.Split('\n');
            return parts.Length == 2 ? (parts[0], parts[1], expires) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Expired, tampered with, or made with a key this instance no longer holds: locked.
            return null;
        }
    }

    /// <summary>
    /// HttpOnly so script on the page cannot read it, Strict so no other site can make a request
    /// that carries it, scoped to the API, and with no expiry, so it ends with the browser session.
    /// </summary>
    private static CookieOptions CookieOptions(HttpContext http) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = http.Request.IsHttps,
        Path = "/api",
        IsEssential = true,
    };
}

/// <summary>What one attempt at the PIN came to.</summary>
public abstract record UnlockOutcome
{
    private UnlockOutcome() { }

    public sealed record Unlocked(DateTimeOffset Until) : UnlockOutcome;

    public sealed record Wrong(int AttemptsLeft) : UnlockOutcome;

    public sealed record LockedOut(DateTime? Until) : UnlockOutcome;

    public sealed record NoPin : UnlockOutcome;
}
