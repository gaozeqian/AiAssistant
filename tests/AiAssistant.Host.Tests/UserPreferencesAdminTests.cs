using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Storage;
using AiAssistant.Testing.Common;
using AiAssistant.Voice;

namespace AiAssistant.Host.Tests;

/// <summary>
/// The UI-saved preference must outrank the environment seed, apply live where the runtime can see
/// it, and be readable again after a restart.
/// </summary>
[Trait("Category", "Unit")]
public sealed class UserPreferencesAdminTests
{
    [Fact]
    public void Current_ResolvesSavedChoiceOverTheEnvironmentSeed()
    {
        using var directory = new TempArtifactDirectory("preferences-admin");
        var admin = CreateAdmin(
            directory,
            new UserPreferencesData(Theme: "dark", McpPort: 47832),
            out _,
            out _);

        Assert.Equal("dark", admin.Current.Theme);
        Assert.Equal(47832, admin.Current.McpPort);
        Assert.Equal("sherpa", admin.Current.AsrEngine);
        Assert.Equal(90, admin.Current.CaptureIdleSeconds);
        Assert.Empty(admin.Current.CaptureDirectories);
    }

    [Fact]
    public async Task SetThemeAsync_PersistsExplicitSystemChoice()
    {
        using var directory = new TempArtifactDirectory("preferences-theme-system");
        var admin = CreateAdmin(directory, new UserPreferencesData(), out _, out _);

        await admin.SetThemeAsync("system", CancellationToken.None);

        Assert.Equal("system", admin.Current.Theme);
        var reloaded = CreateAdmin(
            directory,
            new UserPreferencesStore(directory.Path).Load(),
            out _,
            out _);
        Assert.Equal("system", reloaded.Current.Theme);
    }

    [Fact]
    public async Task ConcurrentSetters_DoNotLoseEachOthersChoices()
    {
        using var directory = new TempArtifactDirectory("preferences-admin");
        var admin = CreateAdmin(directory, new UserPreferencesData(), out _, out _);

        var saves = Enumerable.Range(0, 20)
            .Select(index => index % 2 == 0
                ? admin.SetThemeAsync("dark", CancellationToken.None)
                : admin.SetMcpPortAsync(47832, CancellationToken.None))
            .ToArray();
        await Task.WhenAll(saves);

        Assert.Equal("dark", admin.Current.Theme);
        Assert.Equal(47832, admin.Current.McpPort);
        var reloaded = CreateAdmin(
            directory,
            new UserPreferencesStore(directory.Path).Load(),
            out _,
            out _);
        Assert.Equal("dark", reloaded.Current.Theme);
        Assert.Equal(47832, reloaded.Current.McpPort);
    }

    [Fact]
    public async Task Setters_ApplyLiveOptionsAndPersistEveryChoice()
    {
        using var directory = new TempArtifactDirectory("preferences-admin");
        var admin = CreateAdmin(
            directory,
            new UserPreferencesData(),
            out var voice,
            out var cadence);

        await admin.SetCaptureAsync([directory.Path], 120, 240, CancellationToken.None);
        Assert.Equal(120, admin.Current.CaptureIdleSeconds);
        Assert.Equal(240, admin.Current.CaptureMaxFrameSeconds);
        Assert.Equal(TimeSpan.FromSeconds(120), cadence.IdleSuppressionThreshold);
        Assert.Equal(TimeSpan.FromSeconds(240), cadence.MaxCaptureInterval);
        Assert.Single(admin.Current.CaptureDirectories);

        await admin.SetVoiceSwitchesAsync(false, true, CancellationToken.None);
        Assert.False(voice.EnableWakeChime);
        Assert.True(voice.RecordCommandAudio);

        await admin.SetAsrEngineAsync("whisper", null, CancellationToken.None);
        Assert.Equal("whisper", admin.Current.AsrEngine);

        await admin.SetCaptureBlacklistAsync(
            ["  AcmeCRM ", "acmecrm", "", "Secret Notes"],
            CancellationToken.None);
        Assert.Equal(["AcmeCRM", "Secret Notes"], admin.Current.CaptureBlacklist);

        await admin.SetMcpPortAsync(47900, CancellationToken.None);
        Assert.Equal(47900, admin.Current.McpPort);

        await admin.SetVoiceEnabledAsync(true, CancellationToken.None);
        Assert.True(admin.Current.VoiceEnabled);

        await admin.SetOnboardingStateAsync(OnboardingState.Skipped, CancellationToken.None);
        Assert.Equal(OnboardingState.Skipped, admin.Current.OnboardingState);

        await admin.MarkOnboardingStartedAsync(CancellationToken.None);
        await admin.MarkOnboardingCompletedAsync(CancellationToken.None);
        Assert.NotNull(admin.Current.OnboardingStartedAtUtc);
        Assert.NotNull(admin.Current.OnboardingCompletedAtUtc);

        var consentHistory = new[]
        {
            new PublicCloudConsentAuditEntry(
                new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero),
                true,
                "测试授权")
        };
        await admin.SetPublicCloudConsentHistoryAsync(consentHistory, CancellationToken.None);
        Assert.Equal(consentHistory, admin.Current.PublicCloudConsentHistory);

        await admin.SetReportPresentationAsync(
            ReportTemplateKind.Weekly,
            includeSummary: true,
            includeTimeline: false,
            includeStats: true,
            includeStandup: false,
            CancellationToken.None);
        Assert.Equal(ReportTemplateKind.Weekly, admin.Current.ReportTemplate);
        Assert.False(admin.Current.ReportIncludeTimeline);
        Assert.False(admin.Current.ReportIncludeStandup);

