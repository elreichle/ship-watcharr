using System.Globalization;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ao3Tracker.Api.Models;

namespace Ao3Tracker.Api.Services.Scraping;

/// <summary>
/// A work's own page, parsed — the two things a listing blurb cannot carry.
/// </summary>
/// <param name="PublishedAt">
/// AO3's "Published:" date, day-granular because that is all the page prints, and UTC like every
/// other timestamp here. Null when it was absent or unreadable, which is a statement about this
/// parse rather than about the work: <see cref="Work.PublishedAt"/> must not be overwritten with
/// nothing on a page whose shape changed.
/// </param>
/// <param name="Tags">
/// Every tag the page carries, of the types <see cref="Ao3TagType"/> has a member for. This is the
/// complete list — the whole reason a work's page is worth a request, since a blurb prints an
/// abbreviated one — and <c>WorkIngestor.IngestDetailAsync</c> reconciles against it on that basis.
/// </param>
/// <param name="IsWorkPage">
/// Whether the document was a work's page at all: AO3's <c>dl.work.meta.group</c> was found. False
/// for anything else that can arrive at a work's address with a 200 — the adult-content
/// interstitial, a login page for a restricted work, a maintenance page, an empty body.
///
/// It is the guard the whole write hangs off, and the reason it is a field rather than an inference
/// from an empty tag list: the page is the authority that may delete a work's tags, and a document
/// that is not the page must never be read as one saying the work has none.
/// </param>
/// <param name="ParseWarnings">
/// Fields that were missing from a page that was otherwise read. Counted rather than thrown, the
/// same rule <see cref="Ao3BlurbParser"/> is written to: AO3's markup moves, and a parser that threw
/// on the first unfamiliar element would turn a cosmetic change into no detail fetches at all.
/// </param>
public sealed record Ao3WorkPage(
    DateTime? PublishedAt,
    IReadOnlyList<Ao3BlurbTag> Tags,
    bool IsWorkPage,
    int ParseWarnings)
{
    public static Ao3WorkPage NotAWorkPage { get; } = new(null, [], IsWorkPage: false, ParseWarnings: 0);
}

/// <summary>
/// A work's own page read as everything a row needs — see <see cref="Ao3WorkPageParser.ParseWork"/>.
/// </summary>
/// <param name="Work">What a listing blurb would have said, read off the page instead.</param>
/// <param name="PublishedAt">The page's publication date, which a blurb does not carry.</param>
/// <param name="ParseWarnings">Fields the page did not carry, counted rather than thrown.</param>
public sealed record Ao3StandaloneWork(Ao3WorkBlurb Work, DateTime? PublishedAt, int ParseWarnings);

/// <summary>
/// Reads a work's own page into an <see cref="Ao3WorkPage"/>.
///
/// A pure function of the markup, like <see cref="Ao3BlurbParser"/> and
/// <see cref="Ao3DownloadLinks"/>, and for the same reason: what AO3 says is decided by captured
/// HTML — <c>ao3-work-page.html</c> — rather than by anything this codebase remembers. No HTTP, no
/// database, no clock.
///
/// It exists because a listing blurb is not a complete description of a work. AO3 prints no
/// publication date in a blurb at all, and prints a truncated tag list; both are on the work's own
/// page, which costs one request per work. See <see cref="Ao3WorkDetailScraper"/> for what spends
/// those requests and <c>WorkIngestor.IngestDetailAsync</c> for what is entitled to be written from
/// them.
/// </summary>
public static class Ao3WorkPageParser
{
    private static readonly HtmlParser Parser = new();

    /// <summary>AO3's machine-ish date on a work page, e.g. "2025-09-06".</summary>
    private const string PublishedDateFormat = "yyyy-MM-dd";

