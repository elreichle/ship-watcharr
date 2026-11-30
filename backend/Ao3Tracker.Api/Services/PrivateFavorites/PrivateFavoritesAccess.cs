using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;

namespace Ao3Tracker.Api.Services.PrivateFavorites;

/// <summary>
/// The one question every endpoint that lists or opens works asks: may this request see the
/// caller's private favorites? A controller extension rather than a constructor dependency, so the
/// answer is always about the request in hand, and so a controller that never asks fails closed by
/// passing false.
/// </summary>
public static class PrivateFavoritesAccess
{
    public static Task<bool> ShowsPrivateFavoritesAsync(this ControllerBase controller, CancellationToken ct)
    {
        var http = controller.HttpContext;
        var userId = controller.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return Task.FromResult(false);

        return http.RequestServices.GetRequiredService<PrivateFavoritesLock>().IsUnlockedAsync(http, userId, ct);
    }
}
