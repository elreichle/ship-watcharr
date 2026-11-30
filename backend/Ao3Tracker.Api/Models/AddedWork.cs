namespace Ao3Tracker.Api.Models;

/// <summary>
/// One reader's claim on one work they added by its link, rather than through a ship they follow.
/// </summary>
/// <remarks>
/// <para>Per-user, like <see cref="WatchedShip"/>, and for the same reason: a work is a global row,
/// so "may this reader see it" has to be answered by something of theirs. A followed ship answers it
/// for every work the tag carries; this answers it for one work, whatever tags it carries. It is
/// what <c>WorkQueries.Reachable</c> and <c>WorkQueries.Library</c> read beside the ship
/// subscriptions, and nothing else makes a work visible to a reader who follows none of its ships.</para>
///
/// <para><see cref="WorkId"/> is deliberately not a foreign key. The row is written the moment the
/// link is pasted, before anything has been fetched — so for most of a <see cref="AddedWorkStatus.Pending"/>
/// row's life there is no <see cref="Work"/> for it to point at, and the id is only AO3's number for
/// the work. Only an <see cref="AddedWorkStatus.Added"/> row is a claim; the other two are a request
/// and its answer.</para>
///
/// <para>The same row is also how a reader takes a work out of their library for good:
/// <see cref="AddedWorkStatus.Removed"/> is the opposite claim, and wins over every followed ship
/// that carries the work. One row per reader per work, because a work is either one they want or
/// one they do not.</para>
/// </remarks>
public class AddedWork
{
    public int Id { get; set; }

    public string UserId { get; set; } = null!;
    public ApplicationUser User { get; set; } = null!;

    /// <summary>AO3's work number, read out of the link.</summary>
    public long WorkId { get; set; }

    public AddedWorkStatus Status { get; set; } = AddedWorkStatus.Pending;

    /// <summary>When the link was pasted — or pasted again, for a request re-armed after failing.</summary>
    public DateTime RequestedAt { get; set; }

    /// <summary>When the work's page was read and it joined this reader's library. Null until then.</summary>
    public DateTime? AddedAt { get; set; }

    /// <summary>Fetches tried since the link was last pasted. Reset when it is pasted again.</summary>
    public int Attempts { get; set; }

    /// <summary>
    /// When a pending request may next be tried, after one AO3 did not answer. Null is "now", which is
    /// what a freshly pasted link is.
    /// </summary>
    public DateTime? NextAttemptAt { get; set; }

    /// <summary>
    /// Why the last attempt did not add the work, in words the reader is shown. Kept on a pending row
    /// as well as a failed one, so a request that is being retried can say what it is waiting out.
    /// </summary>
    public string? LastError { get; set; }
}

public enum AddedWorkStatus
{
    /// <summary>Waiting for the work's page to be read.</summary>
    Pending = 0,

    /// <summary>Read, and in the reader's library.</summary>
    Added = 1,

    /// <summary>Given up on. Pasting the link again tries afresh.</summary>
    Failed = 2,

    /// <summary>
    /// Taken out of the reader's library, and kept out: not listed, not openable and not announced,
    /// whatever ships of theirs carry it. Pasting the link again is the only way back.
    /// </summary>
    Removed = 3,
}
