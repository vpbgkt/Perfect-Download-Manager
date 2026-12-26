using PDM.App.Services;
using PDM.Core.Models;

namespace PDM.App.Tests;

/// <summary>A link from a phone goes to PDM only when it clearly is a file.</summary>
public sealed class PhoneLinkRulesTests
{
    [Theory]
    [InlineData("setup.exe", "application/octet-stream")]
    [InlineData("paper.pdf", "application/pdf")]
    [InlineData("clip.mp4", null)]
    [InlineData("download", "application/octet-stream")]
    [InlineData("download", "video/mp4; codecs=avc1")]
    [InlineData("photo.webp", "image/webp")]
    public void Files_go_to_PDM(string name, string? type) => Assert.True(PhoneLinkRules.IsClearlyAFile(Info(name, type)));

    [Theory]
    [InlineData("watch", "text/html; charset=utf-8")]
    [InlineData("setup.exe", "text/html")] // a "your download will start" page
    [InlineData("article", "text/plain")]
    [InlineData("item", "application/json")]
    [InlineData("feed", "application/rss+xml")]
    [InlineData("page", "application/xhtml+xml")]
    [InlineData("something", null)]
    public void Pages_and_doubtful_links_go_to_the_browser(string name, string? type) =>
        Assert.False(PhoneLinkRules.IsClearlyAFile(Info(name, type)));

    [Fact]
    public void A_link_that_could_not_be_checked_goes_to_the_browser() => Assert.False(PhoneLinkRules.IsClearlyAFile(null));

    private static RemoteFileInfo Info(string name, string? type) =>
        new() { EffectiveUrl = new Uri("https://example.com/x"), SuggestedFileName = name, ContentType = type };
}
