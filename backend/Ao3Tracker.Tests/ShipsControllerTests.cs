using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Scraping;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Tests;

/// <summary>
/// Following and unfollowing relationship tags.
///
/// Nearly every test here is really about one invariant: a ship is shared. Two users naming the
/// same tag must land on one row driven by one schedule, and unfollowing must cost the people
/// still watching nothing — because the alternative is N users triggering N identical multi-hour
/// backfills against volunteer-run infrastructure.
/// </summary>
public class ShipsControllerTests : IDisposable
{
    private readonly LibraryTestHost _host = new();

    public void Dispose()
    {
        _host.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- following -----------------------------------------------------------------------------

    [Fact]
    public async Task Following_a_tag_creates_the_ship_and_its_schedule()
    {
        var emma = _host.SeedUser();

        var body = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        Assert.Equal("Clarke Griffin/Lexa", body.TagName);

        await using var db = _host.NewContext();
        var ship = await db.Ships.SingleAsync();
        Assert.Equal("CLARKE GRIFFIN/LEXA", ship.CanonicalTagNameNormalized);
        Assert.Equal("Clarke%20Griffin*s*Lexa", ship.TagUrlSegment);

        var job = await db.ScrapeJobs.SingleAsync();
        Assert.Equal(ship.Id, job.ShipId);
        Assert.Equal(Ao3ScraperKeys.ShipIndex, job.ScraperKey);
        Assert.True(job.IsEnabled);

        // Null means "due now" — a newly followed ship should not wait an interval before anything
        // happens. The wake below is what stops it waiting out a poll tick either.
        Assert.Null(job.NextRunAt);
    }

    [Fact]
    public async Task Following_a_link_lands_on_the_same_ship_as_typing_its_tag()
    {
        var emma = _host.SeedUser();
        var sam = _host.SeedUser("sam");

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        var body = Created(await _host.Ships(sam).WatchShip(
            new("https://archiveofourown.org/tags/Clarke%20Griffin*s*Lexa/works"), default));

        Assert.Equal("Clarke Griffin/Lexa", body.TagName);

        await using var db = _host.NewContext();
        Assert.Equal(1, await db.Ships.CountAsync());
    }

    [Fact]
    public async Task Rejects_a_link_that_is_not_to_a_tag()
    {
        var emma = _host.SeedUser();

        var problem = Problem(await _host.Ships(emma).WatchShip(
            new("https://archiveofourown.org/works/12345"), default));

        Assert.Contains(nameof(AddWatchedShipRequest.TagName), problem.Errors.Keys);

        await using var db = _host.NewContext();
        Assert.Empty(await db.Ships.ToListAsync());
    }

    [Fact]
    public async Task Following_a_tag_wakes_the_scrape_worker()
    {
        // Without this the job is due immediately but nothing looks at it for up to a poll interval,
        // so the first pass on a tag someone just added appears to hang.
        var emma = _host.SeedUser();

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        Assert.True(await _host.ScrapeWake.WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task A_burst_of_follows_wakes_the_worker_once()
    {
        // One sweep picks up every job that is due, so signalling per follow would only spend
        // database round trips finding the work the first sweep already took.
        var emma = _host.SeedUser();

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        Created(await _host.Ships(emma).WatchShip(new("Korra/Asami Sato"), default));
        Created(await _host.Ships(emma).WatchShip(new("Kirk/Spock"), default));

        Assert.True(await _host.ScrapeWake.WaitAsync(TimeSpan.Zero));
        Assert.False(await _host.ScrapeWake.WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task Re_following_a_tag_you_already_follow_does_not_wake_the_worker()
    {
        // The conflict changes nothing about the schedule, so there is nothing new to sweep for.
        var emma = _host.SeedUser();
        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        await _host.ScrapeWake.WaitAsync(TimeSpan.Zero);

        await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default);

        Assert.False(await _host.ScrapeWake.WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task Following_a_tag_AO3_has_denied_does_not_wake_the_worker()
    {
        // Its schedule stays switched off, so a sweep would find nothing to run for it. Waking here
        // would turn a known-dead tag into a pointless database pass every time somebody follows it.
        //
        // The ship is seeded already denied rather than followed and then updated: verification is
        // what sets that state, and it runs long before a second person follows the same typo.
        var emma = _host.SeedUser();

        await using (var db = _host.NewContext())
        {
            db.Ships.Add(new Ship
            {
                CanonicalTagName = "Clarke Griffin/Lexaa",
                CanonicalTagNameNormalized = "CLARKE GRIFFIN/LEXAA",
                TagUrlSegment = Ao3TagUrl.ToUrlSegment("Clarke Griffin/Lexaa"),
                VerificationState = ShipVerificationState.NotFoundOnAo3,
            });
            await db.SaveChangesAsync();
        }

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexaa"), default));

        await using (var db = _host.NewContext())
            Assert.False((await db.ScrapeJobs.SingleAsync()).IsEnabled);

        Assert.False(await _host.ScrapeWake.WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task Trims_the_tag_before_storing_it()
    {
        var emma = _host.SeedUser();

        Created(await _host.Ships(emma).WatchShip(new("  Clarke Griffin/Lexa \n"), default));

        await using var db = _host.NewContext();
        Assert.Equal("Clarke Griffin/Lexa", (await db.Ships.SingleAsync()).CanonicalTagName);
    }

    [Fact]
    public async Task Two_users_following_the_same_tag_share_one_ship_and_one_schedule()
    {
        // The whole point of the design. A second Ship row here means the tag gets scraped twice.
        var emma = _host.SeedUser("emma");
        var sam = _host.SeedUser("sam");

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        Created(await _host.Ships(sam).WatchShip(new("Clarke Griffin/Lexa"), default));

        await using var db = _host.NewContext();
        Assert.Equal(1, await db.Ships.CountAsync());
        Assert.Equal(1, await db.ScrapeJobs.CountAsync());
        Assert.Equal(2, await db.WatchedShips.CountAsync());
    }

    [Fact]
    public async Task Matches_an_existing_tag_regardless_of_case()
    {
        // Comparing CanonicalTagName directly would find the existing ship on SQLite and create a
        // duplicate on PostgreSQL, so the same instance would behave differently per provider.
        var emma = _host.SeedUser("emma");
        var sam = _host.SeedUser("sam");

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        Created(await _host.Ships(sam).WatchShip(new("clarke griffin/lexa"), default));

        await using var db = _host.NewContext();
        Assert.Equal(1, await db.Ships.CountAsync());

        // The first spelling wins, rather than the second silently renaming the shared row.
        Assert.Equal("Clarke Griffin/Lexa", (await db.Ships.SingleAsync()).CanonicalTagName);
    }

    [Fact]
    public async Task Refuses_to_follow_the_same_tag_twice()
    {
        var emma = _host.SeedUser();

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        var result = await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default);

        Assert.IsType<ConflictObjectResult>(result.Result);

        await using var db = _host.NewContext();
        Assert.Equal(1, await db.WatchedShips.CountAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Rejects_a_blank_tag(string input)
    {
        var emma = _host.SeedUser();

        var problem = Problem(await _host.Ships(emma).WatchShip(new(input), default));

        Assert.True(problem.Errors.ContainsKey("TagName"));

        await using var db = _host.NewContext();
        Assert.Empty(db.Ships);
    }

    [Fact]
    public async Task Rejects_a_tag_longer_than_the_column()
    {
        // Without the check this is a 500 from the database rather than a readable 400.
        var emma = _host.SeedUser();

        var problem = Problem(await _host.Ships(emma).WatchShip(new(new string('x', 201)), default));

        Assert.True(problem.Errors.ContainsKey("TagName"));
    }

    [Fact]
    public async Task Accepts_a_platonic_pairing()
    {
        // No slash. Pinned because "require a /" reads like a sensible guard on a couple tag and
        // would reject every & pairing AO3 has.
        var emma = _host.SeedUser();

        var body = Created(await _host.Ships(emma)
            .WatchShip(new("Sam Winchester & Dean Winchester"), default));

        Assert.Equal("Sam Winchester & Dean Winchester", body.TagName);
    }

    // ---- unfollowing ---------------------------------------------------------------------------

    [Fact]
    public async Task Unfollowing_removes_only_the_subscription()
    {
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;

        Assert.IsType<NoContentResult>(await _host.Ships(emma).UnwatchShip(shipId, default));

        await using var db = _host.NewContext();
        Assert.Empty(db.WatchedShips);

        // The ship and its run history survive: re-following should resume, not restart a backfill
        // that has already cost AO3 hours of requests.
        Assert.Equal(1, await db.Ships.CountAsync());
        Assert.Equal(1, await db.ScrapeJobs.CountAsync());
    }

    [Fact]
    public async Task Unfollowing_disables_the_schedule_once_the_last_watcher_leaves()
    {
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;

        await _host.Ships(emma).UnwatchShip(shipId, default);

        await using var db = _host.NewContext();
        Assert.False((await db.ScrapeJobs.SingleAsync()).IsEnabled);
    }

    [Fact]
    public async Task Unfollowing_leaves_the_schedule_running_for_everyone_else()
    {
        // The failure this guards against is silent: one user leaving stops another user's ship
        // updating, and nothing reports an error.
        var emma = _host.SeedUser("emma");
        var sam = _host.SeedUser("sam");

        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;
        Created(await _host.Ships(sam).WatchShip(new("Clarke Griffin/Lexa"), default));

        await _host.Ships(emma).UnwatchShip(shipId, default);

        await using var db = _host.NewContext();
        Assert.True((await db.ScrapeJobs.SingleAsync()).IsEnabled);
    }

    [Fact]
    public async Task Re_following_a_dropped_tag_re_enables_its_existing_schedule()
    {
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;
        await _host.Ships(emma).UnwatchShip(shipId, default);

        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        await using var db = _host.NewContext();
        var job = await db.ScrapeJobs.SingleAsync();
        Assert.True(job.IsEnabled);
        Assert.Equal(1, await db.ScrapeJobs.CountAsync());
    }

    [Fact]
    public async Task Cannot_unfollow_a_ship_that_is_not_yours()
    {
        // Also the check that stops one user switching off another user's scrape schedule.
        var emma = _host.SeedUser("emma");
        var sam = _host.SeedUser("sam");
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;

        Assert.IsType<NotFoundResult>(await _host.Ships(sam).UnwatchShip(shipId, default));

        await using var db = _host.NewContext();
        Assert.Equal(1, await db.WatchedShips.CountAsync());
        Assert.True((await db.ScrapeJobs.SingleAsync()).IsEnabled);
    }

    // ---- listing -------------------------------------------------------------------------------

    [Fact]
    public async Task Lists_only_your_own_subscriptions()
    {
        var emma = _host.SeedUser("emma");
        var sam = _host.SeedUser("sam");
        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        Created(await _host.Ships(sam).WatchShip(new("Kirk/Spock"), default));

        var listed = List(await _host.Ships(emma).GetWatchedShips(default));

        Assert.Equal(["Clarke Griffin/Lexa"], listed.Select(s => s.TagName));
    }

    [Fact]
    public async Task Reports_how_many_people_share_a_ship()
    {
        var emma = _host.SeedUser("emma");
        var sam = _host.SeedUser("sam");
        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));
        Created(await _host.Ships(sam).WatchShip(new("Clarke Griffin/Lexa"), default));

        Assert.Equal(2, List(await _host.Ships(emma).GetWatchedShips(default)).Single().WatcherCount);
    }

    [Fact]
    public async Task Counts_only_works_currently_in_the_tag()
    {
        // A work that left the tag and one AO3 deleted are both still rows — the sweep records the
        // absence rather than dropping the history — and neither is "in this ship" any more.
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;

        await using (var db = _host.NewContext())
        {
            db.Works.AddRange(Work(1), Work(2), Work(3, isDeleted: true));
            db.ShipWorks.AddRange(
                new ShipWork { ShipId = shipId, WorkId = 1 },
                new ShipWork { ShipId = shipId, WorkId = 2, MissingSinceAt = DateTime.UtcNow },
                new ShipWork { ShipId = shipId, WorkId = 3 });
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, List(await _host.Ships(emma).GetWatchedShips(default)).Single().WorkCount);
    }

    [Fact]
    public async Task Reports_the_sweep_a_ship_is_in_the_middle_of()
    {
        // A sweep in flight beats the incremental pass on every tick until it reaches the end of
        // the listing, so a ship can go days collecting no new works. The cursor is the whole of
        // "is this ship being swept", and it lived nowhere a watcher could see it.
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;
        var startedAt = new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc);

        await using (var db = _host.NewContext())
        {
            var ship = await db.Ships.SingleAsync(s => s.Id == shipId);
            ship.LastFullSweepStartedAt = startedAt;
            ship.FullSweepNextPage = 12;
            await db.SaveChangesAsync();
        }

        var listed = List(await _host.Ships(emma).GetWatchedShips(default)).Single();

        Assert.Equal(12, listed.FullSweepNextPage);
        Assert.Equal(startedAt, listed.LastFullSweepStartedAt);

        // The sweep has not concluded anything, and the page has to be able to tell that apart from
        // one that walked the listing to its end.
        Assert.Null(listed.LastFullSweepCompletedAt);
    }

    [Fact]
    public async Task Reports_the_last_sweep_of_a_ship_not_being_swept()
    {
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;
        var completedAt = new DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Utc);

        await using (var db = _host.NewContext())
        {
            var ship = await db.Ships.SingleAsync(s => s.Id == shipId);
            ship.LastFullSweepStartedAt = completedAt.AddHours(-3);
            ship.LastFullSweepCompletedAt = completedAt;
            await db.SaveChangesAsync();
        }

        var listed = List(await _host.Ships(emma).GetWatchedShips(default)).Single();

        Assert.Null(listed.FullSweepNextPage);
        Assert.Equal(completedAt, listed.LastFullSweepCompletedAt);
    }

    [Fact]
    public async Task Reports_the_re_read_of_recent_works_a_ship_is_in_the_middle_of()
    {
        // A re-read in flight displaces the incremental pass the way a sweep does, and its window
        // is what the page names — "works updated since" the day it was fixed at.
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;
        var from = new DateTime(2026, 6, 3, 0, 0, 0, DateTimeKind.Utc);
        var startedAt = new DateTime(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);
        var lastCompletedAt = new DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Utc);

        await using (var db = _host.NewContext())
        {
            var ship = await db.Ships.SingleAsync(s => s.Id == shipId);
            ship.RecentSweepFrom = from;
            ship.RecentSweepNextPage = 3;
            ship.LastRecentSweepStartedAt = startedAt;
            ship.LastRecentSweepCompletedAt = lastCompletedAt;
            await db.SaveChangesAsync();
        }

        var listed = List(await _host.Ships(emma).GetWatchedShips(default)).Single();

        Assert.Equal(from, listed.RecentSweepFrom);
        Assert.Equal(3, listed.RecentSweepNextPage);
        Assert.Equal(startedAt, listed.LastRecentSweepStartedAt);
        Assert.Equal(lastCompletedAt, listed.LastRecentSweepCompletedAt);
    }

    [Fact]
    public async Task Reports_no_re_read_for_a_ship_that_has_never_had_one()
    {
        var emma = _host.SeedUser();
        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        var listed = List(await _host.Ships(emma).GetWatchedShips(default)).Single();

        Assert.Null(listed.RecentSweepFrom);
        Assert.Null(listed.RecentSweepNextPage);
        Assert.Null(listed.LastRecentSweepStartedAt);
        Assert.Null(listed.LastRecentSweepCompletedAt);
    }

    [Fact]
    public async Task Reports_that_no_scraper_can_run_the_schedule()
    {
        // Honest about this build: jobs are scheduled, but nothing is registered under
        // Ao3ScraperKeys.ShipIndex, so following a tag fetches nothing. The UI says so rather than
        // showing a permanently empty library with no explanation.
        var emma = _host.SeedUser();
        Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        var listed = List(await _host.Ships(emma).GetWatchedShips(default)).Single();

        Assert.True(listed.IsScheduled);
        Assert.False(listed.ScraperAvailable);
    }

    [Fact]
    public async Task A_newly_followed_tag_starts_unverified()
    {
        // Accepted on trust, checked after. The alternative — blocking the response on an AO3
        // request behind a 5–8s shared gate — has no predictable latency to offer the caller.
        var emma = _host.SeedUser();

        var body = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        Assert.Equal("Pending", body.VerificationState);
        Assert.Null(body.VerificationError);
        Assert.Null(body.RequestedTagName);
    }

    [Fact]
    public async Task Reports_that_verification_is_running()
    {
        Assert.True(Envelope(await _host.Ships(_host.SeedUser()).GetWatchedShips(default)).VerificationEnabled);
    }

    [Fact]
    public async Task Reports_that_verification_cannot_run_without_an_operator_contact()
    {
        // The page would otherwise show every ship stuck on "Checking…" with no visible reason, and
        // the setting that fixes it is admin-only.
        _host.OperatorContact = null;

        Assert.False(Envelope(await _host.Ships(_host.SeedUser()).GetWatchedShips(default)).VerificationEnabled);
    }

    [Fact]
    public async Task Reports_whether_an_ao3_login_is_configured()
    {
        // What the Ships page's held-scraping banner reads. Every user gets it, admin or not: the
        // empty library is visible to all of them, so the reason has to be too.
        var emma = _host.SeedUser();

        Assert.False(Envelope(await _host.Ships(emma).GetWatchedShips(default)).Ao3LoginConfigured);

        await _host.SaveAo3LoginAsync();

        Assert.True(Envelope(await _host.Ships(emma).GetWatchedShips(default)).Ao3LoginConfigured);
    }

    [Fact]
    public async Task Reports_an_available_scraper_once_one_is_registered()
    {
        using var host = new LibraryTestHost(new StubScraper(Ao3ScraperKeys.ShipIndex));
        var emma = host.SeedUser();
        Created(await host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default));

        Assert.True(List(await host.Ships(emma).GetWatchedShips(default)).Single().ScraperAvailable);
    }

    [Fact]
    public async Task Reports_where_the_backfill_stands_and_how_long_it_has_been_stuck()
    {
        // "Backfill failed" on its own tells an operator nothing they can act on. The page they are
        // told to fix it from needs the page it gave up at and the streak behind it, and the run
        // history is the only other place either number lives.
        var emma = _host.SeedUser();
        var shipId = Created(await _host.Ships(emma).WatchShip(new("Clarke Griffin/Lexa"), default)).ShipId;

        await using (var db = _host.NewContext())
        {
            var ship = await db.Ships.SingleAsync(s => s.Id == shipId);
            ship.BackfillState = ShipBackfillState.Failed;
            ship.BackfillNextPage = 40;
            ship.BackfillStalledRuns = 12;
            await db.SaveChangesAsync();
        }

        var listed = List(await _host.Ships(emma).GetWatchedShips(default)).Single();

        Assert.Equal("Failed", listed.BackfillState);
        Assert.Equal(40, listed.BackfillNextPage);
        Assert.Equal(12, listed.BackfillStalledRuns);
    }

    // ---- fixture -------------------------------------------------------------------------------

    private static Work Work(long id, bool isDeleted = false) => new()
    {
        Id = id,
        Title = $"Work {id}",
        IsDeleted = isDeleted,
    };

    private static WatchedShipDto Created(ActionResult<WatchedShipDto> result) =>
        Assert.IsType<WatchedShipDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);

    private static IReadOnlyList<WatchedShipDto> List(ActionResult<WatchedShipsDto> result) =>
        Envelope(result).Ships;

    private static WatchedShipsDto Envelope(ActionResult<WatchedShipsDto> result) =>
        Assert.IsType<WatchedShipsDto>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static ValidationProblemDetails Problem(ActionResult<WatchedShipDto> result) =>
        Assert.IsType<ValidationProblemDetails>(Assert.IsType<BadRequestObjectResult>(result.Result).Value);
}