    /// <summary>
    /// The tag types AO3 prints on a work page, by the class it marks each <c>dd</c> with.
    ///
    /// Rating and category are deliberately absent. Both are printed in the identical
    /// <c>dd.{kind}.tags</c> shape, and neither is a tag this application stores:
    /// <see cref="Ao3TagType"/> has no member for either, and both are already columns on
    /// <see cref="Work"/> written from the blurb's required-tags symbols. Reading them here would
    /// mean inventing a type for rows no filter and no page could then use.
    /// </summary>
    private static readonly (string Class, Ao3TagType Type)[] TagSections =
    [
        ("warning", Ao3TagType.Warning),
        ("fandom", Ao3TagType.Fandom),
        ("relationship", Ao3TagType.Relationship),
        ("character", Ao3TagType.Character),
        ("freeform", Ao3TagType.Freeform),
    ];

    public static Ao3WorkPage Parse(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return Ao3WorkPage.NotAWorkPage;

        var document = Parser.ParseDocument(html);

        // Everything below is scoped to this element rather than taken from the document, because a
        // work's page links to plenty of other people's tags — the series it is part of, related
        // works, the sidebar — and a document-wide selector would record those as this work's.
        var meta = document.QuerySelector("dl.work.meta.group");
        if (meta is null) return Ao3WorkPage.NotAWorkPage;

        var warnings = 0;

        var published = ParsePublishedAt(meta);
        if (published is null) warnings++;

        var tags = ParseTags(meta);

        // A work with no tags is not a thing AO3 serves: a fandom is required of every work, and the
        // capture carries thirty-one. So an empty list here is a markup change, and the count is
        // what lets the ingestor decline to reconcile a work's tags against nothing.
        if (tags.Count == 0) warnings++;

        return new Ao3WorkPage(published, tags, IsWorkPage: true, warnings);
    }

    /// <summary>
    /// Reads a work's own page as a complete description of it: everything a listing blurb would
    /// say, plus what only the page carries. Null for anything that is not a work's page.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Parse"/> reads only the two things a blurb lacks, because the work it is
    /// called for already has a row a listing wrote. This is for a work no listing of this
    /// instance's has carried — one a reader added by its link — where the page is the only source
    /// there is, so it has to say everything a row needs.</para>
    /// <para>The same rule as the blurb parser for whatever moved: a field the page did not carry is
    /// a parse warning and a safe default, never a throw. The title is the one field without a
    /// default worth storing, so a page without one is still read, under a placeholder.</para>
    /// </remarks>
    /// <param name="workId">The work the page was fetched for. A work page does not print its own
    /// number anywhere that is only its own — every link on it is to a chapter, a download or
    /// another work — so the caller's is the authority.</param>
    public static Ao3StandaloneWork? ParseWork(string? html, long workId)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var document = Parser.ParseDocument(html);

        var meta = document.QuerySelector("dl.work.meta.group");
        if (meta is null) return null;

        var warnings = 0;

        // The work's own preface, not a chapter's: AO3 marks both "preface group", and a chapter's
        // carries a summary of its own that is not the work's.
        var preface = document.QuerySelector("div.preface.group:not(.chapter)");

        var heading = preface?.QuerySelector("h2.title.heading") ?? document.QuerySelector("h2.title.heading");
        var title = heading?.TextContent.Trim();
        if (string.IsNullOrEmpty(title))
        {
            title = $"Unknown work {workId}";
            warnings++;
        }

        var tags = ParseTags(meta);
        if (tags.Count == 0) warnings++;

        var published = ParsePublishedAt(meta);
        if (published is null) warnings++;

        // "Updated:" on a work still in progress, "Completed:" on a finished one, absent on a work
        // posted in one go — whose only date is its publication.
        var statusDate = ParseDate(meta.QuerySelector("dd.status")?.TextContent);
        var revisedOn = statusDate ?? published;

        var (updatedAt, isApproximate) = ParseUpdatedAt(document, revisedOn);
        if (updatedAt == DateTime.MinValue) warnings++;

        var (chapters, planned) = ParseChapters(meta);
        if (chapters == 0) warnings++;

        var (authors, isAnonymous) = ParseByline(
            preface?.QuerySelector("h3.byline.heading") ?? document.QuerySelector("h3.byline.heading"));
        if (isAnonymous is null) warnings++;

        var rating = Ao3Labels.ParseRating(SectionText(meta, "rating").FirstOrDefault());
        if (rating == Ao3Rating.Unknown) warnings++;

        var language = meta.QuerySelector("dd.language");

