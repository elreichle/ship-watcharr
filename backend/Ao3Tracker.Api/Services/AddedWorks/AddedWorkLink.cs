using System.Globalization;
using Ao3Tracker.Api.Services.Scraping;

namespace Ao3Tracker.Api.Services.AddedWorks;

/// <summary>
/// Reads AO3's number for a work out of whatever a reader pasted.
/// </summary>
/// <remarks>
/// Lenient about the shape, strict about the site. A reader copies from wherever they were
/// reading — a chapter, a collection's copy of the work, the address bar without its scheme, a
/// share link with a fragment — and all of them name the work the same way, by the number after
/// <c>/works/</c>. What they may not do is name another site: the number is then somebody else's,
/// and fetching AO3's work of the same number would add a stranger's work to their favorites.
/// </remarks>
public static class AddedWorkLink
{
    /// <summary>The archive's own names for itself, beside whatever this deployment is configured for.</summary>
    private static readonly string[] Ao3Hosts =
        ["archiveofourown.org", "ao3.org", "archiveofourown.com", "archiveofourown.net"];

    /// <param name="archiveUrl">The configured archive (<see cref="Ao3HttpClientOptions.BaseUrl"/>),
    /// whose host is accepted as well — a deployment pointed at a mirror reads that mirror's links.</param>
    public static long? TryParseWorkId(string? input, string archiveUrl)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        // A bare number is the work's number: there is no other site for it to belong to.
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bare))
            return bare > 0 ? bare : null;

        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !Ao3Origin.IsWeb(uri)) return null;
        if (!IsArchiveHost(uri.Host, archiveUrl)) return null;

        var id = Ao3BlurbParser.TryIdFromPath(uri.AbsolutePath, "works");
        return id > 0 ? id : null;
    }

    private static bool IsArchiveHost(string host, string archiveUrl)
    {
        var bare = StripWww(host);

        if (Ao3Hosts.Contains(bare, StringComparer.OrdinalIgnoreCase)) return true;

        return Uri.TryCreate(archiveUrl, UriKind.Absolute, out var archive)
            && string.Equals(bare, StripWww(archive.Host), StringComparison.OrdinalIgnoreCase);
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
