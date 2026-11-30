using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ao3Tracker.Api.Controllers;
using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ao3Tracker.Tests;

/// <summary>
/// System → Email and the "Forgot password?" flow it turns on. Run against a real
/// <see cref="UserManager{TUser}"/>, real Data Protection and a real database, because what matters
/// is that a link the mailer writes is one Identity accepts, exactly once, and that the stored mail
/// password survives encryption and never comes back out. Only the SMTP send itself is faked.
/// </summary>
public class EmailPasswordResetTests : IDisposable
{
    private const string Site = "https://ships.example.com";
    private const string AppPassword = "abcd efgh ijkl mnop";

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly List<IServiceScope> _scopes = [];
    private readonly RecordingSender _sender = new();

    public EmailPasswordResetTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddMvcCore(); // the real ProblemDetailsFactory behind ValidationProblem
        services.AddDbContext<AppDbContext, SqliteAppDbContext>(o => o.UseSqlite(_connection));
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services
            .AddIdentityCore<ApplicationUser>(options =>
            {
                options.Password.RequiredLength = 8;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.User.RequireUniqueEmail = false;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        services.AddScoped<EmailSettingsStore>();
        services.AddSingleton<IEmailSender>(_sender);
        services.AddScoped<PasswordResetMailer>();

        _provider = services.BuildServiceProvider();
        using var setup = _provider.CreateScope();
        setup.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        foreach (var scope in _scopes) scope.Dispose();
        _provider.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- System → Email ------------------------------------------------------------------------

    [Fact]
    public async Task A_non_admin_may_not_read_save_or_test_the_settings()
    {
        var sam = await SeedUserAsync("sam");

        Assert.IsType<ForbidResult>((await AdminEmail(sam).Get(default)).Result);
        Assert.IsType<ForbidResult>((await AdminEmail(sam).Save(GmailSettings(), default)).Result);
        Assert.IsType<ForbidResult>(await AdminEmail(sam).SendTest(new SendTestEmailRequest(null), default));
        Assert.False(await WithStoreAsync(s => s.IsConfiguredAsync()));
    }

    [Fact]
    public async Task Saved_settings_are_reported_back_without_the_password()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true);

        var saved = Body(await AdminEmail(emma).Save(GmailSettings(), default));
        var reread = Body(await AdminEmail(emma).Get(default));

        Assert.True(reread.IsConfigured);
        Assert.Equal("smtp.gmail.com", reread.SmtpHost);
        Assert.Equal(587, reread.SmtpPort);
        Assert.Equal("ships@gmail.com", reread.SmtpUsername);
        Assert.Equal(Site, reread.SiteAddress);
        Assert.DoesNotContain(AppPassword, JsonSerializer.Serialize(saved));
        Assert.DoesNotContain(AppPassword, JsonSerializer.Serialize(reread));

        var connection = await WithStoreAsync(s => s.GetConnectionAsync());
        Assert.Equal(AppPassword, connection!.Password);
        Assert.Equal("ships@gmail.com", connection.FromAddress); // blank From falls back to the login
    }

