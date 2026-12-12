using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Effective desktop-editable preferences. Values already resolve the documented precedence:
/// a choice saved through the UI wins, an environment variable seeds the first launch, and the
/// built-in default applies when neither is present. <see cref="Theme"/> stays null when the user
/// has not chosen one and no environment variable pins it; the shell then follows the OS.
/// </summary>
public sealed record UserPreferencesSnapshot(
    string? Theme,
    IReadOnlyList<string> CaptureDirectories,
    IReadOnlyList<string> CaptureBlacklist,
    int CaptureIdleSeconds,
    int CaptureMaxFrameSeconds,
    bool WakeChimeEnabled,
    bool RecordCommandAudio,
    string AsrEngine,
    string? WhisperModelPath,
    int McpPort,
    bool VoiceEnabled = false,
    bool TrayNoticeSeen = false,
    OnboardingState OnboardingState = OnboardingState.NotStarted,
    IReadOnlyList<PublicCloudConsentAuditEntry>? PublicCloudConsentHistory = null,
    ReportTemplateKind ReportTemplate = ReportTemplateKind.Daily,
    bool ReportIncludeSummary = true,
    bool ReportIncludeTimeline = true,
    bool ReportIncludeStats = true,
    bool ReportIncludeStandup = true,
    IReadOnlyDictionary<string, string>? AppCategoryOverrides = null,
    ReportAudience ReportAudience = ReportAudience.PersonalReview,
    DateTimeOffset? OnboardingStartedAtUtc = null,
    DateTimeOffset? OnboardingCompletedAtUtc = null,
    bool SensitiveScreenshotMasking = true,
    CalendarSourceKind? CalendarSource = null,
    string? CalendarIcsPath = null,
    string? CalendarCalDavUrl = null,
    string? CalendarCalDavUserName = null);

/// <summary>
/// Only the values a user explicitly saved through the desktop UI. A null member means "not chosen
/// in the UI", so the environment variable or the built-in default still decides. An empty
/// <see cref="CaptureDirectories"/> list is a real choice (file activity deliberately off).
/// </summary>
public sealed record UserPreferencesData(
    string? Theme = null,
    bool? WakeChimeEnabled = null,
    bool? RecordCommandAudio = null,
    string? AsrEngine = null,
    string? WhisperModelPath = null,
    IReadOnlyList<string>? CaptureDirectories = null,
    int? CaptureIdleSeconds = null,
    int? CaptureMaxFrameSeconds = null,
    int? McpPort = null,
    bool? VoiceEnabled = null,
    bool? TrayNoticeSeen = null,
    IReadOnlyList<string>? CaptureBlacklist = null,
    OnboardingState? OnboardingState = null,
    IReadOnlyList<PublicCloudConsentAuditEntry>? PublicCloudConsentHistory = null,
    ReportTemplateKind? ReportTemplate = null,
    bool? ReportIncludeSummary = null,
    bool? ReportIncludeTimeline = null,
    bool? ReportIncludeStats = null,
    bool? ReportIncludeStandup = null,
    IReadOnlyDictionary<string, string>? AppCategoryOverrides = null,
    ReportAudience? ReportAudience = null,
    DateTimeOffset? OnboardingStartedAtUtc = null,
    DateTimeOffset? OnboardingCompletedAtUtc = null,
    bool? SensitiveScreenshotMasking = null,
    CalendarSourceKind? CalendarSource = null,
    string? CalendarIcsPath = null,
    string? CalendarCalDavUrl = null,
    string? CalendarCalDavUserName = null);

/// <summary>
/// Persists <see cref="UserPreferencesData"/> as <c>preferences.json</c> in the user data directory.
/// A corrupt or unreadable file must never block startup: callers fall back to the environment and
/// the built-in defaults.
/// </summary>
public interface IUserPreferencesStore
{
    UserPreferencesData Load();

    Task SaveAsync(UserPreferencesData data, CancellationToken ct);
}

/// <summary>
/// Read and update the desktop preferences that used to be environment-only. Implementations apply
/// what can change live (capture cadence, wake chime, command-audio opt-in) and persist everything
/// else for the next start (file whitelist, ASR engine, MCP port).
/// </summary>
public interface IUserPreferencesAdmin
{
    UserPreferencesSnapshot Current { get; }

