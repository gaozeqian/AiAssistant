using AiAssistant.Application.Policies;

namespace AiAssistant.Application.Tests;

[Trait("Category", "Unit")]
public sealed class BrowserTabUrlSanitizerTests
{
    [Fact]
    public void Sanitize_DropsQueryFragmentAndCredentials()
    {
        var ok = BrowserTabUrlSanitizer.TrySanitize(
            "https://Docs.Example.com:8443/guide/page?token=abc&email=a@b.com#anchor",
            2048,
            out var result,
            out var reason);

        Assert.True(ok, reason);
        Assert.Equal("https://docs.example.com:8443/guide/page", result.Url);
        Assert.Equal("docs.example.com", result.Host);
        Assert.Equal("/guide/page", result.Path);
    }

    [Fact]
    public void Sanitize_EmptyPathBecomesRoot()
    {
        Assert.True(BrowserTabUrlSanitizer.TrySanitize("https://example.com", 2048, out var result, out _));
        Assert.Equal("https://example.com/", result.Url);
    }

    [Theory]
    [InlineData("file:///C:/secrets.txt", "url-scheme-rejected")]
    [InlineData("chrome://settings", "url-scheme-rejected")]
    [InlineData("about:blank", "url-scheme-rejected")]
    [InlineData("ftp://example.com/a", "url-scheme-unsupported")]
    [InlineData("not a url", "url-invalid")]
    [InlineData("", "url-empty")]
    public void Sanitize_RejectsUnsupportedInput(string raw, string expectedReason)
    {
        Assert.False(BrowserTabUrlSanitizer.TrySanitize(raw, 2048, out _, out var reason));
        Assert.Equal(expectedReason, reason);
    }

    [Fact]
    public void Sanitize_RejectsEmbeddedCredentials()
    {
        Assert.False(BrowserTabUrlSanitizer.TrySanitize(
            "https://user:pass@example.com/a",
            2048,
            out _,
            out var reason));
        Assert.Equal("url-has-credentials", reason);
    }

    [Fact]
    public void Sanitize_RejectsOverlongUrl()
    {
        var raw = $"https://example.com/{new string('a', 100)}";
        Assert.False(BrowserTabUrlSanitizer.TrySanitize(raw, 50, out _, out var reason));
        Assert.Equal("url-too-long", reason);
    }

    [Fact]
    public void DomainAllowlist_EmptyAllowsEverything()
    {
        Assert.True(BrowserTabUrlSanitizer.IsDomainAllowed("anything.example", []));
    }

    [Theory]
    [InlineData("example.com", true)]
    [InlineData("docs.example.com", true)]
    [InlineData("notexample.com", false)]
    [InlineData("example.com.evil.test", false)]
    public void DomainAllowlist_MatchesHostAndSubdomainsOnly(string host, bool expected)
    {
        Assert.Equal(expected, BrowserTabUrlSanitizer.IsDomainAllowed(host, ["example.com"]));
    }
}