        await admin.SetReportAudienceAsync(ReportAudience.ClientProgress, CancellationToken.None);
        Assert.Equal(ReportAudience.ClientProgress, admin.Current.ReportAudience);

        Assert.True(admin.Current.SensitiveScreenshotMasking);
        await admin.SetSensitiveScreenshotMaskingAsync(false, CancellationToken.None);
        Assert.False(admin.Current.SensitiveScreenshotMasking);

        await admin.SetCalendarSettingsAsync(
            CalendarSourceKind.CalDav,
            null,
            "https://cal.example.test/calendars/alice/",
            "alice",
            CancellationToken.None);
        Assert.Equal(CalendarSourceKind.CalDav, admin.Current.CalendarSource);
        Assert.Equal("https://cal.example.test/calendars/alice/", admin.Current.CalendarCalDavUrl);
        Assert.Equal("alice", admin.Current.CalendarCalDavUserName);

        var catalog = new AppCategoryCatalog(admin);
        Assert.Equal(ActivityCategory.Development, catalog.Resolve("Rider"));
        await admin.SetAppCategoryOverridesAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Rider"] = "文档",
                ["Internal Wiki"] = "Documentation"
            },
            CancellationToken.None);
        Assert.Equal("Documentation", admin.Current.AppCategoryOverrides?["Rider"]);
        Assert.Equal(ActivityCategory.Documentation, catalog.Resolve("rider"));

        // A fresh admin reads the same choices back from preferences.json.
        var reloaded = CreateAdmin(directory, new UserPreferencesStore(directory.Path).Load(), out _, out _);
        Assert.Equal(120, reloaded.Current.CaptureIdleSeconds);
        Assert.Equal(240, reloaded.Current.CaptureMaxFrameSeconds);
        Assert.Equal("whisper", reloaded.Current.AsrEngine);
        Assert.False(reloaded.Current.WakeChimeEnabled);
        Assert.True(reloaded.Current.RecordCommandAudio);
        Assert.Equal(47900, reloaded.Current.McpPort);
        Assert.True(reloaded.Current.VoiceEnabled);
        Assert.Equal(["AcmeCRM", "Secret Notes"], reloaded.Current.CaptureBlacklist);
        Assert.Equal(OnboardingState.Skipped, reloaded.Current.OnboardingState);
        Assert.Equal(consentHistory, reloaded.Current.PublicCloudConsentHistory);
        Assert.Equal(ReportTemplateKind.Weekly, reloaded.Current.ReportTemplate);
        Assert.True(reloaded.Current.ReportIncludeSummary);
        Assert.False(reloaded.Current.ReportIncludeTimeline);
        Assert.True(reloaded.Current.ReportIncludeStats);
        Assert.False(reloaded.Current.ReportIncludeStandup);
        Assert.Equal(ReportAudience.ClientProgress, reloaded.Current.ReportAudience);
        Assert.False(reloaded.Current.SensitiveScreenshotMasking);
        Assert.Equal(CalendarSourceKind.CalDav, reloaded.Current.CalendarSource);
        Assert.Equal("https://cal.example.test/calendars/alice/", reloaded.Current.CalendarCalDavUrl);
        Assert.Equal("alice", reloaded.Current.CalendarCalDavUserName);
        Assert.Equal("Documentation", reloaded.Current.AppCategoryOverrides?["Rider"]);
        Assert.Equal(
            ActivityCategory.Documentation,
            new AppCategoryCatalog(reloaded).Resolve("RIDER"));
    }

    [Fact]
    public void Current_UpgradesExistingTrayNoticeChoiceToCompletedOnboarding()
    {
        using var directory = new TempArtifactDirectory("preferences-admin");
        var admin = CreateAdmin(
            directory,
            new UserPreferencesData(TrayNoticeSeen: true),
            out _,
            out _);

        Assert.Equal(OnboardingState.Done, admin.Current.OnboardingState);
    }

    [Fact]
    public async Task SetCapture_RejectsMissingDirectoriesAndOutOfRangePorts()
    {
        using var directory = new TempArtifactDirectory("preferences-admin");
        var admin = CreateAdmin(directory, new UserPreferencesData(), out _, out _);

        await Assert.ThrowsAsync<ArgumentException>(() => admin.SetCaptureAsync(
            [Path.Combine(directory.Path, "missing")],
            90,
            90,
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.SetMcpPortAsync(0, CancellationToken.None));
    }

    private static UserPreferencesAdmin CreateAdmin(
        TempArtifactDirectory directory,
        UserPreferencesData data,
        out VoiceSessionOptions voice,
        out ScreenCaptureCadenceOptions cadence)
    {
        voice = new VoiceSessionOptions { EnableWakeChime = true, RecordCommandAudio = false };
        cadence = new ScreenCaptureCadenceOptions
        {
            MaxCaptureInterval = TimeSpan.FromSeconds(90),
            IdleSuppressionThreshold = TimeSpan.FromSeconds(90)
        };
        return new UserPreferencesAdmin(
            new UserPreferencesStore(directory.Path),
            data,
            new UserPreferenceDefaults(
                Theme: "light",
                CaptureDirectories: [],
                CaptureIdleSeconds: 90,
                CaptureMaxFrameSeconds: 90,
                WakeChimeEnabled: true,
                RecordCommandAudio: false,
                AsrEngine: "sherpa",
                WhisperModelPath: null,
                McpPort: 47831),
            voice,
            cadence);
    }
}