    /// <summary>
    /// Persists a <c>light</c>/<c>dark</c> choice or the explicit <c>system</c> choice; any other
    /// value clears the saved preference. <c>system</c> means "follow the OS" and still wins over
    /// the environment seed, which only applies when the user has never chosen.
    /// </summary>
    Task SetThemeAsync(string? theme, CancellationToken ct = default);

    /// <summary>
    /// Saves the file-capture whitelist and capture cadence. Cadence changes apply immediately; the
    /// whitelist is read when capture sources start, so it needs an application restart.
    /// </summary>
    Task SetCaptureAsync(
        IReadOnlyList<string> directories,
        int idleSeconds,
        int maxFrameSeconds,
        CancellationToken ct = default);

    /// <summary>Persists the user's custom blacklist patterns; the live policy is updated by the caller.</summary>
    Task SetCaptureBlacklistAsync(IReadOnlyList<string> patterns, CancellationToken ct = default);

    /// <summary>Saves the two voice switches; both apply immediately.</summary>
    Task SetVoiceSwitchesAsync(
        bool wakeChimeEnabled,
        bool recordCommandAudio,
        CancellationToken ct = default);

    /// <summary>
    /// Stores whether voice commands should be armed at startup, so the user does not have to flip
    /// the switch again after every restart. The next start applies it; the caller also arms the
    /// current session immediately.
    /// </summary>
    Task SetVoiceEnabledAsync(bool enabled, CancellationToken ct = default);

    /// <summary>
    /// Saves the ASR engine and optional Whisper model path. The change needs an application restart
    /// because the engine is registered at startup, and the model path is only kept for Whisper.
    /// </summary>
    Task SetAsrEngineAsync(
        string asrEngine,
        string? whisperModelPath,
        CancellationToken ct = default);

    /// <summary>Persists the local MCP port; the listener reads it at startup.</summary>
    Task SetMcpPortAsync(int port, CancellationToken ct = default);

    /// <summary>
    /// Records that the user has been told closing the window only hides it to the tray. A fresh
    /// install has no preferences file, so this also tells the shell whether to show the window on
    /// startup instead of starting tray-only.
    /// </summary>
    Task SetTrayNoticeSeenAsync(bool seen, CancellationToken ct = default);

    /// <summary>Persists the first-run step so a restart resumes the wizard; Done/Skipped stop it.</summary>
    Task SetOnboardingStateAsync(OnboardingState state, CancellationToken ct = default);

    /// <summary>Local funnel timestamp: first time the wizard is shown; never overwritten.</summary>
    Task MarkOnboardingStartedAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Local funnel timestamp: wizard finished or skipped.</summary>
    Task MarkOnboardingCompletedAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Persists the newest-first public-cloud consent audit trail (capped by the caller).</summary>
    Task SetPublicCloudConsentHistoryAsync(
        IReadOnlyList<PublicCloudConsentAuditEntry> entries,
        CancellationToken ct = default);

    /// <summary>Persists the report template and section toggles shown on the reports page.</summary>
    Task SetReportPresentationAsync(
        ReportTemplateKind template,
        bool includeSummary,
        bool includeTimeline,
        bool includeStats,
        bool includeStandup,
        CancellationToken ct = default);

    /// <summary>Persists the output audience for the report presentation layer.</summary>
    Task SetReportAudienceAsync(ReportAudience audience, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Toggles pixel masking of high-risk screenshot regions. The capture pipeline reads the live
    /// value, so a saved choice applies to the next screenshot without restarting.
    /// </summary>
    Task SetSensitiveScreenshotMaskingAsync(bool enabled, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Persists the read-only calendar source. A null source disables calendar context; the CalDAV
    /// password lives only in the encrypted credential store, never in preferences.
    /// </summary>
    Task SetCalendarSettingsAsync(
        CalendarSourceKind? source,
        string? icsPath,
        string? calDavUrl,
        string? calDavUserName,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Persists per-application category overrides; keys are app names, values are category ids.</summary>
    Task SetAppCategoryOverridesAsync(
        IReadOnlyDictionary<string, string> overrides,
        CancellationToken ct = default);
}
