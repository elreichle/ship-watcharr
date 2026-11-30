using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.PrivateFavorites;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ao3Tracker.Tests;

/// <summary>
/// Favorites kept behind a PIN. What carries the risk is that the lock is the server's: while
/// locked, a private favorite has to be missing from every answer, not just unstyled in one. Also
/// that the PIN cannot be guessed at speed, and that an unlock belongs to one reader and one PIN.
/// </summary>
public class PrivateFavoritesTests : IDisposable
{
    private const string Lexa = "Clarke Griffin/Lexa";
    private const string Password = "Correct-Horse-9";
    private const string Pin = "2468";

    private readonly LibraryTestHost _host = new();

    public void Dispose()
    {
        _host.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- the PIN -------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_account_has_no_pin_and_is_locked()
    {
        var emma = await SeedUserAsync();

        var status = Status(await _host.NewPrivateFavoritesRequest(emma).GetStatus(default));

        Assert.False(status.HasPin);
        Assert.False(status.Unlocked);
        Assert.Null(status.PrivateCount);
    }

    [Fact]
    public async Task Setting_a_pin_needs_the_account_password()
    {
        var emma = await SeedUserAsync();

        var result = await _host.NewPrivateFavoritesRequest(emma).SetPin(new("not it", Pin), default);

        Assert.True(Rejected(result, nameof(SetPrivatePinRequest.CurrentPassword)));
        Assert.False(Status(await _host.NewPrivateFavoritesRequest(emma).GetStatus(default)).HasPin);
    }

    [Fact]
    public async Task Wrong_passwords_here_count_toward_the_account_lockout()
    {
        var emma = await SeedUserAsync();

        for (var i = 0; i < 5; i++)
            await _host.NewPrivateFavoritesRequest(emma).SetPin(new("not it", Pin), default);

        var result = await _host.NewPrivateFavoritesRequest(emma).SetPin(new(Password, Pin), default);

        Assert.Equal(429, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.False(Status(await _host.NewPrivateFavoritesRequest(emma).GetStatus(default)).HasPin);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("1234567890123")]
    [InlineData("12a4")]
    [InlineData("")]
    public async Task A_pin_is_four_to_twelve_digits(string pin)
    {
        var emma = await SeedUserAsync();

        var result = await _host.NewPrivateFavoritesRequest(emma).SetPin(new(Password, pin), default);

        Assert.True(Rejected(result, nameof(SetPrivatePinRequest.Pin)));
    }

    [Fact]
    public async Task The_pin_is_stored_hashed()
    {
        var emma = await SeedUserAsync();
        await SetPinAsync(emma);

        await using var db = _host.NewContext();
        var hash = await db.Users.Where(u => u.Id == emma.Id).Select(u => u.PrivatePinHash).SingleAsync();
        Assert.NotNull(hash);
        Assert.DoesNotContain(Pin, hash);
    }

    // ---- making a favorite private -------------------------------------------------------------

    [Fact]
    public async Task A_favorite_cannot_be_made_private_before_a_pin_is_set()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);

        var result = await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);

