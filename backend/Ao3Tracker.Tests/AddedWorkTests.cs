using System.Net;
using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.AddedWorks;
using Ao3Tracker.Api.Services.Scraping;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Tests;

/// <summary>
/// Adding a work to one's favorites by its link, whatever ships one follows.
///
/// What carries the risk: that the work is visible to the reader who added it and to nobody else;
/// that adding it costs AO3 one request through the worker and none inside the request; that it ends
/// up favorited with its EPUB asked for; and that adding a work some other reader's ship already
/// carries behaves exactly like adding one nobody here has seen, so the answer cannot be used to
/// learn what other people on the instance read.
/// </summary>
public class AddedWorkTests : IDisposable
{
    private const long CapturedWorkId = 70441196;
    private const string CapturedLink = "https://archiveofourown.org/works/70441196/chapters/181234567#workskin";

    private readonly LibraryTestHost _host = new();

    public AddedWorkTests()
    {
        _host.Http.Responds = url => url.Contains($"/works/{CapturedWorkId}?", StringComparison.Ordinal)
            ? Page(Fixtures.Load(Fixtures.WorkPage), url)
            : new ScrapeHttpResponse("", HttpStatusCode.NotFound, FromCache: false, FinalUrl: url);
    }

    public void Dispose()
    {
        _host.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- reading the link ----------------------------------------------------------------------

    [Theory]
    [InlineData("https://archiveofourown.org/works/12345", 12345L)]
    [InlineData("https://archiveofourown.org/works/12345/chapters/678?view_adult=true#main", 12345L)]
    [InlineData("archiveofourown.org/works/12345", 12345L)]
    [InlineData("http://www.archiveofourown.org/works/12345", 12345L)]
    [InlineData("https://ao3.org/works/12345", 12345L)]
    [InlineData("https://archiveofourown.org/collections/somefest/works/12345", 12345L)]
    [InlineData("  12345  ", 12345L)]
    [InlineData("https://ao3.test/works/12345", 12345L)]
    public void Reads_the_work_number_out_of_a_link(string pasted, long expected)
    {
        Assert.Equal(expected, AddedWorkLink.TryParseWorkId(pasted, LibraryTestHost.BaseUrl));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a link")]
    [InlineData("https://example.com/works/12345")]
    [InlineData("https://archiveofourown.org.example.com/works/12345")]
    [InlineData("https://archiveofourown.org/series/12345")]
    [InlineData("https://archiveofourown.org/works")]
    [InlineData("ftp://archiveofourown.org/works/12345")]
    [InlineData("0")]
    public void Refuses_anything_that_is_not_an_AO3_work(string pasted)
    {
        Assert.Null(AddedWorkLink.TryParseWorkId(pasted, LibraryTestHost.BaseUrl));
    }

    [Fact]
    public async Task Answers_a_link_that_is_not_an_AO3_work_with_a_400()
    {
        var emma = _host.SeedUser();

        var result = await _host.NewAddedWorksRequest(emma).AddWork(new("https://example.com/works/1"), default);

        var problem = Assert.IsType<ValidationProblemDetails>(Assert.IsType<BadRequestObjectResult>(result.Result).Value);
        Assert.Contains(nameof(AddWorkRequest.Url), problem.Errors.Keys);
        Assert.Empty(await RowsAsync());
    }

    // ---- adding ---------------------------------------------------------------------------------

    [Fact]
    public async Task Queues_the_link_without_asking_AO3_anything_inside_the_request()
    {
        var emma = _host.SeedUser();

        var added = Accepted(await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default));

        Assert.Equal("Pending", added.Status);
        Assert.Equal(CapturedWorkId, added.WorkId);
        Assert.Null(added.Title);
        Assert.Empty(_host.Http.Requested);

        // The worker is told rather than left to its poll interval.
        Assert.True(await _host.AddedWorkWake.WaitAsync(TimeSpan.Zero));

        var listed = Assert.Single(List(await _host.NewAddedWorksRequest(emma).GetAddedWorks(default)));
        Assert.Equal(added.Id, listed.Id);
    }

    [Fact]
    public async Task Reads_the_page_and_puts_the_work_in_the_favorites_with_its_epub_asked_for()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();

        Assert.Single(_host.Http.Requested, url => url.Contains($"/works/{CapturedWorkId}?", StringComparison.Ordinal));

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(AddedWorkStatus.Added, row.Status);
        Assert.NotNull(row.AddedAt);

        // Written from the page, with no ship's claim on it.
        await using (var db = _host.NewContext())
        {
            var work = await db.Works.Include(w => w.Tags).SingleAsync(w => w.Id == CapturedWorkId);
            Assert.Equal("we chose to wait! marriage only after sex", work.Title);
            Assert.Equal(31, work.Tags.Count);
            Assert.NotNull(work.DetailFetchedAt);
            Assert.Empty(await db.ShipWorks.ToListAsync());

            var state = await db.UserWorkStates.SingleAsync();
            Assert.Equal(emma.Id, state.UserId);
            Assert.NotNull(state.FavoritedAt);

            // Asked for whatever the favorite-download setting says — it is off for a new account.
            var download = await db.Downloads.SingleAsync();
            Assert.Equal(Ao3DownloadFormat.Epub, download.Format);
            Assert.Equal(emma.Id, download.UserId);
        }

        // In the favorites list and the library, and openable, without following anything.
        var favorites = Body(await _host.NewWorksRequest(emma).GetWorks(favoritesOnly: true, ct: default));
        Assert.Equal(CapturedWorkId, Assert.Single(favorites.Items).Id);

        var library = Body(await _host.NewWorksRequest(emma).GetWorks(ct: default));
        Assert.Equal(CapturedWorkId, Assert.Single(library.Items).Id);

        Assert.IsType<OkObjectResult>((await _host.NewWorksRequest(emma).GetWork(CapturedWorkId, default)).Result);

        // No longer on the pending list: it made it.
        Assert.Empty(List(await _host.NewAddedWorksRequest(emma).GetAddedWorks(default)));
    }

