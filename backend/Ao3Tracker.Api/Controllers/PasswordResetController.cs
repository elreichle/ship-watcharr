using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ao3Tracker.Api.Controllers;

/// <summary>
/// "Forgot password?" for anyone signed out: ask for a link by username or email, then open it and
/// choose a new password. Only offered when an admin has set up System → Email; the server-side
/// <c>reset-password</c> command stays the way back in for an account with no email, or an
/// instance that sends none.
/// </summary>
[ApiController]
[Route("api/auth/password-reset")]
[EnableRateLimiting(RateLimitPolicy)]
public class PasswordResetController : ControllerBase
{
    /// <summary>Requests per client address — see Program.cs, where the policy is defined.</summary>
    public const string RateLimitPolicy = "password-reset";

    /// <summary>
    /// The one answer to every request, whether or not an account matched or has an address. Not a
    /// strong secret here — registration already says when a username is taken — but there is no
    /// reason to make this endpoint a second, quieter way to ask.
    /// </summary>
    public const string RequestedMessage =
        "If that account has an email address saved, a reset link is on its way. It works for one hour.";

    private readonly UserManager<ApplicationUser> _users;
    private readonly EmailSettingsStore _settings;
    private readonly PasswordResetMailer _mailer;

    public PasswordResetController(
        UserManager<ApplicationUser> users, EmailSettingsStore settings, PasswordResetMailer mailer)
    {
        _users = users;
        _settings = settings;
        _mailer = mailer;
    }

    /// <summary>Whether the sign-in page should show the link at all.</summary>
    [HttpGet]
    [DisableRateLimiting]
    public async Task<ActionResult<PasswordResetAvailabilityDto>> GetAvailability(CancellationToken ct) =>
        Ok(new PasswordResetAvailabilityDto(await _settings.IsConfiguredAsync(ct)));

    [HttpPost("request")]
    public async Task<IActionResult> RequestLink(RequestPasswordResetRequest request, CancellationToken ct)
    {
        if (!await _settings.IsConfiguredAsync(ct))
            return Conflict(new { message = "This instance cannot send email. Ask whoever runs it to reset your password." });

        await _mailer.RequestAsync(request.UsernameOrEmail, ct);
        return Accepted(new { message = RequestedMessage });
    }

    [HttpPost("complete")]
    public async Task<IActionResult> Complete(CompletePasswordResetRequest request)
    {
        var user = await _users.FindByIdAsync(request.UserId);
        var token = PasswordResetMailer.DecodeToken(request.Token);

        // One message for a missing account, a mangled token, an expired one and a used one: the
        // reader can do the same thing about all four, which is ask for a new link.
        if (user is null || token is null)
            return InvalidLink();

        var result = await _users.ResetPasswordAsync(user, token, request.NewPassword);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.InvalidToken)))
                return InvalidLink();

            foreach (var error in result.Errors)
                ModelState.AddModelError(error.Code, error.Description);
            return ValidationProblem(ModelState);
        }

        // Forgetting a password is usually what locked the account, and someone who just proved
        // they own its inbox should not then wait out five minutes to use the new one. Same as the
        // reset-password command. ResetPasswordAsync already changed the security stamp, which signs
        // the account out everywhere and retires every other link.
        await _users.SetLockoutEndDateAsync(user, null);
        await _users.ResetAccessFailedCountAsync(user);

        return NoContent();
    }

    private BadRequestObjectResult InvalidLink() => BadRequest(new
    {
        message = "This reset link has expired or has already been used. Ask for a new one.",
    });
}
