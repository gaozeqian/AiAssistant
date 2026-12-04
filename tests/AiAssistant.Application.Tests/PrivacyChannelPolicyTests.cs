using AiAssistant.Application.Policies;

namespace AiAssistant.Application.Tests;

/// <summary>
/// Precedence for the two opt-in evidence channels: an explicit environment variable pins the channel,
/// otherwise the saved 「隐私与控制」 choice applies, otherwise the documented default.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PrivacyChannelPolicyTests
{
    [Fact]
    public void Resolve_LetsTheEnvironmentWinThenTheSavedChoiceThenTheDefault()
    {
        Assert.True(PrivacyChannelPolicy.Resolve(environmentValue: true, persistedValue: false, defaultValue: false));
        Assert.False(PrivacyChannelPolicy.Resolve(environmentValue: false, persistedValue: true, defaultValue: true));
        Assert.True(PrivacyChannelPolicy.Resolve(environmentValue: null, persistedValue: true, defaultValue: false));
        Assert.False(PrivacyChannelPolicy.Resolve(environmentValue: null, persistedValue: false, defaultValue: true));
        Assert.False(PrivacyChannelPolicy.Resolve(environmentValue: null, persistedValue: null, defaultValue: false));
        Assert.True(PrivacyChannelPolicy.Resolve(environmentValue: null, persistedValue: null, defaultValue: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseMeetingTranscription_TreatsUnsetOrBlankAsNotPinned(string? raw) =>
        Assert.Null(PrivacyChannelPolicy.ParseMeetingTranscription(raw));

    [Theory]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("1", false)]
    [InlineData("false", false)]
    public void ParseMeetingTranscription_OnlyTheLiteralTrueOptsIn(string raw, bool expected) =>
        Assert.Equal(expected, PrivacyChannelPolicy.ParseMeetingTranscription(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void ParseBrowserTabIngest_TreatsUnsetOrBlankAsNotPinned(string? raw) =>
        Assert.Null(PrivacyChannelPolicy.ParseBrowserTabIngest(raw));

    [Theory]
    [InlineData("false", false)]
    [InlineData(" FALSE ", false)]
    [InlineData("true", true)]
    [InlineData("0", true)]
    public void ParseBrowserTabIngest_OnlyTheLiteralFalseDisables(string raw, bool expected) =>
        Assert.Equal(expected, PrivacyChannelPolicy.ParseBrowserTabIngest(raw));
}
