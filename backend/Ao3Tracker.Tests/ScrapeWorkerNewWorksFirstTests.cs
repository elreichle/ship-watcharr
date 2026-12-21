using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Scraping;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Tests;

/// <summary>
/// What the worker spends its requests on while AO3 is refusing most of them: new works, on the
/// ship that has waited longest, with every walk of older works left until AO3 answers again.
/// </summary>
public class ScrapeWorkerNewWorksFirstTests : IDisposable
{
    private readonly RecordingScraper _scraper = new();
    private readonly LibraryTestHost _host;

    public ScrapeWorkerNewWorksFirstTests() => _host = new LibraryTestHost(_scraper);

    public void Dispose()
    {
        _host.Dispose();
        GC.SuppressFinalize(this);
    }

    private DateTime Now => _host.Clock.Now.UtcDateTime;

    [Theory]
    [InlineData(ScrapeStopReason.Throttled)]
    [InlineData(ScrapeStopReason.Breaker)]
    public async Task Walks_wait_while_AO3_is_refusing_and_keep_their_place(string refusal)
    {
        await FollowAsync("Queued/Sweep", s => s.FullSweepRequestedAt = Now);
        await FollowAsync("Sweep/Underway", s => s.FullSweepNextPage = 7);
        await FollowAsync("Reread/Underway", s => s.RecentSweepNextPage = 4);
        await PastRunsAsync(refusal, ScrapeWorker.RefusalsThatMeanRefusing);

        await _host.NewScrapeWorker().RunDueJobsAsync(default);

        Assert.Equal(3, _scraper.Ran.Count);
        Assert.All(_scraper.Ran, r => Assert.Equal(ScrapeRunMode.Incremental, r.Mode));

        await using var db = _host.NewContext();
        Assert.NotNull((await db.Ships.SingleAsync(s => s.CanonicalTagName == "Queued/Sweep")).FullSweepRequestedAt);
        Assert.Equal(7, (await db.Ships.SingleAsync(s => s.CanonicalTagName == "Sweep/Underway")).FullSweepNextPage);
        Assert.Equal(4, (await db.Ships.SingleAsync(s => s.CanonicalTagName == "Reread/Underway")).RecentSweepNextPage);
    }

    [Fact]
    public async Task Walks_resume_once_AO3_answers_again()
    {
        await FollowAsync("Sweep/Underway", s => s.FullSweepNextPage = 7);
        await PastRunsAsync(ScrapeStopReason.Throttled, ScrapeWorker.RefusalWindow);
        await PastRunsAsync(
            ScrapeStopReason.Watermark, ScrapeWorker.RefusalWindow - ScrapeWorker.RefusalsThatMeanRefusing + 1);

        await _host.NewScrapeWorker().RunDueJobsAsync(default);

        Assert.Equal(ScrapeRunMode.FullSweep, Assert.Single(_scraper.Ran).Mode);
    }

    [Fact]
    public async Task A_new_ship_still_reads_its_back_catalogue_while_AO3_is_refusing()
    {
        await FollowAsync("New/Ship", s => s.BackfillState = ShipBackfillState.NotStarted);
        await PastRunsAsync(ScrapeStopReason.Throttled, ScrapeWorker.RefusalWindow);

        await _host.NewScrapeWorker().RunDueJobsAsync(default);

        Assert.Equal(ScrapeRunMode.Backfill, Assert.Single(_scraper.Ran).Mode);
    }

    [Fact]
    public async Task The_ship_unchecked_longest_goes_first_while_AO3_is_refusing()
    {
        // Due in the opposite order to the one they should run in.
        await FollowAsync("Checked/Today", s => s.LastIncrementalRunAt = Now.AddHours(-7), dueAgo: 4);
        await FollowAsync("Checked/November", s => s.LastIncrementalRunAt = Now.AddDays(-40), dueAgo: 3);
        await FollowAsync("Checked/October", s => s.LastIncrementalRunAt = Now.AddDays(-60), dueAgo: 2);
        await FollowAsync("Never/Checked", _ => { }, dueAgo: 1);

        // Never had an incremental pass either, but tried an hour ago: it must not go first each time.
        await FollowAsync(
            "Still/Backfilling", s => s.BackfillState = ShipBackfillState.InProgress, dueAgo: 5, lastRunHoursAgo: 1);
        await PastRunsAsync(ScrapeStopReason.Throttled, ScrapeWorker.RefusalWindow);

        await _host.NewScrapeWorker().RunDueJobsAsync(default);

        Assert.Equal(
            ["Never/Checked", "Checked/October", "Checked/November", "Checked/Today", "Still/Backfilling"],
            _scraper.Ran.Select(r => r.Tag));
    }

