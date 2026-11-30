using Ao3Tracker.Api.Models;
using Ao3Tracker.Api.Services.Scraping;

namespace Ao3Tracker.Tests;

/// <summary>
/// A work's own page read as a complete description of the work — what a work added by its link
/// is written from, since no listing of this instance's has carried it.
///
/// Every expectation is read off <c>ao3-work-page.html</c>, as <see cref="Ao3WorkPageParserTests"/>'s
/// are, for the reason that class gives.
/// </summary>
public class Ao3StandaloneWorkParserTests
{
    private const long CapturedWorkId = 70441196;

    private static Ao3StandaloneWork Captured() =>
        Ao3WorkPageParser.ParseWork(Fixtures.Load(Fixtures.WorkPage), CapturedWorkId)!;

    [Fact]
    public void Reads_the_captured_page_without_a_warning()
    {
        Assert.Equal(0, Captured().ParseWarnings);
    }

    [Fact]
    public void Reads_the_title_byline_and_summary()
    {
        var work = Captured().Work;

        Assert.Equal(CapturedWorkId, work.WorkId);
        Assert.Equal("we chose to wait! marriage only after sex", work.Title);

        var author = Assert.Single(work.Authors);
        Assert.Equal(new Ao3BlurbAuthor("charminhearts", "charminhearts", "charminhearts"), author);
        Assert.False(work.IsAnonymous);

        // The work's summary, not the first chapter's, which the page also prints under a "Summary:"
        // heading of its own.
        Assert.Contains("Did you notice she's showing pregnancy symptoms?", work.SummaryHtml);
    }

    [Fact]
    public void Reads_the_rating_categories_and_warnings()
    {
        var work = Captured().Work;

        Assert.Equal(Ao3Rating.Explicit, work.Rating);
        Assert.Equal(Ao3Category.FF | Ao3Category.Multi, work.Categories);
        Assert.Equal(Ao3Warning.NoArchiveWarningsApply, work.Warnings);
    }

    [Fact]
    public void Reads_the_stats()
    {
        var work = Captured().Work;

        Assert.Equal(46_090, work.WordCount);
        Assert.Equal(5, work.ChapterCount);
        Assert.Equal(5, work.PlannedChapterCount);
        Assert.True(work.IsComplete);
        Assert.Equal(235, work.CommentCount);
        Assert.Equal(2_757, work.Kudos);
        Assert.Equal(492, work.Bookmarks);
        Assert.Equal(59_676, work.Hits);
        Assert.Equal(1, work.CollectionCount);
        Assert.Equal("en", work.LanguageCode);
        Assert.Equal("English", work.LanguageName);
    }

    [Fact]
    public void Reads_the_dates()
    {
        var page = Captured();

        Assert.Equal(new DateTime(2025, 9, 6, 0, 0, 0, DateTimeKind.Utc), page.PublishedAt);

        // "Completed: 2025-11-01" — the day AO3's listing would sort it by.
        Assert.Equal(new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc), page.Work.RevisedOn);

        // Exact, from the download links' updated_at — the clock a blurb's comment and a download's
        // version are both on.
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1767140797).UtcDateTime, page.Work.UpdatedAt);
        Assert.False(page.Work.UpdatedAtIsApproximate);
    }

    [Fact]
    public void Reads_the_series_and_the_whole_tag_list()
    {
        var work = Captured().Work;

        var series = Assert.Single(work.Series);
        Assert.Equal(5366891, series.Id);
        Assert.Equal(1, series.Part);
        Assert.Equal("I see a dream inside my eyes (you are the dream inside my eyes)", series.Title);

        // The same complete list Parse reads: 1 + 1 + 1 + 6 + 22.
        Assert.Equal(31, work.Tags.Count);
        Assert.Contains(work.Tags, t => t.Type == Ao3TagType.Relationship && t.Name == "Mira/Rumi/Zoey (KPop Demon Hunters)");
    }

    [Fact]
    public void Says_an_unrestricted_work_is_unrestricted()
    {
        Assert.False(Captured().Work.IsRestricted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<html><body><p>This work could have adult content.</p></body></html>")]
    public void Reads_nothing_from_a_page_that_is_not_a_work_page(string? html)
    {
        Assert.Null(Ao3WorkPageParser.ParseWork(html, CapturedWorkId));
    }

    [Fact]
    public void Reads_nothing_from_the_login_page_a_restricted_work_sends_a_logged_out_request_to()
    {
        Assert.Null(Ao3WorkPageParser.ParseWork(Fixtures.Load(Fixtures.LoginPage), CapturedWorkId));
    }

    [Fact]
    public void Reads_a_work_in_progress_with_no_planned_chapter_count_as_in_progress()
    {
        var html = Fixtures.Load(Fixtures.WorkPage)
            .Replace("<dd class=\"chapters\">5/5</dd>", "<dd class=\"chapters\">3/?</dd>", StringComparison.Ordinal);

        var work = Ao3WorkPageParser.ParseWork(html, CapturedWorkId)!.Work;

        Assert.Equal(3, work.ChapterCount);
        Assert.Null(work.PlannedChapterCount);
        Assert.False(work.IsComplete);
    }
}
