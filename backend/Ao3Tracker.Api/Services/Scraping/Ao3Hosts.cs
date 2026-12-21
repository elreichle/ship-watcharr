namespace Ao3Tracker.Api.Services.Scraping;

/// <summary>
/// Whether a link a reader pasted points at AO3, under any of the archive's names.
/// </summary>
/// <remarks>
/// For reading pasted links only. Where a request may be <em>sent</em> is
/// <see cref="Ao3Origin"/>'s question, and that rule is deliberately stricter.
/// </remarks>
public static class Ao3Hosts
{
    /// <summary>The archive's own names for itself, beside whatever this deployment is configured for.</summary>
    private static readonly string[] Names =
        ["archiveofourown.org", "ao3.org", "archiveofourown.com", "archiveofourown.net"];

    /// <param name="archiveUrl">The configured archive (<see cref="Ao3HttpClientOptions.BaseUrl"/>),
    /// whose host is accepted as well — a deployment pointed at a mirror reads that mirror's links.</param>
    public static bool IsArchive(string host, string archiveUrl)
    {
        var bare = StripWww(host);

        if (Names.Contains(bare, StringComparer.OrdinalIgnoreCase)) return true;

        return Uri.TryCreate(archiveUrl, UriKind.Absolute, out var archive)
            && string.Equals(bare, StripWww(archive.Host), StringComparison.OrdinalIgnoreCase);
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