    [Fact]
    public async Task Ships_run_in_the_order_they_came_due_while_AO3_is_answering()
    {
        await FollowAsync("Checked/October", s => s.LastIncrementalRunAt = Now.AddDays(-60), dueAgo: 1);
        await FollowAsync("Checked/Today", s => s.LastIncrementalRunAt = Now.AddHours(-7), dueAgo: 2);

        await _host.NewScrapeWorker().RunDueJobsAsync(default);

        Assert.Equal(["Checked/Today", "Checked/October"], _scraper.Ran.Select(r => r.Tag));
    }

    [Fact]
    public async Task Ships_put_back_by_one_hold_come_due_together()
    {
        // So the tick after the hold picks the longest unchecked of all of them.
        await FollowAsync("Ship/One", _ => { });
        await FollowAsync("Ship/Two", _ => { });
        await FollowAsync("Ship/Three", _ => { });
        _host.Gate.Hold(TimeSpan.FromMinutes(30));

        await _host.NewScrapeWorker().RunDueJobsAsync(default);

        await using var db = _host.NewContext();
        var due = await db.ScrapeJobs.Select(j => j.NextRunAt!.Value).ToListAsync();
        Assert.All(due, d => Assert.Equal(Now.AddMinutes(30), d, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void One_refused_ship_among_healthy_ones_is_not_AO3_refusing()
    {
        Assert.False(ScrapeWorker.IsRefusing([]));
        Assert.False(ScrapeWorker.IsRefusing(Enumerable.Repeat(ScrapeStopReason.Breaker, 4)));
        Assert.False(ScrapeWorker.IsRefusing(Enumerable.Repeat(ScrapeStopReason.Error, 10)));
        Assert.True(ScrapeWorker.IsRefusing(Enumerable.Repeat(ScrapeStopReason.Breaker, 5)));
    }

    // ---- fixture -------------------------------------------------------------------------------

    /// <summary>A followed ship past its backfill and owed no walk, but for what <paramref name="arrange"/> says.</summary>
    private async Task FollowAsync(string tag, Action<Ship> arrange, int dueAgo = 1, int? lastRunHoursAgo = null)
    {
        await using (var seeding = _host.NewContext())
        {
            if (!await seeding.Users.AnyAsync())
            {
                _emma = _host.SeedUser();
                await _host.SaveAo3LoginAsync();
            }
        }

        var result = await _host.Ships(_emma!).WatchShip(new(tag), default);
        Assert.IsType<CreatedAtActionResult>(result.Result);

        await using var db = _host.NewContext();
        var ship = await db.Ships.SingleAsync(s => s.CanonicalTagName == tag);
        ship.BackfillState = ShipBackfillState.Complete;
        ship.LastFullSweepStartedAt = Now;
        arrange(ship);

        var job = await db.ScrapeJobs.SingleAsync(j => j.ShipId == ship.Id);
        job.NextRunAt = Now.AddHours(-dueAgo);
        job.LastRunAt = lastRunHoursAgo is { } hours ? Now.AddHours(-hours) : null;
        await db.SaveChangesAsync();
    }

    private ApplicationUser? _emma;

    private async Task PastRunsAsync(string stopReason, int count)
    {
        await using var db = _host.NewContext();
        var jobId = await db.ScrapeJobs.Select(j => j.Id).FirstAsync();

        // Saved one at a time: the rule reads them by id, so their order has to be the order written.
        for (var i = 0; i < count; i++)
        {
            db.ScrapeRuns.Add(new ScrapeRun
            {
                ScrapeJobId = jobId,
                Mode = ScrapeRunMode.FullSweep,
                Status = ScrapeRunStatus.Failed,
                StopReason = stopReason,
                StartedAt = Now.AddHours(-1),
                CompletedAt = Now.AddHours(-1),
            });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>Refuses every run, so AO3 stays refusing for the whole tick, and notes what was asked.</summary>
    private sealed class RecordingScraper : IAo3Scraper
    {
        public List<(string Tag, ScrapeRunMode Mode)> Ran { get; } = [];

        public string Key => Ao3ScraperKeys.ShipIndex;

        public bool Supports(ScrapeRunMode mode) => true;

        public Task<ScrapeOutcome> ExecuteAsync(ScrapeContext context, CancellationToken ct = default)
        {
            Ran.Add((context.Ship.CanonicalTagName, context.Mode));
            return Task.FromResult(ScrapeOutcome.Empty(ScrapeStopReason.Breaker));
        }
    }
}