        var blurb = new Ao3WorkBlurb(
            WorkId: workId,
            Title: title,
            SummaryHtml: preface?.QuerySelector("div.summary blockquote.userstuff")?.InnerHtml.Trim(),
            Rating: rating,
            Categories: Ao3Labels.ParseCategories(string.Join(", ", SectionText(meta, "category"))),
            Warnings: Ao3Labels.ParseWarnings(string.Join(", ", SectionText(meta, "warning"))),

            // A posted count equal to a planned one is a finished work, which is exactly what AO3's
            // "Completed:" label and its "5/5" both say. "3/?" has no planned count and is in
            // progress, the safer default that the blurb parser chooses too.
            IsComplete: planned is int total && chapters >= total,

            WordCount: StatInt(meta, "words") ?? 0,
            ChapterCount: chapters,
            PlannedChapterCount: planned,
            Hits: StatInt(meta, "hits") ?? 0,
            Kudos: StatInt(meta, "kudos") ?? 0,
            CommentCount: StatInt(meta, "comments") ?? 0,
            Bookmarks: StatInt(meta, "bookmarks") ?? 0,

            // A list of links on the page rather than the count a blurb prints.
            CollectionCount: meta.QuerySelectorAll("dd.collections a").Length,

            LanguageCode: NullIfBlank(language?.GetAttribute("lang")),
            LanguageName: NullIfBlank(language?.TextContent),
            UpdatedAt: updatedAt,
            UpdatedAtIsApproximate: isApproximate,
            RevisedOn: revisedOn,
            IsAnonymous: isAnonymous,
            IsRestricted: heading?.QuerySelector("img[title='Restricted']") is not null,
            Tags: tags,
            Authors: authors,
            Series: ParseSeries(meta));

