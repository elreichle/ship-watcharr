using System.Security.Claims;
using Ao3Tracker.Api.Data;
using Ao3Tracker.Api.Dtos;
using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.AddedWorks;
using Ao3Tracker.Api.Services.Scraping;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Ao3Tracker.Api.Controllers;

/// <summary>
/// Works the caller added to their favorites by a link, whatever ships they follow. PER-USER: every
/// lookup is scoped by the claim, so one reader's requests are invisible to every other.
/// </summary>
/// <remarks>
/// Adding answers at once and fetches later — see <see cref="AddedWorkRequests"/>. So the list is
/// what a page polls while a link it pasted is on its way in: the requests still pending and the
/// ones that failed. A work that made it is in the library and in the favorites, and listed there.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/added-works")]
public class AddedWorksController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly AddedWorkRequests _requests;
    private readonly Ao3HttpClientOptions _options;

    public AddedWorksController(AppDbContext db, AddedWorkRequests requests, IOptions<Ao3HttpClientOptions> options)
    {
        _db = db;
        _requests = requests;
        _options = options.Value;
    }

    private string CurrentUserId => User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new InvalidOperationException("Authenticated request missing user id claim.");

    /// <summary>The caller's requests that have not made it in: pending ones and failed ones, oldest first.</summary>
    [HttpGet]
    public async Task<ActionResult<List<AddedWorkDto>>> GetAddedWorks(CancellationToken ct)
    {
        var userId = CurrentUserId;

        var rows = await _db.AddedWorks
            .Where(a => a.UserId == userId
                && (a.Status == AddedWorkStatus.Pending || a.Status == AddedWorkStatus.Failed))
            .OrderBy(a => a.RequestedAt)
            .ThenBy(a => a.Id)
            .ToListAsync(ct);

        return Ok(rows.Select(r => ToDto(r, title: null)).ToList());
    }

    /// <summary>
    /// Adds the work a link names. 200 with the work added when it is already in the caller's
    /// library; 202 with a pending request otherwise, which the worker picks up within moments.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<AddedWorkDto>> AddWork(AddWorkRequest request, CancellationToken ct)
    {
        var workId = AddedWorkLink.TryParseWorkId(request.Url, _options.BaseUrl);
        if (workId is null)
        {
            ModelState.AddModelError(
                nameof(request.Url),
                "That isn't an AO3 work link. Paste one like https://archiveofourown.org/works/12345.");
            return ValidationProblem(ModelState);
        }

        var row = await _requests.RequestAsync(CurrentUserId, workId.Value, ct);

        if (row.Status != AddedWorkStatus.Added) return Accepted(ToDto(row, title: null));

        var title = await _db.Works.Where(w => w.Id == row.WorkId).Select(w => w.Title).FirstOrDefaultAsync(ct);
        return Ok(ToDto(row, title));
    }

    /// <summary>
    /// Removes one of the caller's requests — dismissing a failed one, or cancelling a pending one.
    /// Only those: a work already added, or removed, is taken out of or put back in the library
    /// through the works endpoints, and deleting its row here would quietly undo a removal.
    /// </summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> DeleteAddedWork(int id, CancellationToken ct)
    {
        var userId = CurrentUserId;

        var deleted = await _db.AddedWorks
            .Where(a => a.Id == id && a.UserId == userId
                && (a.Status == AddedWorkStatus.Pending || a.Status == AddedWorkStatus.Failed))
            .ExecuteDeleteAsync(ct);

        return deleted == 0 ? NotFound() : NoContent();
    }

    private static AddedWorkDto ToDto(AddedWork row, string? title) => new(
        row.Id,
        row.WorkId,
        row.Status.ToString(),
        title,
        row.RequestedAt,
        row.AddedAt,
        row.LastError,
        row.NextAttemptAt);
}