    [Fact]
    public async Task Saving_again_with_a_blank_password_keeps_the_stored_one()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true);
        await AdminEmail(emma).Save(GmailSettings(), default);

        Body(await AdminEmail(emma).Save(GmailSettings(password: "", site: "https://new.example.com"), default));

        var connection = await WithStoreAsync(s => s.GetConnectionAsync());
        Assert.Equal(AppPassword, connection!.Password);
        Assert.Equal("https://new.example.com", connection.SiteAddress);
    }

    [Fact]
    public async Task The_first_save_needs_a_password()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true);

        var result = await AdminEmail(emma).Save(GmailSettings(password: ""), default);

        AssertValidationProblem(result.Result, nameof(SaveEmailSettingsRequest.SmtpPassword));
        Assert.False(await WithStoreAsync(s => s.IsConfiguredAsync()));
    }

    [Theory]
    [InlineData("https://ships.example.com/", "https://ships.example.com")]
    [InlineData("  http://192.168.1.50:8080  ", "http://192.168.1.50:8080")]
    [InlineData("https://example.com/ships/", "https://example.com/ships")]
    public void A_site_address_is_kept_without_its_trailing_slash(string typed, string expected) =>
        Assert.Equal(expected, AdminEmailController.NormalizeSiteAddress(typed));

    [Theory]
    [InlineData("ships.example.com")]
    [InlineData("ftp://ships.example.com")]
    [InlineData("https://ships.example.com/?next=1")]
    [InlineData("/reset")]
    public async Task An_unusable_site_address_is_refused(string typed)
    {
        var emma = await SeedUserAsync("emma", isAdmin: true);

        var result = await AdminEmail(emma).Save(GmailSettings(site: typed), default);

        AssertValidationProblem(result.Result, nameof(SaveEmailSettingsRequest.SiteAddress));
    }

    [Fact]
    public async Task A_test_goes_to_the_admins_own_address_by_default()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true, email: "emma@example.com");
        await AdminEmail(emma).Save(GmailSettings(), default);

        Assert.IsType<OkObjectResult>(await AdminEmail(emma).SendTest(new SendTestEmailRequest(null), default));

        var sent = Assert.Single(_sender.Sent);
        Assert.Equal("emma@example.com", sent.Message.To);
        Assert.Equal(AppPassword, sent.Connection.Password);
    }

    [Fact]
    public async Task A_test_with_nowhere_to_go_says_so()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true);
        await AdminEmail(emma).Save(GmailSettings(), default);

        Assert.IsType<BadRequestObjectResult>(await AdminEmail(emma).SendTest(new SendTestEmailRequest(" "), default));
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task A_failed_test_shows_the_admin_what_the_mail_server_said()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true, email: "emma@example.com");
        await AdminEmail(emma).Save(GmailSettings(), default);
        _sender.Failure = new InvalidOperationException("535: Username and Password not accepted");

        var result = Assert.IsType<ObjectResult>(await AdminEmail(emma).SendTest(new SendTestEmailRequest(null), default));

        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
        Assert.Contains("Username and Password not accepted", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task Removing_the_settings_turns_password_reset_off()
    {
        var emma = await SeedUserAsync("emma", isAdmin: true);
        await AdminEmail(emma).Save(GmailSettings(), default);

        var removed = Body(await AdminEmail(emma).Remove(default));

        Assert.False(removed.IsConfigured);
        Assert.False(Body(await PasswordReset().GetAvailability(default)).Available);
    }

    // ---- asking for a link ---------------------------------------------------------------------

    [Fact]
    public async Task With_no_email_settings_the_reset_is_not_offered_and_nothing_is_sent()
    {
        await SeedUserAsync("sam", email: "sam@example.com");

        Assert.False(Body(await PasswordReset().GetAvailability(default)).Available);
        var result = await PasswordReset().RequestLink(new RequestPasswordResetRequest("sam"), default);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Asking_by_username_emails_a_link_built_on_the_saved_site_address()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "sam@example.com");

        Assert.True(Body(await PasswordReset().GetAvailability(default)).Available);
        AssertRequested(await PasswordReset().RequestLink(new RequestPasswordResetRequest("  sam "), default));

        var sent = Assert.Single(_sender.Sent);
        Assert.Equal("sam@example.com", sent.Message.To);
        Assert.StartsWith($"{Site}/reset-password?user=", LinkIn(sent));
    }

    [Fact]
    public async Task Asking_by_email_reaches_every_account_that_shares_the_address()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "Sam@Example.com");
        await SeedUserAsync("sam-alt", email: "sam@example.com");
        await SeedUserAsync("alex", email: "alex@example.com");

        AssertRequested(await PasswordReset().RequestLink(new RequestPasswordResetRequest("sam@example.com"), default));

        Assert.Equal(2, _sender.Sent.Count);
        Assert.DoesNotContain(_sender.Sent, s => s.Message.To == "alex@example.com");
    }

    [Fact]
    public async Task An_unknown_account_and_one_with_no_address_get_the_same_answer_and_no_mail()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("noemail");

        AssertRequested(await PasswordReset().RequestLink(new RequestPasswordResetRequest("nobody"), default));
        AssertRequested(await PasswordReset().RequestLink(new RequestPasswordResetRequest("noemail"), default));

        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Asking_again_straight_away_does_not_send_a_second_email()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "sam@example.com");

        await PasswordReset().RequestLink(new RequestPasswordResetRequest("sam"), default);
        AssertRequested(await PasswordReset().RequestLink(new RequestPasswordResetRequest("sam"), default));

        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task A_send_that_fails_is_not_reported_to_whoever_asked()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "sam@example.com");
        _sender.Failure = new InvalidOperationException("connection refused");

        AssertRequested(await PasswordReset().RequestLink(new RequestPasswordResetRequest("sam"), default));
    }

    // ---- using the link ------------------------------------------------------------------------

    [Fact]
    public async Task The_emailed_link_sets_a_new_password_and_clears_a_lockout()
    {
        await ConfigureEmailAsync();
        var sam = await SeedUserAsync("sam", email: "sam@example.com", password: "old-password");
        await WithUsersAsync(async users =>
        {
            var user = (await users.FindByIdAsync(sam.Id))!;
            await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(5));
            await users.AccessFailedAsync(user);
        });

        var (userId, token) = await RequestLinkAsync("sam");
        var result = await PasswordReset().Complete(new CompletePasswordResetRequest(userId, token, "brand-new-password"));

        Assert.IsType<NoContentResult>(result);
        await WithUsersAsync(async users =>
        {
            var user = (await users.FindByIdAsync(sam.Id))!;
            Assert.True(await users.CheckPasswordAsync(user, "brand-new-password"));
            Assert.False(await users.CheckPasswordAsync(user, "old-password"));
            Assert.False(await users.IsLockedOutAsync(user));
            Assert.Equal(0, await users.GetAccessFailedCountAsync(user));
        });
    }

    [Fact]
    public async Task A_link_works_once()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "sam@example.com", password: "old-password");
        var (userId, token) = await RequestLinkAsync("sam");

        await PasswordReset().Complete(new CompletePasswordResetRequest(userId, token, "first-new-password"));
        var again = await PasswordReset().Complete(new CompletePasswordResetRequest(userId, token, "second-new-password"));

        AssertInvalidLink(again);
    }

    [Fact]
    public async Task A_mangled_token_or_unknown_account_reads_as_an_expired_link()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "sam@example.com", password: "old-password");
        var (userId, token) = await RequestLinkAsync("sam");

        AssertInvalidLink(await PasswordReset().Complete(new CompletePasswordResetRequest(userId, "not*base64", "new-password-1")));
        AssertInvalidLink(await PasswordReset().Complete(new CompletePasswordResetRequest(userId, token[..^4] + "AAAA", "new-password-1")));
        AssertInvalidLink(await PasswordReset().Complete(new CompletePasswordResetRequest("no-such-user", token, "new-password-1")));
    }

    [Fact]
    public async Task A_too_short_password_is_refused_and_the_link_still_works()
    {
        await ConfigureEmailAsync();
        await SeedUserAsync("sam", email: "sam@example.com", password: "old-password");
        var (userId, token) = await RequestLinkAsync("sam");

        var tooShort = await PasswordReset().Complete(new CompletePasswordResetRequest(userId, token, "short"));
        var retried = await PasswordReset().Complete(new CompletePasswordResetRequest(userId, token, "long-enough-now"));

        AssertValidationProblem(tooShort, "PasswordTooShort");
        Assert.IsType<NoContentResult>(retried);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static SaveEmailSettingsRequest GmailSettings(string? password = AppPassword, string site = Site) =>
        new("smtp.gmail.com", 587, "ships@gmail.com", password, null, site);

    private async Task ConfigureEmailAsync()
    {
        var admin = await SeedUserAsync("admin", isAdmin: true);
        Body(await AdminEmail(admin).Save(GmailSettings(), default));
    }

    private async Task<(string UserId, string Token)> RequestLinkAsync(string username)
    {
        await PasswordReset().RequestLink(new RequestPasswordResetRequest(username), default);
        var link = new Uri(LinkIn(_sender.Sent[^1]));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Query);
        return (query["user"].ToString(), query["token"].ToString());
    }

    private static string LinkIn(SentEmail sent) =>
        Regex.Match(sent.Message.TextBody, @"https?://\S+").Value;

    private async Task<ApplicationUser> SeedUserAsync(
        string userName, bool isAdmin = false, string? email = null, string? password = null)
    {
        using var scope = _provider.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = userName, Email = email, IsAdmin = isAdmin };
        var result = password is null ? await users.CreateAsync(user) : await users.CreateAsync(user, password);
        Assert.True(result.Succeeded, string.Join(" ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private async Task WithUsersAsync(Func<UserManager<ApplicationUser>, Task> work)
    {
        using var scope = _provider.CreateScope();
        await work(scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
    }

    private async Task<T> WithStoreAsync<T>(Func<EmailSettingsStore, Task<T>> work)
    {
        using var scope = _provider.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<EmailSettingsStore>());
    }

    /// <summary>A scope per "request", so nothing is answered from a change tracker an earlier one warmed.</summary>
    private IServiceProvider NewRequest()
    {
        var scope = _provider.CreateScope();
        _scopes.Add(scope);
        return scope.ServiceProvider;
    }

    private AdminEmailController AdminEmail(ApplicationUser user)
    {
        var services = NewRequest();
        return Build(new AdminEmailController(
            services.GetRequiredService<UserManager<ApplicationUser>>(),
            services.GetRequiredService<EmailSettingsStore>(),
            services.GetRequiredService<IEmailSender>(),
            services.GetRequiredService<ILogger<AdminEmailController>>()), services, user);
    }

    private PasswordResetController PasswordReset()
    {
        var services = NewRequest();
        return Build(new PasswordResetController(
            services.GetRequiredService<UserManager<ApplicationUser>>(),
            services.GetRequiredService<EmailSettingsStore>(),
            services.GetRequiredService<PasswordResetMailer>()), services, user: null);
    }

    private static T Build<T>(T controller, IServiceProvider services, ApplicationUser? user) where T : ControllerBase
    {
        var identity = user is null
            ? new ClaimsIdentity()
            : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id)], "Test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = services, User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }

    private static T Body<T>(ActionResult<T> result) =>
        Assert.IsType<T>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static void AssertRequested(IActionResult result)
    {
        var accepted = Assert.IsType<AcceptedResult>(result);
        Assert.Contains(PasswordResetController.RequestedMessage, JsonSerializer.Serialize(accepted.Value));
    }

    private static void AssertInvalidLink(IActionResult result)
    {
        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("expired or has already been used", JsonSerializer.Serialize(bad.Value));
    }

    private static void AssertValidationProblem(IActionResult? result, string key)
    {
        var problem = Assert.IsType<ValidationProblemDetails>(Assert.IsAssignableFrom<ObjectResult>(result).Value);
        Assert.Contains(key, problem.Errors.Keys);
    }

    private sealed record SentEmail(SmtpConnection Connection, EmailMessage Message);

    private sealed class RecordingSender : IEmailSender
    {
        public List<SentEmail> Sent { get; } = [];
        public Exception? Failure { get; set; }

        public Task SendAsync(SmtpConnection connection, EmailMessage message, CancellationToken ct = default)
        {
            if (Failure is not null) throw Failure;
            Sent.Add(new SentEmail(connection, message));
            return Task.CompletedTask;
        }
    }
}
