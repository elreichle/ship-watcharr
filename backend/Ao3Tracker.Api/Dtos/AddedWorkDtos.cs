namespace Ao3Tracker.Api.Dtos;

/// <summary>
/// One work a reader added by its link, and how far that has got. PER-USER.
/// </summary>
/// <param name="Status">Pending | Added | Failed.</param>
/// <param name="Title">The work's title once it is in, null while it is not — a pending request
/// knows only the number in the link.</param>
/// <param name="LastError">Why the last attempt did not add it. Present on a pending request being
/// retried as well as a failed one.</param>
/// <param name="NextAttemptAt">When a pending request being retried is next tried. Null for one due now.</param>
public record AddedWorkDto(
    int Id,
    long WorkId,
    string Status,
    string? Title,
    DateTime RequestedAt,
    DateTime? AddedAt,
    string? LastError,
    DateTime? NextAttemptAt);

/// <summary>A work's AO3 link, as pasted. A bare work number is accepted too.</summary>
public record AddWorkRequest(string? Url);
