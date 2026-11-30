namespace Ao3Tracker.Api.Dtos;

/// <summary>
/// Where this browser stands with the reader's private favorites.
/// </summary>
/// <param name="HasPin">Whether a PIN is set. No favorite can be private before one is.</param>
/// <param name="Unlocked">Whether this browser can see private favorites right now.</param>
/// <param name="UnlockedUntil">When this browser's unlock runs out, or null while locked.</param>
/// <param name="LockedOutUntil">When PIN checks resume after too many wrong ones, or null.</param>
/// <param name="PrivateCount">How many private favorites there are. Sent only while unlocked, so a
/// locked screen cannot even say whether there are any.</param>
public record PrivateFavoritesStatusDto(
    bool HasPin,
    bool Unlocked,
    DateTimeOffset? UnlockedUntil,
    DateTime? LockedOutUntil,
    int? PrivateCount);

/// <summary>Sets or replaces the PIN. The account password is asked for so a borrowed, signed-in
/// browser cannot change it.</summary>
public record SetPrivatePinRequest(string CurrentPassword, string Pin);

public record UnlockPrivateFavoritesRequest(string Pin);
