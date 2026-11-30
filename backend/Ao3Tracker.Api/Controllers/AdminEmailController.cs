using System.ComponentModel.DataAnnotations;
using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Email;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Ao3Tracker.Api.Controllers;

/// <summary>
/// System → Email: the mail account this instance sends password reset links from. Admin only.
/// Like the AO3 login, the password goes in and never comes back out.
/// </summary>
[ApiController]
[Authorize]
[Route("api/admin/email")]
public class AdminEmailController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly EmailSettingsStore _settings;
    private readonly IEmailSender _sender;
    private readonly ILogger<AdminEmailController> _logger;

    public AdminEmailController(
        UserManager<ApplicationUser> userManager,
        EmailSettingsStore settings,
        IEmailSender sender,
        ILogger<AdminEmailController> logger)
    {
        _userManager = userManager;
        _settings = settings;
        _sender = sender;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<EmailSettingsDto>> Get(CancellationToken ct)
    {
        if (await GetAdminAsync() is null) return Forbid();
        return Ok(await DescribeAsync(ct));
    }

    [HttpPut]
    public async Task<ActionResult<EmailSettingsDto>> Save(SaveEmailSettingsRequest request, CancellationToken ct)
    {
        var admin = await GetAdminAsync();
        if (admin is null) return Forbid();

        var fromAddress = string.IsNullOrWhiteSpace(request.FromAddress) ? null : request.FromAddress.Trim();
        var siteAddress = NormalizeSiteAddress(request.SiteAddress);

        // Taken as typed, since whitespace in a password can be meaningful. Blank keeps the stored one.
        var password = string.IsNullOrWhiteSpace(request.SmtpPassword) ? null : request.SmtpPassword;

        if (fromAddress is not null && !new EmailAddressAttribute().IsValid(fromAddress))
            ModelState.AddModelError(nameof(request.FromAddress), "The From address is not a valid email address.");
        if (siteAddress is null)
            ModelState.AddModelError(nameof(request.SiteAddress),
                "The site address must be a full http:// or https:// address, like https://ships.example.com.");
        if (password is null && !await _settings.IsConfiguredAsync(ct))
            ModelState.AddModelError(nameof(request.SmtpPassword), "A password is required.");
        if (!ModelState.IsValid) return ValidationProblem(ModelState);

        await _settings.SaveAsync(new EmailSettingsInput(
            request.SmtpHost.Trim(),
            request.SmtpPort,
            request.SmtpUsername.Trim(),
            password,
            fromAddress,
            siteAddress!), ct);

        _logger.LogInformation("Email settings saved by {UserId}", admin.Id);
        return Ok(await DescribeAsync(ct));
    }

    [HttpDelete]
    public async Task<ActionResult<EmailSettingsDto>> Remove(CancellationToken ct)
    {
        var admin = await GetAdminAsync();
        if (admin is null) return Forbid();

        await _settings.RemoveAsync(ct);

        _logger.LogInformation("Email settings removed by {UserId}", admin.Id);
        return Ok(await DescribeAsync(ct));
    }

    /// <summary>
    /// Sends a test with the saved settings. The mail server's own error is shown as-is: only an
    /// admin sees it, and "Username and Password not accepted" is exactly what they need to read.
    /// </summary>
    [HttpPost("test")]
    public async Task<IActionResult> SendTest(SendTestEmailRequest request, CancellationToken ct)
    {
        var admin = await GetAdminAsync();
        if (admin is null) return Forbid();

        var connection = await _settings.GetConnectionAsync(ct);
        if (connection is null)
            return BadRequest(new { message = "Save the email settings first." });

        var to = string.IsNullOrWhiteSpace(request.To) ? admin.Email?.Trim() : request.To.Trim();
        if (string.IsNullOrWhiteSpace(to))
            return BadRequest(new { message = "Enter an address to send the test to, or save one under Settings → Account." });
        if (!new EmailAddressAttribute().IsValid(to))
            return BadRequest(new { message = $"'{to}' is not a valid email address." });

        try
        {
            await _sender.SendAsync(connection, new EmailMessage(
                to,
                "Ship Watcharr test email",
                $"""
                This is a test from Ship Watcharr at {connection.SiteAddress}.

                Email is working, so the sign-in page now offers "Forgot password?" to any account
                with an email address saved under Settings → Account.
                """), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Test email to the mail server at {Host}:{Port} failed", connection.Host, connection.Port);
            return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Could not send: {ex.Message}" });
        }

        return Ok(new { message = $"Sent to {to}. Check that inbox, and its spam folder." });
    }

    /// <summary>
    /// An absolute http(s) address with no query or fragment, trailing slash removed so a link is
    /// built as <c>{address}/reset-password</c>. A path is kept, for a site a proxy serves under
    /// one. Null when it is not usable.
    /// </summary>
    internal static string? NormalizeSiteAddress(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return null;

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private async Task<EmailSettingsDto> DescribeAsync(CancellationToken ct)
    {
        var summary = await _settings.GetSummaryAsync(ct);
        return summary is null
            ? new EmailSettingsDto(false, null, null, null, null, null, null)
            : new EmailSettingsDto(true, summary.SmtpHost, summary.SmtpPort, summary.SmtpUsername,
                summary.FromAddress, summary.SiteAddress, summary.UpdatedAt);
    }

    private async Task<ApplicationUser?> GetAdminAsync()
    {
        var user = await _userManager.GetUserAsync(User);
        return user?.IsAdmin == true ? user : null;
    }
}
