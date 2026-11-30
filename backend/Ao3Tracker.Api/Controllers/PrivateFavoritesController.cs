using System.Security.Claims;
using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.PrivateFavorites;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Api.Controllers;

/// <summary>
/// The PIN in front of the caller's private favorites: setting it, unlocking with it, and locking
/// again. See <see cref="PrivateFavoritesLock"/> for how an unlock is held.
/// </summary>
[ApiController]
[Authorize]
[Route("api/account/private-favorites")]
public class PrivateFavoritesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly PrivateFavoritesLock _lock;
    private readonly TimeProvider _clock;

    public PrivateFavoritesController(
        AppDbContext db,
        UserManager<ApplicationUser> userManager,
        PrivateFavoritesLock privateLock,
        TimeProvider clock)
    {
        _db = db;
        _userManager = userManager;
        _lock = privateLock;
        _clock = clock;
    }

    private string CurrentUserId => User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new InvalidOperationException("Authenticated request missing user id claim.");

    [HttpGet]
    public async Task<ActionResult<PrivateFavoritesStatusDto>> GetStatus(CancellationToken ct) =>
        Ok(await StatusAsync(CurrentUserId, ct));

    /// <summary>
    /// Sets the PIN, or replaces it. Replacing it is also how a forgotten PIN is reset: the
    /// account password is what this asks for, never the old PIN.
    /// </summary>
    [HttpPut("pin")]
    public async Task<ActionResult<PrivateFavoritesStatusDto>> SetPin(SetPrivatePinRequest request, CancellationToken ct)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return Unauthorized();

        if (!PrivateFavoritesLock.IsWellFormedPin(request.Pin))
        {
            ModelState.AddModelError(nameof(request.Pin),
                $"A PIN is {PrivateFavoritesLock.MinPinLength} to {PrivateFavoritesLock.MaxPinLength} digits.");
        }

        if (!ModelState.IsValid) return ValidationProblem(ModelState);

        // The password is checked against the same lockout as signing in, sharing its counter, so
        // a signed-in browser cannot use this endpoint to guess the password at leisure.
        if (await _userManager.IsLockedOutAsync(user))
        {
            return Problem(statusCode: StatusCodes.Status429TooManyRequests,
                detail: "Too many wrong passwords, so this account is locked for a while. Try again later.");
        }

        if (string.IsNullOrEmpty(request.CurrentPassword)
            || !await _userManager.CheckPasswordAsync(user, request.CurrentPassword))
        {
            await _userManager.AccessFailedAsync(user);
            ModelState.AddModelError(nameof(request.CurrentPassword), "That isn't your account password.");
            return ValidationProblem(ModelState);
        }

        await _userManager.ResetAccessFailedCountAsync(user);

        await _lock.SetPinAsync(HttpContext, user, request.Pin, ct);

        // The cookie written above is on the response, not this request, so the status is built
        // from what was just done rather than by re-reading the request's cookies.
        var status = await StatusAsync(user.Id, ct);
        return Ok(status with
        {
            HasPin = true,
            Unlocked = true,
            UnlockedUntil = _clock.GetUtcNow() + PrivateFavoritesLock.UnlockLifetime,
            LockedOutUntil = null,
            PrivateCount = await PrivateCountAsync(user.Id, ct),
        });
    }

    [HttpPost("unlock")]
    public async Task<ActionResult<PrivateFavoritesStatusDto>> Unlock(UnlockPrivateFavoritesRequest request, CancellationToken ct)
    {
        var userId = CurrentUserId;

        switch (await _lock.UnlockAsync(HttpContext, userId, request.Pin ?? "", ct))
        {
            case UnlockOutcome.Unlocked unlocked:
                return Ok(new PrivateFavoritesStatusDto(
                    HasPin: true,
                    Unlocked: true,
                    UnlockedUntil: unlocked.Until,
                    LockedOutUntil: null,
                    PrivateCount: await PrivateCountAsync(userId, ct)));

            case UnlockOutcome.NoPin:
                return Problem(statusCode: StatusCodes.Status409Conflict,
                    detail: "No PIN is set yet. Set one in Settings → Account first.");

            case UnlockOutcome.LockedOut locked:
                return Problem(statusCode: StatusCodes.Status429TooManyRequests,
                    detail: LockedOutMessage(locked.Until));

            case UnlockOutcome.Wrong wrong:
                ModelState.AddModelError(nameof(request.Pin), wrong.AttemptsLeft switch
                {
                    1 => "Wrong PIN. One more wrong try locks PIN entry for a while.",
                    _ => "Wrong PIN.",
                });
                return ValidationProblem(ModelState);

            default:
                throw new InvalidOperationException("Unhandled unlock outcome.");
        }
    }

    [HttpPost("lock")]
    public async Task<ActionResult<PrivateFavoritesStatusDto>> Lock(CancellationToken ct)
    {
        PrivateFavoritesLock.Lock(HttpContext);

        var status = await StatusAsync(CurrentUserId, ct);
        return Ok(status with { Unlocked = false, UnlockedUntil = null, PrivateCount = null });
    }

    private async Task<PrivateFavoritesStatusDto> StatusAsync(string userId, CancellationToken ct)
    {
        var hasPin = await _db.Users.Where(u => u.Id == userId).Select(u => u.PrivatePinHash != null).FirstOrDefaultAsync(ct);
        var until = await _lock.UnlockedUntilAsync(HttpContext, userId, ct);
        var lockedOut = await _lock.LockedUntilAsync(userId, _clock.GetUtcNow().UtcDateTime, ct);

        return new PrivateFavoritesStatusDto(
            hasPin,
            until is not null,
            until,
            lockedOut,
            until is null ? null : await PrivateCountAsync(userId, ct));
    }

    private Task<int> PrivateCountAsync(string userId, CancellationToken ct) =>
        WorkQueries.HiddenWorkIdsOf(_db, userId).CountAsync(ct);

    private string LockedOutMessage(DateTime? until)
    {
        var minutes = until is null
            ? 1
            : Math.Max(1, (int)Math.Ceiling((until.Value - _clock.GetUtcNow().UtcDateTime).TotalMinutes));
        return $"Too many wrong PINs, so PIN entry is locked for {minutes} more minute{(minutes == 1 ? "" : "s")}. "
            + "Until then even the right PIN will not work.";
    }
}
