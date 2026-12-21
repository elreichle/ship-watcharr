using Ao3Tracker.Api.Services.Scraping;

namespace Ao3Tracker.Tests;

/// <summary>Telling a pasted AO3 link from a tag name, and reading the tag out of it.</summary>
public class Ao3TagLinkTests
{
    private const string Archive = "https://archiveofourown.org";

    [Theory]
    [InlineData("https://archiveofourown.org/tags/Anya%20Butler*s*Elise%20Zakaria/works")]
    [InlineData("https://archiveofourown.org/tags/Anya%20Butler*s*Elise%20Zakaria")]
    [InlineData("https://archiveofourown.org/tags/Anya%20Butler*s*Elise%20Zakaria/bookmarks")]
    [InlineData("https://archiveofourown.org/tags/Anya%20Butler*s*Elise%20Zakaria/works?page=2#main")]
    [InlineData("https://archiveofourown.org/tags/Anya Butler*s*Elise Zakaria/works")]
    [InlineData("http://www.archiveofourown.org/tags/Anya%20Butler%2As%2AElise%20Zakaria/works/")]
    [InlineData("archiveofourown.org/tags/Anya%20Butler*s*Elise%20Zakaria/works")]
    [InlineData("ao3.org/tags/Anya%20Butler*s*Elise%20Zakaria/works")]
    [InlineData("https://archiveofourown.org/works?commit=Sort+and+Filter&tag_id=Anya+Butler*s*Elise+Zakaria")]
    public void Reads_the_tag_out_of_a_link(string link)
    {
        Assert.True(Ao3TagLink.IsLink(link, Archive));
        Assert.Equal("Anya Butler/Elise Zakaria", Ao3TagLink.TryParseTagName(link, Archive));
    }

    [Fact]
    public void Reads_a_link_to_the_configured_archive()
    {
        Assert.Equal("Kirk/Spock", Ao3TagLink.TryParseTagName("ao3.test/tags/Kirk*s*Spock/works", "https://ao3.test"));
    }

    [Theory]
    [InlineData("https://archiveofourown.org/works/12345")]
    [InlineData("https://archiveofourown.org/works")]
    [InlineData("https://archiveofourown.org/works?tag_id=")]
    [InlineData("https://archiveofourown.org/users/login")]
    [InlineData("https://archiveofourown.org/tags")]
    [InlineData("https://archiveofourown.org/tags/search")]
    [InlineData("https://archiveofourown.org/tags/feed/123")]
    [InlineData("https://example.com/tags/Kirk*s*Spock/works")]
    [InlineData("https://archiveofourown.org.example.com/tags/Kirk*s*Spock/works")]
    [InlineData("https://")]
    public void Refuses_a_link_that_names_no_AO3_tag(string link)
    {
        Assert.True(Ao3TagLink.IsLink(link, Archive));
        Assert.Null(Ao3TagLink.TryParseTagName(link, Archive));
    }

    [Theory]
    [InlineData("Anya Butler/Elise Zakaria")]
    [InlineData("Sam Winchester & Dean Winchester")]
    [InlineData("Karen/Sheldon J. Plankton")]
    [InlineData("Dr. Strange/Tony Stark")]
    [InlineData("tags/works")]
    public void Leaves_a_tag_name_alone(string tagName)
    {
        Assert.False(Ao3TagLink.IsLink(tagName, Archive));
    }
}