        return new Ao3StandaloneWork(blurb, published, warnings);
    }

    /// <summary>The text of every tag in one <c>dd.{kind}.tags</c> section, in page order.</summary>
    private static IEnumerable<string> SectionText(IElement meta, string kind) =>
        meta.QuerySelectorAll($"dd.{kind}.tags a.tag")
            .Select(a => a.TextContent.Trim())
            .Where(text => text.Length > 0);

    private static int? StatInt(IElement meta, string kind) =>
        Ao3BlurbParser.ParseInt(meta.QuerySelector($"dl.stats dd.{kind}")?.TextContent);

    private static (int Posted, int? Planned) ParseChapters(IElement meta)
    {
        var text = meta.QuerySelector("dl.stats dd.chapters")?.TextContent.Trim();
        if (string.IsNullOrEmpty(text)) return (0, null);

        var parts = text.Split('/', 2);
        return (Ao3BlurbParser.ParseInt(parts.ElementAtOrDefault(0)) ?? 0,
            Ao3BlurbParser.ParseInt(parts.ElementAtOrDefault(1)));
    }

    /// <summary>
    /// The revision time, exact where the page's download links carry it and day-granular where not.
    /// </summary>
    /// <remarks>
    /// AO3 stamps every download link with <c>?updated_at={unix}</c>, the same clock as the
    /// <c>updated_at</c> comment a listing blurb carries — which is the one <see cref="Work.UpdatedAt"/>
    /// is read from everywhere else, and the one a download is matched against. Taking the visible
    /// date instead would leave a work added by its link looking revised the first time a listing
    /// read it exactly.
    /// </remarks>
    private static (DateTime UpdatedAt, bool IsApproximate) ParseUpdatedAt(IDocument document, DateTime? day)
    {
        foreach (var anchor in document.QuerySelectorAll("a[href*='/downloads/']"))
        {
            var href = anchor.GetAttribute("href");
            var at = href?.IndexOf("updated_at=", StringComparison.OrdinalIgnoreCase) ?? -1;
            if (at < 0) continue;

            var digits = new string([.. href![(at + "updated_at=".Length)..].TakeWhile(char.IsDigit)]);
            if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
                return (DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime, false);
        }

        return day is { } d ? (d, true) : (DateTime.MinValue, true);
    }

    /// <summary>
    /// Creators in byline order, and whether the work is anonymous — null when the byline could not
    /// be read. The same three states as the blurb parser's, for the same reason: an empty author
    /// list is only a claim that nobody is credited when the page says "Anonymous".
    /// </summary>
    private static (IReadOnlyList<Ao3BlurbAuthor> Authors, bool? IsAnonymous) ParseByline(IElement? byline)
    {
        var authors = new List<Ao3BlurbAuthor>();
        if (byline is null) return (authors, null);

        var seen = new HashSet<(string, string)>();
        foreach (var anchor in byline.QuerySelectorAll("a[rel~='author']"))
        {
            var display = anchor.TextContent.Trim();
            var (username, pseud) = Ao3BlurbParser.ParsePseudPath(anchor.GetAttribute("href"), display);
            if (username is null || pseud is null) continue;

            if (seen.Add((username, pseud)))
                authors.Add(new Ao3BlurbAuthor(username, pseud, display.Length > 0 ? display : pseud));
        }

        if (authors.Count > 0) return (authors, false);

        // A work page's byline holds nothing but the creators, so the whole of it is the word.
        return string.Equals(byline.TextContent.Trim(), "Anonymous", StringComparison.OrdinalIgnoreCase)
            ? (authors, true)
            : (authors, null);
    }

    /// <summary>
    /// The series the work is part of, from <c>dd.series</c>: one <c>span.series</c> each, reading
    /// "Part 2 of &lt;a href="/series/123"&gt;Title&lt;/a&gt;".
    /// </summary>
    private static IReadOnlyList<Ao3BlurbSeries> ParseSeries(IElement meta)
    {
        var series = new List<Ao3BlurbSeries>();
        var seen = new HashSet<long>();

        foreach (var position in meta.QuerySelectorAll("dd.series span.position"))
        {
            var anchor = position.QuerySelector("a[href*='/series/']");
            var id = Ao3BlurbParser.TryIdFromPath(anchor?.GetAttribute("href"), "series");
            var title = anchor?.TextContent.Trim();
            if (id is null || string.IsNullOrEmpty(title) || !seen.Add(id.Value)) continue;

            // "Part 2 of" — the number before the link, read from the text alone so the link's own
            // title cannot supply a digit.
            var lead = string.Concat(position.ChildNodes.TakeWhile(n => n != anchor).Select(n => n.TextContent));
            series.Add(new Ao3BlurbSeries(id.Value, title, Ao3BlurbParser.ParseInt(lead)));
        }

        return series;
    }

    private static DateTime? ParseDate(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        return DateTime.TryParseExact(
            trimmed, PublishedDateFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime? ParsePublishedAt(IElement meta)
    {
        var text = meta.QuerySelector("dd.published")?.TextContent.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        return DateTime.TryParseExact(
            text, PublishedDateFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static IReadOnlyList<Ao3BlurbTag> ParseTags(IElement meta)
    {
        var tags = new List<Ao3BlurbTag>();
        var seen = new HashSet<(Ao3TagType, string)>();

        foreach (var (className, type) in TagSections)
        {
            foreach (var anchor in meta.QuerySelectorAll($"dd.{className}.tags a.tag"))
            {
                var name = anchor.TextContent.Trim();
                if (name.Length == 0) continue;

                // (WorkId, TagId) is a primary key, so a tag printed twice would not be a cosmetic
                // problem but a save the database refuses for the whole work.
                if (seen.Add((type, name.ToUpperInvariant()))) tags.Add(new Ao3BlurbTag(type, name));
            }
        }

        return tags;
    }
}

/// <summary>
/// The address of a work's own page on the configured archive.
/// </summary>
/// <remarks>
/// Shared by the two things that fetch one — the detail pass and the download fetcher, which reads
/// the same page for its download links — so that the <c>view_adult</c> parameter is decided once.
/// Without it AO3 answers an explicitly rated work with its content interstitial: a 200 carrying no
/// work meta at all, which is a page neither caller can read and which no status code reports.
/// </remarks>
public static class Ao3WorkPageUrl
{
    public static string For(string baseUrl, long workId) =>
        $"{baseUrl.TrimEnd('/')}/works/{workId.ToString(CultureInfo.InvariantCulture)}?view_adult=true";
}
