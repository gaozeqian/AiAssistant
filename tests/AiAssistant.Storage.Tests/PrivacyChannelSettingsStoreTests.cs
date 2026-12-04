using AiAssistant.Application.Ports;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

/// <summary>
/// The 「隐私与控制」 channel switches must survive a restart and must never block startup on a bad file.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PrivacyChannelSettingsStoreTests
{
    [Fact]
    public void Store_DefaultsToMeetingOffAndBrowserIngestOn()
    {
        using var directory = new TempArtifactDirectory("privacy-channels");

        var settings = new PrivacyChannelSettingsStore(directory.Path).Load();

        Assert.Equal(PrivacyChannelSettings.Default, settings);
        Assert.False(settings.MeetingTranscriptionEnabled);
        Assert.True(settings.BrowserTabIngestEnabled);
    }

    [Fact]
    public async Task Store_RoundTripsTheSavedSwitches()
    {
        using var directory = new TempArtifactDirectory("privacy-channels");
        var store = new PrivacyChannelSettingsStore(directory.Path);

        await store.SaveAsync(
            new PrivacyChannelSettings(MeetingTranscriptionEnabled: true, BrowserTabIngestEnabled: false),
            CancellationToken.None);

        var reloaded = new PrivacyChannelSettingsStore(directory.Path).Load();
        Assert.Equal(new PrivacyChannelSettings(true, false), reloaded);
        Assert.True(File.Exists(directory.Combine("privacy-channels.json")));
    }

    [Fact]
    public void Store_FallsBackToDefaultsWhenTheFileIsCorrupt()
    {
        using var directory = new TempArtifactDirectory("privacy-channels");
        File.WriteAllText(directory.Combine("privacy-channels.json"), "{ this is not json");

        Assert.Equal(PrivacyChannelSettings.Default, new PrivacyChannelSettingsStore(directory.Path).Load());
    }
}