    [Fact]
    public async Task Keeps_an_added_work_to_the_reader_who_added_it()
    {
        var emma = _host.SeedUser();
        var mercy = _host.SeedUser("mercy");
        await _host.SaveAo3LoginAsync();

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();

        Assert.Empty(Body(await _host.NewWorksRequest(mercy).GetWorks(ct: default)).Items);
        Assert.IsType<NotFoundResult>((await _host.NewWorksRequest(mercy).GetWork(CapturedWorkId, default)).Result);
        Assert.Empty(List(await _host.NewAddedWorksRequest(mercy).GetAddedWorks(default)));
    }

    [Fact]
    public async Task Leaves_an_added_work_out_of_a_feed_narrowed_to_a_ship()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();
        var shipId = await WatchAsync("Clarke Griffin/Lexa", emma);

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();

        Assert.Empty(Body(await _host.NewWorksRequest(emma).GetWorks(shipId: shipId, ct: default)).Items);
    }

    [Fact]
    public async Task Adds_a_work_already_in_the_readers_own_library_at_once()
    {
        var emma = _host.SeedUser();
        var shipId = await WatchAsync("Clarke Griffin/Lexa", emma);
        await SeedWorkAsync(CapturedWorkId, shipId);

        var added = Ok(await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default));

        Assert.Equal("Added", added.Status);
        Assert.Equal($"Work {CapturedWorkId}", added.Title);
        Assert.Empty(_host.Http.Requested);

        await using var db = _host.NewContext();
        Assert.NotNull((await db.UserWorkStates.SingleAsync()).FavoritedAt);
        Assert.Single(await db.Downloads.ToListAsync());
    }

    [Fact]
    public async Task Keeps_an_added_work_in_the_library_after_its_ship_is_unfollowed()
    {
        var emma = _host.SeedUser();
        var shipId = await WatchAsync("Clarke Griffin/Lexa", emma);
        await SeedWorkAsync(CapturedWorkId, shipId);

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.Ships(emma).UnwatchShip(shipId, default);

        Assert.Equal(CapturedWorkId, Assert.Single(Body(await _host.NewWorksRequest(emma).GetWorks(ct: default)).Items).Id);
    }

    [Fact]
    public async Task Fetches_a_work_another_readers_ship_carries_like_any_other()
    {
        // Adding it at once would tell emma that somebody on this instance follows a tag carrying it.
        var emma = _host.SeedUser();
        var mercy = _host.SeedUser("mercy");
        var shipId = await WatchAsync("Clarke Griffin/Lexa", mercy);
        await SeedWorkAsync(CapturedWorkId, shipId);

        var added = Accepted(await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default));

        Assert.Equal("Pending", added.Status);
        Assert.Null(added.Title);
        Assert.IsType<NotFoundResult>((await _host.NewWorksRequest(emma).GetWork(CapturedWorkId, default)).Result);
    }

    [Fact]
    public async Task Pasting_a_link_twice_keeps_one_request()
    {
        var emma = _host.SeedUser();

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.NewAddedWorksRequest(emma).AddWork(new($"{CapturedWorkId}"), default);

        Assert.Single(await RowsAsync());
    }

    // ---- when it does not work -----------------------------------------------------------------

    [Fact]
    public async Task Gives_up_at_once_on_a_work_AO3_says_does_not_exist()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();

        await _host.NewAddedWorksRequest(emma).AddWork(new("https://archiveofourown.org/works/999"), default);
        await _host.RunAddedWorkTickAsync();

        var failed = Assert.Single(List(await _host.NewAddedWorksRequest(emma).GetAddedWorks(default)));
        Assert.Equal("Failed", failed.Status);
        Assert.Contains("AO3 has no work 999", failed.LastError);

        await using var db = _host.NewContext();
        Assert.Empty(await db.Works.ToListAsync());
        Assert.Empty(await db.Downloads.ToListAsync());
    }

    [Fact]
    public async Task Dismissing_a_failed_request_removes_it()
    {
        var emma = _host.SeedUser();
        var mercy = _host.SeedUser("mercy");
        await _host.SaveAo3LoginAsync();

        var added = Accepted(await _host.NewAddedWorksRequest(emma).AddWork(new("999"), default));
        await _host.RunAddedWorkTickAsync();

        // Somebody else's request is not theirs to remove.
        Assert.IsType<NotFoundResult>(await _host.NewAddedWorksRequest(mercy).DeleteAddedWork(added.Id, default));

        Assert.IsType<NoContentResult>(await _host.NewAddedWorksRequest(emma).DeleteAddedWork(added.Id, default));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Waits_out_an_archive_that_is_down_rather_than_giving_up()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();
        _host.Http.Responds = url => new ScrapeHttpResponse("", HttpStatusCode.ServiceUnavailable, FromCache: false, FinalUrl: url);

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(AddedWorkStatus.Pending, row.Status);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.NextAttemptAt > _host.Clock.Now.UtcDateTime);
        Assert.Contains("busy or down", row.LastError);

        // Not due yet, so the next tick leaves it alone.
        var before = _host.Http.Requested.Count;
        await _host.RunAddedWorkTickAsync();
        Assert.Equal(before, _host.Http.Requested.Count);

        // Due once the backoff has passed, and read when AO3 is back.
        _host.Http.Responds = url => Page(Fixtures.Load(Fixtures.WorkPage), url);
        _host.Clock.Now = _host.Clock.Now.AddMinutes(2);
        await _host.RunAddedWorkTickAsync();

        Assert.Equal(AddedWorkStatus.Added, Assert.Single(await RowsAsync()).Status);
    }

    [Fact]
    public async Task Gives_up_on_a_page_that_never_reads_as_a_work_and_says_why()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();
        _host.Http.Responds = url => Page(Fixtures.Load(Fixtures.LoginPage), url);

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);

        for (var i = 0; i < AddedWorkFetcher.MaxUnreadableAttempts; i++)
        {
            await _host.RunAddedWorkTickAsync();
            _host.Clock.Now = _host.Clock.Now.AddHours(2);
        }

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(AddedWorkStatus.Failed, row.Status);
        Assert.Contains("AO3 login", row.LastError);

        // Pasting it again tries afresh.
        Accepted(await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default));
        var rearmed = Assert.Single(await RowsAsync());
        Assert.Equal(AddedWorkStatus.Pending, rearmed.Status);
        Assert.Equal(0, rearmed.Attempts);
        Assert.Null(rearmed.LastError);
    }

    [Fact]
    public async Task Holds_requests_while_the_instance_has_no_AO3_login()
    {
        var emma = _host.SeedUser();

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();

        Assert.Empty(_host.Http.Requested);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(AddedWorkStatus.Pending, row.Status);
        Assert.Equal(0, row.Attempts);
    }

    // ---- removing from the library -------------------------------------------------------------

    [Fact]
    public async Task Removing_an_added_work_takes_it_and_everything_about_it_out_of_the_library()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();
        await _host.NewWorksRequest(emma).SetWorkState(CapturedWorkId, new("Reading", 8, "a note", IsFavorite: true), default);
        await _host.NewReadingPositionRequest(emma).SetReadingPosition(CapturedWorkId, new(2, 10, 0.4), default);

        Assert.IsType<NoContentResult>(await _host.NewWorksRequest(emma).RemoveFromLibrary(CapturedWorkId, default));

        Assert.Empty(Body(await _host.NewWorksRequest(emma).GetWorks(ct: default)).Items);
        Assert.Empty(Body(await _host.NewWorksRequest(emma).GetWorks(favoritesOnly: true, ct: default)).Items);
        Assert.IsType<NotFoundResult>((await _host.NewWorksRequest(emma).GetWork(CapturedWorkId, default)).Result);

        await using var db = _host.NewContext();
        Assert.Empty(await db.UserWorkStates.ToListAsync());
        Assert.Empty(await db.Downloads.ToListAsync());
        Assert.Empty(await db.ReadingPositions.ToListAsync());
        Assert.Equal(AddedWorkStatus.Removed, (await db.AddedWorks.SingleAsync()).Status);

        // The shared row stays: it is the instance's, not this reader's.
        Assert.True(await db.Works.AnyAsync(w => w.Id == CapturedWorkId));

        // Not a request, so not on the pending list — and not something the dismiss button can undo.
        var row = await db.AddedWorks.SingleAsync();
        Assert.Empty(List(await _host.NewAddedWorksRequest(emma).GetAddedWorks(default)));
        Assert.IsType<NotFoundResult>(await _host.NewAddedWorksRequest(emma).DeleteAddedWork(row.Id, default));
    }

    [Fact]
    public async Task Keeps_a_removed_work_out_even_though_a_followed_ship_carries_it()
    {
        var emma = _host.SeedUser();
        var mercy = _host.SeedUser("mercy");
        var shipId = await WatchAsync("Clarke Griffin/Lexa", emma);
        await WatchAsync("Clarke Griffin/Lexa", mercy);
        await SeedWorkAsync(CapturedWorkId, shipId);
        await SeedWorkAsync(2, shipId);

        Assert.IsType<NoContentResult>(await _host.NewWorksRequest(emma).RemoveFromLibrary(CapturedWorkId, default));

        var library = Body(await _host.NewWorksRequest(emma).GetWorks(ct: default));
        Assert.Equal(2, Assert.Single(library.Items).Id);
        Assert.DoesNotContain(Body(await _host.NewWorksRequest(emma).GetWorks(shipId: shipId, ct: default)).Items,
            w => w.Id == CapturedWorkId);

        // Nobody else's library changes.
        Assert.Equal(2, Body(await _host.NewWorksRequest(mercy).GetWorks(ct: default)).TotalCount);
    }

    [Fact]
    public async Task Does_not_announce_a_removed_work_when_a_followed_ship_later_picks_it_up()
    {
        const long listedWorkId = 91156566;

        var emma = _host.SeedUser();
        var mercy = _host.SeedUser("mercy");
        await _host.SaveAo3LoginAsync();
        _host.Http.Responds = url => Page(Fixtures.Load(Fixtures.WorkPage), url);

        await _host.NewAddedWorksRequest(emma).AddWork(new($"{listedWorkId}"), default);
        await _host.RunAddedWorkTickAsync();
        await _host.NewWorksRequest(emma).RemoveFromLibrary(listedWorkId, default);

        var shipId = await WatchAsync("Clarke Griffin/Lexa", emma);
        await WatchAsync("Clarke Griffin/Lexa", mercy);
        await _host.IngestAsync(shipId, Fixtures.Load(Fixtures.AuthenticatedListing), announceToWatchers: true);

        await using var db = _host.NewContext();
        Assert.DoesNotContain(await db.Notifications.ToListAsync(), n => n.UserId == emma.Id && n.WorkId == listedWorkId);
        Assert.Contains(await db.Notifications.ToListAsync(), n => n.UserId == mercy.Id && n.WorkId == listedWorkId);

        // And the walk that carried it in has not put it back.
        Assert.DoesNotContain(Body(await _host.NewWorksRequest(emma).GetWorks(pageSize: 100, ct: default)).Items,
            w => w.Id == listedWorkId);
    }

    [Fact]
    public async Task Pasting_the_link_again_brings_a_removed_work_back()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();
        await _host.NewWorksRequest(emma).RemoveFromLibrary(CapturedWorkId, default);

        Assert.Equal("Pending", Accepted(await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default)).Status);
        await _host.RunAddedWorkTickAsync();

        var favorite = Assert.Single(Body(await _host.NewWorksRequest(emma).GetWorks(favoritesOnly: true, ct: default)).Items);
        Assert.Equal(CapturedWorkId, favorite.Id);
    }

    [Fact]
    public async Task Removing_a_work_not_in_the_library_is_a_404()
    {
        var emma = _host.SeedUser();
        var mercy = _host.SeedUser("mercy");
        var shipId = await WatchAsync("Clarke Griffin/Lexa", mercy);
        await SeedWorkAsync(CapturedWorkId, shipId);

        Assert.IsType<NotFoundResult>(await _host.NewWorksRequest(emma).RemoveFromLibrary(CapturedWorkId, default));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_request_cancelled_while_its_page_is_in_flight_stays_cancelled()
    {
        var emma = _host.SeedUser();
        await _host.SaveAo3LoginAsync();
        _host.Http.Responds = url =>
        {
            using (var db = _host.NewContext()) db.AddedWorks.ExecuteDelete();
            return Page(Fixtures.Load(Fixtures.WorkPage), url);
        };

        await _host.NewAddedWorksRequest(emma).AddWork(new(CapturedLink), default);
        await _host.RunAddedWorkTickAsync();

        Assert.Empty(await RowsAsync());
        Assert.Empty(Body(await _host.NewWorksRequest(emma).GetWorks(ct: default)).Items);

        await using var check = _host.NewContext();
        Assert.Empty(await check.UserWorkStates.ToListAsync());
        Assert.Empty(await check.Downloads.ToListAsync());
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static ScrapeHttpResponse Page(string html, string url) =>
        new(html, HttpStatusCode.OK, FromCache: false, FinalUrl: url);

    private async Task<int> WatchAsync(string tagName, ApplicationUser watcher)
    {
        var result = await _host.Ships(watcher).WatchShip(new(tagName), default);
        return Assert.IsType<WatchedShipDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value).ShipId;
    }

    private async Task SeedWorkAsync(long id, int shipId)
    {
        await using var db = _host.NewContext();
        db.Works.Add(new Work { Id = id, Title = $"Work {id}", UpdatedAt = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        db.ShipWorks.Add(new ShipWork { ShipId = shipId, WorkId = id });
        await db.SaveChangesAsync();
    }

    private async Task<List<AddedWork>> RowsAsync()
    {
        await using var db = _host.NewContext();
        return await db.AddedWorks.ToListAsync();
    }

    private static AddedWorkDto Accepted(ActionResult<AddedWorkDto> result) =>
        Assert.IsType<AddedWorkDto>(Assert.IsType<AcceptedResult>(result.Result).Value);

    private static AddedWorkDto Ok(ActionResult<AddedWorkDto> result) =>
        Assert.IsType<AddedWorkDto>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static List<AddedWorkDto> List(ActionResult<List<AddedWorkDto>> result) =>
        Assert.IsType<List<AddedWorkDto>>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static PagedResult<WorkListItemDto> Body(ActionResult<PagedResult<WorkListItemDto>> result) =>
        Assert.IsType<PagedResult<WorkListItemDto>>(Assert.IsType<OkObjectResult>(result.Result).Value);
}
