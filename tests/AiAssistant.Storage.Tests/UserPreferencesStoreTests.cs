using AiAssistant.Application.Ports;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

/// <summary>
/// Desktop preference choices must survive a restart, must distinguish "not chosen" from an empty
/// file whitelist, and must never block startup on a corrupt file.
/// </summary>
[Trait("Category", "Unit")]
public sealed class UserPreferencesStoreTests
{
    [Fact]
    public void Store_StartsWithNoChoices()
    {
        using var directory = new TempArtifactDirectory("user-preferences");

        var data = new UserPreferencesStore(directory.Path).Load();

        Assert.Null(data.Theme);
        Assert.Null(data.CaptureDirectories);
        Assert.Null(data.CaptureIdleSeconds);
        Assert.Null(data.McpPort);
        Assert.False(File.Exists(directory.Combine("preferences.json")));
    }

    [Fact]
    public async Task Store_RoundTripsEveryChoiceIncludingAnEmptyWhitelist()
    {
        using var directory = new TempArtifactDirectory("user-preferences");
        var store = new UserPreferencesStore(directory.Path);
        var saved = new UserPreferencesData(
            Theme: "dark",
            WakeChimeEnabled: false,
            RecordCommandAudio: true,
            AsrEngine: "whisper",
            WhisperModelPath: @"C:\models\ggml-small.bin",
            CaptureDirectories: [],
            CaptureIdleSeconds: 120,
            CaptureMaxFrameSeconds: 240,
            McpPort: 47832,
            VoiceEnabled: true,
            CaptureBlacklist: ["AcmeCRM", "Secret Notes"],
            OnboardingState: OnboardingState.Privacy);

        await store.SaveAsync(saved, CancellationToken.None);
        var reloaded = new UserPreferencesStore(directory.Path).Load();

        Assert.Equal("dark", reloaded.Theme);
        Assert.False(reloaded.WakeChimeEnabled);
        Assert.True(reloaded.RecordCommandAudio);
        Assert.Equal("whisper", reloaded.AsrEngine);
        Assert.Equal(@"C:\models\ggml-small.bin", reloaded.WhisperModelPath);
        Assert.NotNull(reloaded.CaptureDirectories);
        Assert.Empty(reloaded.CaptureDirectories!);
        Assert.Equal(120, reloaded.CaptureIdleSeconds);
        Assert.Equal(240, reloaded.CaptureMaxFrameSeconds);
        Assert.Equal(47832, reloaded.McpPort);
        Assert.True(reloaded.VoiceEnabled);
        Assert.Equal(["AcmeCRM", "Secret Notes"], reloaded.CaptureBlacklist);
        Assert.Equal(OnboardingState.Privacy, reloaded.OnboardingState);
        Assert.Contains("Privacy", File.ReadAllText(directory.Combine("preferences.json")), StringComparison.Ordinal);
        Assert.True(File.Exists(directory.Combine("preferences.json")));
    }

    [Fact]
    public void Store_FallsBackToNoChoicesWhenTheFileIsCorrupt()
    {
        using var directory = new TempArtifactDirectory("user-preferences");
        File.WriteAllText(directory.Combine("preferences.json"), "{ this is not json");

        var data = new UserPreferencesStore(directory.Path).Load();

        Assert.Null(data.Theme);
        Assert.Null(data.CaptureDirectories);
    }
}
