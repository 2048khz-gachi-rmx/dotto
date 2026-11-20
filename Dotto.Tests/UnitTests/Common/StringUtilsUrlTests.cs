using Dotto.Common;
using Shouldly;

namespace Dotto.Tests.UnitTests.Common;

public class StringUtilsUrlTests : TestFixtureBase
{
    [TestCase("www.reddit.com/r/Caldruki/comments/1xv8cpp/ah_hell_nah/", "https://www.reddit.com/r/Caldruki/comments/1xv8cpp/ah_hell_nah/")]
    [TestCase("reddit.com/r/Caldruki", "https://reddit.com/r/Caldruki")]
    [TestCase("https://www.reddit.com/r/Caldruki", "https://www.reddit.com/r/Caldruki")]
    [TestCase("http://example.com/watch?v=1", "http://example.com/watch?v=1")]
    public void TryParseUrl_ShouldAcceptLinksWithoutScheme(string input, string expected)
    {
        input.TryParseUrl(out var uri).ShouldBeTrue();
        uri.ShouldNotBeNull().ToString().ShouldBe(expected);
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("hello")]
    [TestCase("hello world")]
    [TestCase("ytsearch:cats")]
    [TestCase("Mr. Smith")]
    public void TryParseUrl_ShouldRejectPlainText(string input)
    {
        input.TryParseUrl(out var uri).ShouldBeFalse();
        uri.ShouldBeNull();
    }

    [Test]
    public void MatchUrls_ShouldExtractSchemelessLinks()
    {
        var urls = StringUtils.MatchUrls("check this out www.reddit.com/r/Caldruki/comments/1xv8cpp/ah_hell_nah/ it's great");

        urls.ShouldBe(["https://www.reddit.com/r/Caldruki/comments/1xv8cpp/ah_hell_nah/"]);
    }

    [Test]
    public void MatchUrls_ShouldStripTrailingPunctuation()
    {
        var urls = StringUtils.MatchUrls("look: https://example.com/video.mp4, then read www.reddit.com/r/x.");

        urls.ShouldBe(["https://example.com/video.mp4", "https://www.reddit.com/r/x"]);
    }

    [Test]
    public void NormalizeUrls_ShouldOnlyPrefixLinksWithoutScheme()
    {
        var normalized = StringUtils.NormalizeUrls("www.reddit.com/r/x and https://example.com/a https://example.com/a");

        normalized.ShouldBe("https://www.reddit.com/r/x and https://example.com/a https://example.com/a");
    }
}
