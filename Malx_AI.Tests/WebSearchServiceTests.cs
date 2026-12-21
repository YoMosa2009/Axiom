using Xunit;

namespace Malx_AI.Tests;

public sealed class WebSearchServiceTests
{
    [Fact]
    public void QueryBuilding_RemovesFillerAndPreservesTechnicalTerms()
    {
        var service = new WebSearchService();

        string query = service.BuildStrategicSearchQuery("Please search the web for official .NET 10 WPF documentation");

        Assert.Contains("NET", query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WPF", query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("please", query, StringComparison.OrdinalIgnoreCase);
    }

    // NormalizeUrl canonicalizes for dedup: scheme and fragment are dropped, the host is
    // lowercased with "www." removed, trailing slashes are trimmed, and tracking query
    // parameters (utm_*, fbclid, ...) are stripped so the same article shared through
    // different tracking links collapses to one entry.
    [Theory]
    [InlineData(" https://Example.com/path/// ", "example.com/path")]
    [InlineData("https://www.example.com/article?utm_source=x&utm_campaign=y", "example.com/article")]
    [InlineData("http://example.com/article?id=7&fbclid=abc", "example.com/article?id=7")]
    [InlineData("https://example.com/page#section", "example.com/page")]
    [InlineData("not a url", "not a url")]
    [InlineData("", "")]
    public void NormalizeUrl_CanonicalizesForDeduplication(string input, string expected)
    {
        Assert.Equal(expected, WebSearchService.NormalizeUrl(input));
    }

    [Fact]
    public void NormalizeAndDeduplicateUrls_IsCaseInsensitiveAndStable()
    {
        IReadOnlyList<string> result = WebSearchService.NormalizeAndDeduplicateUrls(
            [" https://example.com/a/ ", "HTTPS://EXAMPLE.COM/A", "https://example.com/b", "  "]);

        Assert.Equal(["example.com/a", "example.com/b"], result);
    }

    // Bing wraps result links in a /ck/a tracking redirect whose u= value is "a1" plus the
    // real address in base64url. Unwrapped, the page reader fetches the article itself.
    [Fact]
    public void UnwrapBingRedirect_DecodesTheRealAddress()
    {
        string wrapped = "https://www.bing.com/ck/a?!&&p=abc123&ptn=3&u=a1aHR0cHM6Ly9leGFtcGxlLmNvbS9uZXdzL3N0b3J5P2lkPTc&ntb=1";

        Assert.Equal("https://example.com/news/story?id=7", WebSearchService.UnwrapBingRedirect(wrapped));
    }

    [Theory]
    [InlineData("https://example.com/plain")]
    [InlineData("https://www.bing.com/ck/a?u=a1!!notbase64!!")]
    [InlineData("https://www.bing.com/search?q=test")]
    [InlineData("")]
    public void UnwrapBingRedirect_LeavesOtherLinksAlone(string url)
    {
        Assert.Equal(url, WebSearchService.UnwrapBingRedirect(url));
    }

    [Fact]
    public void QuotedNamesSurviveQueryFocusing()
    {
        var service = new WebSearchService();

        string query = service.BuildFocusedNormalChatQuery(
            "can you look up what \"Harbor Lane Bakery\" in Portland has been doing lately and whether they still sell sourdough");

        Assert.StartsWith("\"Harbor Lane Bakery\"", query);
    }

    [Theory]
    // Found testing cloud mode, 2026-12-20: ".NET" was dropped and the search was for
    // "stable version overview", so it found nothing about .NET.
    [InlineData("What is the latest stable version of .NET right now, and when was it released? Cite your source.", ".NET")]
    [InlineData("Search the web: what is the latest stable version of .NET, and when was it released?", ".NET")]
    [InlineData("what's new in C# 14?", "C#")]
    [InlineData("is C++ 26 finalised yet", "C++")]
    [InlineData("latest release of Node.js", "Node.js")]
    public void FocusedQueryKeepsTechnologyNamesWithSymbols(string prompt, string name)
    {
        string query = new WebSearchService().BuildFocusedNormalChatQuery(prompt);

        Assert.Contains(name, query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnEngineThatHungIsSkippedForAFewMinutesUntilItAnswersAgain()
    {
        var cooldown = new SearchProviderCooldown();
        var at = new DateTime(2026, 12, 20, 22, 20, 0, DateTimeKind.Utc);
        cooldown.RecordTimedOut("SearchDuckDuckGoAsync", at);

        Assert.True(cooldown.IsCoolingDown("SearchDuckDuckGoAsync", at.AddMinutes(1)));
        Assert.False(cooldown.IsCoolingDown("SearchBingRssAsync", at.AddMinutes(1)));
        Assert.False(cooldown.IsCoolingDown("SearchDuckDuckGoAsync", at + SearchProviderCooldown.CoolDownFor));

        cooldown.RecordTimedOut("SearchDuckDuckGoAsync", at);
        cooldown.RecordAnswered("SearchDuckDuckGoAsync");
        Assert.False(cooldown.IsCoolingDown("SearchDuckDuckGoAsync", at.AddMinutes(1)));
    }

    [Fact]
    public void FocusedQueryForAVersionQuestionKeepsWhatItIsAbout()
    {
        string query = new WebSearchService().BuildFocusedNormalChatQuery(
            "What is the latest stable version of .NET right now, and when was it released? Cite your source.");

        Assert.StartsWith(".NET", query);
        Assert.Contains("latest", query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("version", query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("overview", query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KeepQuotedPhrases_ChangesNothingWithoutQuotes()
    {
        Assert.Equal("wpf theme colors", WebSearchService.KeepQuotedPhrases("wpf theme colors please", "wpf theme colors"));
    }

    [Theory]
    [InlineData("https://example.com/story", true)]
    [InlineData("http://news.example.org/a?b=1", true)]
    [InlineData("http://localhost:8080/admin", false)]
    [InlineData("http://127.0.0.1/", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("http://192.168.1.1/", false)]
    [InlineData("http://10.0.0.5/", false)]
    [InlineData("http://[::1]/", false)]
    [InlineData("http://router/", false)]
    [InlineData("file:///C:/Windows/win.ini", false)]
    public void IsPublicWebAddress_RefusesLocalTargets(string url, bool expected)
    {
        Assert.Equal(expected, WebSearchService.IsPublicWebAddress(url));
    }
}
