using System.Net;
using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Scraping;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ao3Tracker.Api.Services.AddedWorks;

/// <summary>
/// Reads the page of one work a reader added by its link, and puts the work in their library.
/// </summary>
/// <remarks>
/// One request per attempt, through <see cref="IRateLimitedHttpClient"/> like every other request
/// this application makes. What AO3 answers decides what happens to the request:
/// <list type="bullet">
/// <item>The work's page — the work is written, added, favorited and its EPUB queued.</item>
/// <item>A 404 — given up at once. That is AO3 saying there is no such work.</item>
/// <item>A timeout, a 429 or a 5xx — the archive failing rather than the work, so it is tried again
/// later, backing off, up to <see cref="MaxAttempts"/>.</item>
/// <item>Anything else, including a 200 that is not a work page (the login page a restricted work
/// sends a logged-out request to) — tried a few times, since a session can lapse between two
/// requests, and then given up with a reason the reader can act on.</item>
/// </list>
/// </remarks>
public sealed class AddedWorkFetcher
{
    /// <summary>How many times an archive that is failing is waited out before a request is given up.</summary>
    internal const int MaxAttempts = 8;

    /// <summary>How many unreadable answers about the work itself are taken before giving up.</summary>
    internal const int MaxUnreadableAttempts = 3;

    /// <summary>The longest a retry waits; the first waits a minute and each doubles up to this.</summary>
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    private readonly AppDbContext _db;
    private readonly IRateLimitedHttpClient _http;
    private readonly IWorkIngestor _ingestor;
    private readonly AddedWorkRequests _requests;
    private readonly Ao3HttpClientOptions _options;
    private readonly ILogger<AddedWorkFetcher> _logger;
    private readonly TimeProvider _time;

    public AddedWorkFetcher(
        AppDbContext db,
        IRateLimitedHttpClient http,
        IWorkIngestor ingestor,
        AddedWorkRequests requests,
        IOptions<Ao3HttpClientOptions> options,
        ILogger<AddedWorkFetcher> logger,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _http = http;
        _ingestor = ingestor;
        _requests = requests;
        _options = options.Value;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Tries one pending request. Does nothing for a row that is gone or no longer pending.</summary>
    public async Task FetchAsync(int addedWorkId, CancellationToken ct)
    {
        var row = await _db.AddedWorks.FirstOrDefaultAsync(a => a.Id == addedWorkId, ct);
        if (row is null || row.Status != AddedWorkStatus.Pending) return;

        row.Attempts++;
        var url = Ao3WorkPageUrl.For(_options.BaseUrl, row.WorkId);

        ScrapeHttpResponse response;
        try
        {
            response = await _http.GetAsync(url, ct);
        }
        catch (Exception ex) when (!ScrapeCancellation.IsShutdown(ex, ct))
        {
            _logger.LogWarning(ex, "Fetching added work {WorkId} failed", row.WorkId);
            await RetryAsync(row, "AO3 didn't answer.", MaxAttempts, ct);
            return;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            await FailAsync(row,
                $"AO3 has no work {row.WorkId}. It may have been deleted, or the link may be wrong.", ct);
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
        {
            await RetryAsync(row, $"AO3 is busy or down (it answered {(int)response.StatusCode}).", MaxAttempts, ct);
            return;
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            await RetryAsync(row, $"AO3 refused the work's page (it answered {(int)response.StatusCode}).",
                MaxUnreadableAttempts, ct);
            return;
        }

        var page = Ao3WorkPageParser.ParseWork(response.Content, row.WorkId);
        if (page is null)
        {
            await RetryAsync(row,
                "AO3 didn't serve the work's page. If the work is only for logged-in users, check the "
                + "instance's AO3 login under System.",
                MaxUnreadableAttempts, ct);
            return;
        }

        if (page.ParseWarnings > 0)
        {
            _logger.LogWarning(
                "Added work {WorkId} was read with {Warnings} field(s) missing from its page",
                row.WorkId, page.ParseWarnings);
        }

        try
        {
            await _ingestor.IngestWorkPageAsync(page, ct);
        }
        catch (DbUpdateException ex)
        {
            // Most likely a listing pass writing the same new work at the same moment. The page is
            // cached, so trying again shortly costs AO3 nothing.
            _logger.LogWarning(ex, "Writing added work {WorkId} failed", row.WorkId);
            _db.ChangeTracker.Clear();

            row = await _db.AddedWorks.FirstOrDefaultAsync(a => a.Id == addedWorkId, ct);
            if (row is null || row.Status != AddedWorkStatus.Pending) return;

            row.Attempts++;
            await RetryAsync(row, "The work couldn't be saved. Trying again shortly.", MaxAttempts, ct);
            return;
        }

        // Conditional rather than a save of the row read above: the reader can cancel the request, or
        // remove the work, while its page is in flight, and either must win over the fetch.
        var now = _time.GetUtcNow().UtcDateTime;
        var claimed = await _db.AddedWorks
            .Where(a => a.Id == addedWorkId && a.Status == AddedWorkStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Status, AddedWorkStatus.Added)
                .SetProperty(a => a.AddedAt, now)
                .SetProperty(a => a.NextAttemptAt, (DateTime?)null)
                .SetProperty(a => a.LastError, (string?)null), ct);

        if (claimed == 0) return;

        await _requests.FavoriteAndDownloadAsync(row.UserId, row.WorkId, ct);

        _logger.LogInformation("Added work {WorkId} to a reader's favorites", row.WorkId);
    }

    private async Task RetryAsync(AddedWork row, string reason, int maxAttempts, CancellationToken ct)
    {
        if (row.Attempts >= maxAttempts)
        {
            await FailAsync(row, reason, ct);
            return;
        }

        var minutes = Math.Min(Math.Pow(2, row.Attempts - 1), MaxBackoff.TotalMinutes);
        row.NextAttemptAt = _time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(minutes);
        row.LastError = reason;
        await _db.SaveChangesAsync(ct);
    }

    private async Task FailAsync(AddedWork row, string reason, CancellationToken ct)
    {
        row.Status = AddedWorkStatus.Failed;
        row.NextAttemptAt = null;
        row.LastError = reason;
        await _db.SaveChangesAsync(ct);

        _logger.LogWarning("Gave up adding work {WorkId}: {Reason}", row.WorkId, reason);
    }
}