        Assert.True(Rejected(result, nameof(SetWorkStateRequest.IsPrivate)));
    }

    [Fact]
    public async Task Favorites_are_public_unless_marked_private()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);

        var saved = State(await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true), default));

        Assert.True(saved.IsFavorite);
        Assert.False(saved.IsPrivate);
    }

    [Fact]
    public async Task A_save_that_says_nothing_about_privacy_keeps_it()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);

        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);
        var rerated = State(await _host.NewWorksRequest(emma).SetWorkState(1, new(Rating: 8, IsFavorite: true), default));

        Assert.True(rerated.IsPrivate);
    }

    [Fact]
    public async Task Taking_the_favorite_off_takes_the_privacy_with_it()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);

        await _host.NewWorksRequest(emma).SetWorkState(1, new("Read", IsFavorite: true, IsPrivate: true), default);
        var unfavorited = State(await _host.NewWorksRequest(emma).SetWorkState(1, new("Read", IsFavorite: false), default));

        Assert.False(unfavorited.IsPrivate);

        await using var db = _host.NewContext();
        Assert.False((await db.UserWorkStates.SingleAsync()).IsPrivate);
    }

    // ---- hidden while locked -------------------------------------------------------------------

    [Fact]
    public async Task A_private_favorite_is_missing_from_everything_while_locked()
    {
        var emma = await SeedUserAsync();
        var ship = await WatchAsync(emma);
        await SeedWorksAsync(ship, 1, 2);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);
        await SeedDownloadAndNotificationAsync(emma, ship, workId: 1);

        Lock();

        var works = Works(await _host.NewWorksRequest(emma).GetWorks(ct: default));
        Assert.Equal([2L], works.Items.Select(w => w.Id));

        var favorites = Works(await _host.NewWorksRequest(emma).GetWorks(favoritesOnly: true, ct: default));
        Assert.Empty(favorites.Items);

        Assert.IsType<NotFoundResult>((await _host.NewWorksRequest(emma).GetWork(1, default)).Result);
        Assert.IsType<NotFoundResult>((await _host.NewWorksRequest(emma).GetWorkState(1, default)).Result);

        var downloads = Assert.IsAssignableFrom<IReadOnlyList<DownloadDto>>(
            Assert.IsType<OkObjectResult>((await _host.NewDownloadsRequest(emma).GetDownloads(default)).Result).Value);
        Assert.Empty(downloads);

        var notifications = Assert.IsType<PagedResult<NotificationDto>>(Assert.IsType<OkObjectResult>(
            (await _host.Notifications(emma).GetNotifications(ct: default)).Result).Value);
        Assert.Empty(notifications.Items);
        var unread = Assert.IsType<UnreadNotificationsDto>(Assert.IsType<OkObjectResult>(
            (await _host.Notifications(emma).GetUnreadCount(default)).Result).Value);
        Assert.Equal(0, unread.Unread);

        var stats = Assert.IsType<StatsDto>(Assert.IsType<OkObjectResult>(
            (await _host.Stats(emma).GetStats(ct: default)).Result).Value);
        Assert.Equal(1, stats.Corpus.WorkCount);
    }

    [Fact]
    public async Task A_locked_reader_cannot_change_or_remove_a_private_favorite()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);

        Lock();

        Assert.IsType<NotFoundResult>(
            (await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: false), default)).Result);
        Assert.IsType<NotFoundResult>(await _host.NewWorksRequest(emma).RemoveFromLibrary(1, default));

        await using var db = _host.NewContext();
        Assert.True((await db.UserWorkStates.SingleAsync()).IsPrivate);
    }

    [Fact]
    public async Task The_right_pin_brings_them_back()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1, 2);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);

        Lock();
        var status = await UnlockAsync(emma, Pin);

        Assert.True(status.Unlocked);
        Assert.Equal(1, status.PrivateCount);

        var favorites = Works(await _host.NewWorksRequest(emma).GetWorks(favoritesOnly: true, ct: default));
        var only = Assert.Single(favorites.Items);
        Assert.Equal(1, only.Id);
        Assert.True(only.State.IsPrivate);
    }

    [Fact]
    public async Task Locking_again_hides_them_again()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);

        var locking = _host.NewPrivateFavoritesRequest(emma);
        var status = Status(await locking.Lock(default));
        TakeCookie(locking);

        Assert.False(status.Unlocked);
        Assert.Empty(Works(await _host.NewWorksRequest(emma).GetWorks(ct: default)).Items);
    }

    [Fact]
    public async Task A_public_favorite_is_shown_while_locked()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true), default);

        Lock();

        Assert.Single(Works(await _host.NewWorksRequest(emma).GetWorks(favoritesOnly: true, ct: default)).Items);
    }

    [Fact]
    public async Task One_readers_private_favorite_hides_nothing_from_another()
    {
        var emma = await SeedUserAsync();
        var raven = await SeedUserAsync("raven");
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await WatchAsync(raven);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);

        Lock();

        Assert.Single(Works(await _host.NewWorksRequest(raven).GetWorks(ct: default)).Items);
    }

    [Fact]
    public async Task An_unlock_is_for_one_reader_only()
    {
        var emma = await SeedUserAsync();
        var raven = await SeedUserAsync("raven");
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await WatchAsync(raven);
        await SetPinAsync(raven);
        await _host.NewWorksRequest(raven).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);
        await SetPinAsync(emma);

        // Emma's unlock cookie, presented by Raven's session.
        Assert.Empty(Works(await _host.NewWorksRequest(raven).GetWorks(ct: default)).Items);
        Assert.False(Status(await _host.NewPrivateFavoritesRequest(raven).GetStatus(default)).Unlocked);
    }

    [Fact]
    public async Task Changing_the_pin_ends_unlocks_made_with_the_old_one()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);
        var oldUnlock = _host.Cookie;

        await SetPinAsync(emma, "13579");

        _host.Cookie = oldUnlock;
        Assert.Empty(Works(await _host.NewWorksRequest(emma).GetWorks(ct: default)).Items);
    }

    [Fact]
    public async Task A_tampered_cookie_unlocks_nothing()
    {
        var emma = await SeedUserAsync();
        await SeedWorksAsync(await WatchAsync(emma), 1);
        await SetPinAsync(emma);
        await _host.NewWorksRequest(emma).SetWorkState(1, new(IsFavorite: true, IsPrivate: true), default);

        _host.Cookie = $"{PrivateFavoritesLock.CookieName}={emma.Id}";

        Assert.Empty(Works(await _host.NewWorksRequest(emma).GetWorks(ct: default)).Items);
    }

    // ---- guessing ------------------------------------------------------------------------------

    [Fact]
    public async Task A_wrong_pin_unlocks_nothing()
    {
        var emma = await SeedUserAsync();
        await SetPinAsync(emma);
        Lock();

        var unlocking = _host.NewPrivateFavoritesRequest(emma);
        var result = await unlocking.Unlock(new("0000"), default);

        Assert.True(Rejected(result, nameof(UnlockPrivateFavoritesRequest.Pin)));
        Assert.DoesNotContain(unlocking.Response.Headers.SetCookie, c => c!.StartsWith(PrivateFavoritesLock.CookieName + "="));
    }

    [Fact]
    public async Task Five_wrong_pins_lock_pin_entry_even_for_the_right_one()
    {
        var emma = await SeedUserAsync();
        await SetPinAsync(emma);
        Lock();

        for (var i = 0; i < PrivateFavoritesLock.MaxFailedAttempts; i++)
            await _host.NewPrivateFavoritesRequest(emma).Unlock(new("0000"), default);

        var result = await _host.NewPrivateFavoritesRequest(emma).Unlock(new(Pin), default);

        var problem = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(429, problem.StatusCode);
        Assert.NotNull(Status(await _host.NewPrivateFavoritesRequest(emma).GetStatus(default)).LockedOutUntil);
    }

    [Fact]
    public async Task Pin_entry_opens_again_after_the_lockout()
    {
        var emma = await SeedUserAsync();
        await SetPinAsync(emma);
        Lock();

        for (var i = 0; i < PrivateFavoritesLock.MaxFailedAttempts; i++)
            await _host.NewPrivateFavoritesRequest(emma).Unlock(new("0000"), default);

        _host.Clock.Now += PrivateFavoritesLock.LockoutLength + TimeSpan.FromSeconds(1);

        Assert.True((await UnlockAsync(emma, Pin)).Unlocked);
    }

    [Fact]
    public async Task The_right_pin_resets_the_count_of_wrong_ones()
    {
        var emma = await SeedUserAsync();
        await SetPinAsync(emma);
        Lock();

        for (var i = 0; i < PrivateFavoritesLock.MaxFailedAttempts - 1; i++)
            await _host.NewPrivateFavoritesRequest(emma).Unlock(new("0000"), default);
        await UnlockAsync(emma, Pin);
        Lock();

        for (var i = 0; i < PrivateFavoritesLock.MaxFailedAttempts - 1; i++)
            await _host.NewPrivateFavoritesRequest(emma).Unlock(new("0000"), default);

        Assert.True((await UnlockAsync(emma, Pin)).Unlocked);
    }

    // ---- fixture -------------------------------------------------------------------------------

    private async Task<ApplicationUser> SeedUserAsync(string name = "emma")
    {
        var user = _host.SeedUser(name);

        await _host.WithScopeAsync(async services =>
        {
            var users = services.GetRequiredService<UserManager<ApplicationUser>>();
            var stored = await users.FindByIdAsync(user.Id);
            // As UserManager.CreateAsync would leave an account created through registration.
            await users.SetLockoutEnabledAsync(stored!, true);
            var result = await users.AddPasswordAsync(stored!, Password);
            Assert.True(result.Succeeded);
        });

        return user;
    }

    /// <summary>Sets the PIN and keeps the unlock it answers with, the way a browser would.</summary>
    private async Task SetPinAsync(ApplicationUser user, string pin = Pin)
    {
        var request = _host.NewPrivateFavoritesRequest(user);
        Assert.True(Status(await request.SetPin(new(Password, pin), default)).Unlocked);
        TakeCookie(request);
    }

    private async Task<PrivateFavoritesStatusDto> UnlockAsync(ApplicationUser user, string pin)
    {
        var request = _host.NewPrivateFavoritesRequest(user);
        var status = Status(await request.Unlock(new(pin), default));
        TakeCookie(request);
        return status;
    }

    private void Lock() => _host.Cookie = null;

    /// <summary>Copies the unlock cookie a response set into the next request's Cookie header.</summary>
    private void TakeCookie(ControllerBase controller)
    {
        var set = controller.Response.Headers.SetCookie
            .FirstOrDefault(c => c!.StartsWith(PrivateFavoritesLock.CookieName + "="));
        if (set is null) return;

        var pair = set.Split(';')[0];
        _host.Cookie = pair.EndsWith('=') ? null : pair;
    }

    private async Task<int> WatchAsync(ApplicationUser watcher)
    {
        var result = await _host.Ships(watcher).WatchShip(new(Lexa), default);
        return Assert.IsType<WatchedShipDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value).ShipId;
    }

    private async Task SeedWorksAsync(int shipId, params long[] ids)
    {
        await using var db = _host.NewContext();

        foreach (var id in ids)
        {
            db.Works.Add(new Work { Id = id, Title = $"Work {id}" });
            db.ShipWorks.Add(new ShipWork { ShipId = shipId, WorkId = id });
        }

        await db.SaveChangesAsync();
    }

    private async Task SeedDownloadAndNotificationAsync(ApplicationUser user, int shipId, long workId)
    {
        await using var db = _host.NewContext();

        db.Downloads.Add(new Download
        {
            UserId = user.Id,
            WorkId = workId,
            Format = Ao3DownloadFormat.Epub,
            Status = DownloadStatus.Pending,
            RequestedAt = DateTime.UtcNow,
        });
        db.Notifications.Add(new Notification
        {
            UserId = user.Id,
            ShipId = shipId,
            WorkId = workId,
            CreatedAt = DateTime.UtcNow,
        });

        await db.SaveChangesAsync();
    }

    private static PrivateFavoritesStatusDto Status(ActionResult<PrivateFavoritesStatusDto> result) =>
        Assert.IsType<PrivateFavoritesStatusDto>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static WorkStateDto State(ActionResult<WorkStateDto> result) =>
        Assert.IsType<WorkStateDto>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static PagedResult<WorkListItemDto> Works(ActionResult<PagedResult<WorkListItemDto>> result) =>
        Assert.IsType<PagedResult<WorkListItemDto>>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static bool Rejected<T>(ActionResult<T> result, string field)
    {
        var problem = Assert.IsType<ValidationProblemDetails>(
            Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        return problem.Errors.ContainsKey(field);
    }
}
