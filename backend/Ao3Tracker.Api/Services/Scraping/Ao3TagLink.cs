using Microsoft.AspNetCore.WebUtilities;

namespace Ao3Tracker.Api.Services.Scraping;

/// <summary>
/// Reads a tag's name out of an AO3 link a reader pasted where a tag was asked for.
/// </summary>
/// <remarks>
/// Separate from <see cref="Ao3TagUrl.TryGetTagSegment"/>, which judges AO3's own redirects and
/// must stay strict: there, anything but a works index means the check learned nothing. A reader
/// copies from wherever they were, and several of AO3's pages name one tag.
/// </remarks>
public static class Ao3TagLink
{
    /// <summary>
    /// Whether the input is a link rather than a tag name. Tags contain slashes and dots, so only
    /// a web scheme, or one of the archive's own hosts before the first slash, counts.
    /// </summary>
    public static bool IsLink(string input, string archiveUrl)
    {
        if (HasWebScheme(input)) return true;

        var slash = input.IndexOf('/');
        return slash > 0 && Ao3Hosts.IsArchive(input[..slash], archiveUrl);
    }

    /// <summary>The tag the link names, or null if it is not a link to one of AO3's tags.</summary>
    public static string? TryParseTagName(string input, string archiveUrl)
    {
        var text = HasWebScheme(input) ? input : "https://" + input;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !Ao3Origin.IsWeb(uri)) return null;
        if (!Ao3Hosts.IsArchive(uri.Host, archiveUrl)) return null;

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        string? segment = null;
        if (parts is [var tags, var named, ..] && Is(tags, "tags"))
        {
            // /tags/search and /tags/feed/{id} are AO3's own pages, not tags by those names.
            if (parts.Length == 2 && Is(named, "search")) return null;
            if (Is(named, "feed")) return null;
            segment = named;
        }
        else if (parts is [var works] && Is(works, "works"))
        {
            // Where AO3 lands a reader who sorted or filtered a tag's listing: the tag moves into
            // the query. Decoded there already, so it is re-encoded for the one decoder below.
            var tagId = QueryHelpers.ParseQuery(uri.Query)
                .FirstOrDefault(p => p.Key == "tag_id").Value.ToString();
            segment = Uri.EscapeDataString(tagId);
        }

        if (segment is null) return null;

        var name = Ao3TagUrl.FromUrlSegment(segment).Trim();
        return name.Length == 0 ? null : name;
    }

    private static bool HasWebScheme(string input) =>
        input.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || input.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static bool Is(string part, string name) => part.Equals(name, StringComparison.OrdinalIgnoreCase);
}
