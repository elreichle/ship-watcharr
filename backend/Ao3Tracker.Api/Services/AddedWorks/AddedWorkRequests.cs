using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Downloads;
using Microsoft.EntityFrameworkCore;

namespace Ao3Tracker.Api.Services.AddedWorks;

public sealed class AddedWorkWakeSignal : WakeSignal;

/// <summary>
/// A reader adding a work to their favorites by its link, and what follows once it is in.
/// </summary>
/// <remarks>
/// <para>Two halves, because a link usually names a work this instance has never read. The first
/// half, <see cref="RequestAsync"/>, runs inside the request and costs AO3 nothing: it records what
/// was asked for and wakes <see cref="AddedWorkWorker"/>, which reads the page through the one
/// rate-limited gate every request leaves by. The second half, <see cref="FavoriteAndDownloadAsync"/>,
/// runs once the work is in the library.</para>
///
/// <para><b>Every added work is fetched, even one the instance already holds.</b> A work another
/// reader's ship carries would otherwise go into the library at once while every other link waited
/// for its page — and the difference would tell this reader what somebody else on the instance
/// reads. The one exception is a work already in this reader's own library, which tells them nothing
/// they could not see.</para>
/// </remarks>
public sealed class AddedWorkRequests
{
    private const int MaxWriteAttempts = 3;

    private readonly AppDbContext _db;
    private readonly DownloadRequests _downloads;
    private readonly AddedWorkWakeSignal _wake;
    private readonly TimeProvider _time;

