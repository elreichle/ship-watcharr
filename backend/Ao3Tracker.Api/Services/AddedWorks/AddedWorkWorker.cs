using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Scraping;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Api.Services.AddedWorks;

/// <summary>
/// Reads the pages of works readers have added by their links.
/// </summary>
/// <remarks>
/// A sibling of <see cref="ShipVerificationWorker"/>, for the same reason: somebody pasted a link and
/// is watching for the work to arrive, so it runs promptly — woken by the paste rather than waiting
/// for a tick — and its requests go to the front of the gate. It still shares that gate, so it can
/// change who goes next but never how far apart requests leave.
///
/// Held, like the detail pass, while the instance may not talk to AO3 or is not logged in to it: a
/// work only for logged-in users would otherwise answer with the login page and spend the request's
/// attempts on a problem that was never the work's.
/// </remarks>
public class AddedWorkWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    /// <summary>Requests tried per tick, so a burst of pastes cannot hold the gate from everything else.</summary>
    private const int BatchSize = 10;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AddedWorkWakeSignal _wake;
    private readonly ILogger<AddedWorkWorker> _logger;

    /// <summary>Last logged allowed state; null until the first check. Logged on transition only.</summary>
    private bool? _allowed;

    public AddedWorkWorker(
        IServiceScopeFactory scopeFactory,
        AddedWorkWakeSignal wake,
        ILogger<AddedWorkWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _wake = wake;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await RunTickAsync(stoppingToken);
            }
            catch (Exception ex) when (!ScrapeCancellation.IsShutdown(ex, stoppingToken))
            {
                // Anything escaping a BackgroundService stops the host. See ScrapeCancellation.
                _logger.LogError(ex, "Unhandled error while adding works by their links");
            }

            await _wake.WaitAsync(PollInterval, stoppingToken);
        }
    }

    /// <summary>Internal so a test can run one tick without a host or a timer.</summary>
    internal async Task RunTickAsync(CancellationToken ct)
    {
        using var _ = Ao3AmbientPriority.Enter(Ao3RequestPriority.Interactive);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = (scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        var due = await db.AddedWorks
            .Where(a => a.Status == AddedWorkStatus.Pending)
            .Where(a => a.NextAttemptAt == null || a.NextAttemptAt <= now)
            .OrderBy(a => a.RequestedAt)
            .ThenBy(a => a.Id)
            .Select(a => a.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        // Checked after the query rather than before, so an instance with nothing pending does not
        // log itself as held every minute it has nothing to do.
        if (due.Count == 0) return;
        if (!await MayFetchAsync(scope.ServiceProvider, ct)) return;

        foreach (var id in due)
        {
            ct.ThrowIfCancellationRequested();

            // A scope per request, so one that failed to save cannot leave the next one's context
            // holding its half-written rows.
            using var perRequest = _scopeFactory.CreateScope();
            try
            {
                await perRequest.ServiceProvider.GetRequiredService<AddedWorkFetcher>().FetchAsync(id, ct);
            }
            catch (Exception ex) when (!ScrapeCancellation.IsShutdown(ex, ct))
            {
                _logger.LogError(ex, "Adding work request {AddedWorkId} failed unexpectedly", id);
            }
        }
    }

    private async Task<bool> MayFetchAsync(IServiceProvider services, CancellationToken ct)
    {
        var gate = await services.GetRequiredService<ScrapingGate>().EvaluateAsync(ct);

        if (!gate.CanScrape)
        {
            if (_allowed != false)
            {
                _logger.LogWarning("Adding works by their links is held.\n\n{Problem}", gate.Problem);
                _allowed = false;
            }

            return false;
        }

        var session = await services.GetRequiredService<IAo3SessionProvider>().EnsureSessionAsync(ct);

        if (!session.Success)
        {
            if (_allowed != false)
            {
                _logger.LogWarning(
                    "Adding works by their links is held: this instance is not logged in to AO3.\n\n{Error}",
                    session.Error);
                _allowed = false;
            }

            return false;
        }

        _allowed = true;
        return true;
    }
}