    public AddedWorkRequests(
        AppDbContext db,
        DownloadRequests downloads,
        AddedWorkWakeSignal wake,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _downloads = downloads;
        _wake = wake;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Records that this reader wants this work. Returns the row as it now stands: added straight
    /// away for a work already in their library, pending otherwise.
    /// </summary>
    /// <remarks>
    /// Pasting a link already pending or failed re-arms it: its attempts start again and it is due at
    /// once. Pasting one already added changes nothing but re-checks the favorite and the download,
    /// which is what a reader pasting it again is asking for.
    /// </remarks>
    public async Task<AddedWork> RequestAsync(string userId, long workId, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // Through the reader's ships, or an earlier add of this same link — either way a work they
        // can already open, so adding it says nothing about anybody else.
        // Private favorites included: this decides what to write, not what to show.
        var inLibrary = await WorkQueries.Reachable(_db, userId, shipId: null, includePrivate: true)
            .AnyAsync(w => w.Id == workId, ct);

        for (var attempt = 1; ; attempt++)
        {
            var row = await _db.AddedWorks.FirstOrDefaultAsync(a => a.UserId == userId && a.WorkId == workId, ct);
            var isInsert = row is null;

            row ??= new AddedWork { UserId = userId, WorkId = workId, RequestedAt = now };
            if (isInsert) _db.AddedWorks.Add(row);

            if (inLibrary)
            {
                // Kept as an added work even though a ship already carries it: the reader said they
                // want this one, and unfollowing the ship later must not take it away.
                if (row.Status != AddedWorkStatus.Added) row.AddedAt = now;
                row.Status = AddedWorkStatus.Added;
                row.NextAttemptAt = null;
                row.LastError = null;
            }
            else
            {
                row.Status = AddedWorkStatus.Pending;
                row.RequestedAt = now;
                row.Attempts = 0;
                row.NextAttemptAt = null;
                row.LastError = null;
                row.AddedAt = null;
            }

            try
            {
                await _db.SaveChangesAsync(ct);

                if (inLibrary) await FavoriteAndDownloadAsync(userId, workId, ct);
                else _wake.Wake();

                return row;
            }
            catch (DbUpdateException) when (attempt < MaxWriteAttempts)
            {
                // The unique index on (UserId, WorkId): the same reader pasted the same link twice
                // at once. The other request's row is the one to write onto.
                _db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Takes a work out of this reader's library and keeps it out. False when it was not in it.
    /// </summary>
    /// <remarks>
    /// <para>Everything of theirs about the work goes with it — status, rating, note, favorite, place
    /// in the reader, notifications and download requests — in one transaction, so a failure part
    /// way leaves the work in the library as it was rather than half-forgotten. What stays is the
    /// <see cref="AddedWorkStatus.Removed"/> row, which is the "kept out": it outranks every followed
    /// ship that carries the work, so a later walk of the tag cannot bring it back, and it stops the
    /// work being announced to them again.</para>
    /// <para>The shared rows are untouched. The work, its tags and any downloaded file belong to the
    /// instance, and other readers may have them in their own libraries.</para>
    /// <para>Pasting the work's link again is the way back: <see cref="RequestAsync"/> turns the row
    /// into a fresh pending request.</para>
    /// </remarks>
    /// <param name="includePrivate">Whether the caller's private favorites can be removed, which is
    /// whether this request has unlocked them. A locked reader cannot reach one to remove it.</param>
    public async Task<bool> RemoveFromLibraryAsync(string userId, long workId, bool includePrivate, CancellationToken ct)
    {
        if (!await WorkQueries.Reachable(_db, userId, shipId: null, includePrivate).AnyAsync(w => w.Id == workId, ct))
            return false;

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);

        var row = await _db.AddedWorks.FirstOrDefaultAsync(a => a.UserId == userId && a.WorkId == workId, ct);
        if (row is null)
        {
            row = new AddedWork { UserId = userId, WorkId = workId, RequestedAt = _time.GetUtcNow().UtcDateTime };
            _db.AddedWorks.Add(row);
        }

        row.Status = AddedWorkStatus.Removed;
        row.AddedAt = null;
        row.Attempts = 0;
        row.NextAttemptAt = null;
        row.LastError = null;
        await _db.SaveChangesAsync(ct);

        await _db.UserWorkStates.Where(s => s.UserId == userId && s.WorkId == workId).ExecuteDeleteAsync(ct);
        await _db.Downloads.Where(d => d.UserId == userId && d.WorkId == workId).ExecuteDeleteAsync(ct);
        await _db.ReadingPositions.Where(p => p.UserId == userId && p.WorkId == workId).ExecuteDeleteAsync(ct);
        await _db.Notifications.Where(n => n.UserId == userId && n.WorkId == workId).ExecuteDeleteAsync(ct);

        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Marks the work a favorite of this reader's and asks for its EPUB.
    /// </summary>
    /// <remarks>
    /// The download is asked for whatever <see cref="ApplicationUser.AutoDownloadFavorites"/> says:
    /// that setting is about the heart, and a reader adding a work by its link has asked for the
    /// work itself. It goes through <see cref="DownloadRequests"/> like the button on a work's page,
    /// so a file another reader already fetched completes at once and asking twice queues once.
    ///
    /// A state this reader already has keeps its status, rating and note, and a favorite already
    /// marked keeps its date.
    /// </remarks>
    public async Task FavoriteAndDownloadAsync(string userId, long workId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var state = await WorkQueries.StatesOf(_db, userId).FirstOrDefaultAsync(s => s.WorkId == workId, ct);

            if (state is not null && state.FavoritedAt is not null) break;

            if (state is null)
            {
                _db.UserWorkStates.Add(new UserWorkState
                {
                    UserId = userId,
                    WorkId = workId,
                    FavoritedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                state.FavoritedAt = now;
                state.UpdatedAt = now;
            }

            try
            {
                await _db.SaveChangesAsync(ct);
                break;
            }
            catch (DbUpdateException) when (attempt < MaxWriteAttempts)
            {
                // Another write of this reader's to the same work got in first — an insert that lost
                // the unique index, or an update to a row cleared meanwhile. Read again and re-apply.
                _db.ChangeTracker.Clear();
            }
        }

        var work = await _db.Works.AsNoTracking().FirstAsync(w => w.Id == workId, ct);
        await _downloads.RequestAsync(userId, work, Ao3DownloadFormat.Epub, ct);
    }
}
