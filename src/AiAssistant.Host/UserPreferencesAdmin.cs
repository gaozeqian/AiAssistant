using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Voice;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Host;

/// <summary>
/// Environment-seeded defaults that apply when the UI has not saved a choice for a preference.
/// The composition root resolves these once so the admin can keep the documented precedence.
/// </summary>
internal sealed record UserPreferenceDefaults(
    string? Theme,
    IReadOnlyList<string> CaptureDirectories,
    int CaptureIdleSeconds,
    int CaptureMaxFrameSeconds,
    bool WakeChimeEnabled,
    bool RecordCommandAudio,
    string AsrEngine,
    string? WhisperModelPath,
    int McpPort);

/// <summary>
/// Single writer for <c>preferences.json</c>. Live option objects are updated where the runtime can
/// observe a change without restarting; everything else is persisted for the next start.
/// </summary>
internal sealed class UserPreferencesAdmin : IUserPreferencesAdmin, IDisposable
{
    internal const int MinCadenceSeconds = 10;
    internal const int MaxCadenceSeconds = 3600;

    private readonly IUserPreferencesStore _store;
    private readonly UserPreferenceDefaults _defaults;
    private readonly VoiceSessionOptions _voiceOptions;
    private readonly ScreenCaptureCadenceOptions _cadenceOptions;
    private readonly IClock _clock;
    private readonly ILogger<UserPreferencesAdmin>? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UserPreferencesData _data;
    private UserPreferencesSnapshot _current;

    public UserPreferencesAdmin(
        IUserPreferencesStore store,
        UserPreferencesData data,
        UserPreferenceDefaults defaults,
        VoiceSessionOptions voiceOptions,
        ScreenCaptureCadenceOptions cadenceOptions,
        ILogger<UserPreferencesAdmin>? logger = null,
        IClock? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _defaults = defaults ?? throw new ArgumentNullException(nameof(defaults));
        _voiceOptions = voiceOptions ?? throw new ArgumentNullException(nameof(voiceOptions));
        _cadenceOptions = cadenceOptions ?? throw new ArgumentNullException(nameof(cadenceOptions));
        _logger = logger;
        _clock = clock ?? new SystemClock();
        _current = BuildSnapshot();
    }

    public UserPreferencesSnapshot Current => _current;

    public async Task SetThemeAsync(string? theme, CancellationToken ct = default)
    {
        // "system" is an explicit choice: it must survive a restart even when AIASSISTANT_THEME is
        // present, so the shell can tell "follow the OS" apart from "the user never chose".
        var normalized = theme is "light" or "dark" or "system" ? theme : null;
        await UpdateAsync(data => data with { Theme = normalized }, ct);
    }

    public async Task SetCaptureAsync(
        IReadOnlyList<string> directories,
        int idleSeconds,
        int maxFrameSeconds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var normalized = NormalizeDirectories(directories);
        var idle = Math.Clamp(idleSeconds, MinCadenceSeconds, MaxCadenceSeconds);
        var maxFrame = Math.Clamp(maxFrameSeconds, MinCadenceSeconds, MaxCadenceSeconds);

        await UpdateAsync(
            data => data with
            {
                CaptureDirectories = normalized,
                CaptureIdleSeconds = idle,
                CaptureMaxFrameSeconds = maxFrame
            },
            ct);

        // The cadence policy reads these on every window heartbeat, so a saved value takes effect
        // without restarting. The directory list is captured when the sources start and needs a restart.
        _cadenceOptions.IdleSuppressionThreshold = TimeSpan.FromSeconds(idle);
        _cadenceOptions.MaxCaptureInterval = TimeSpan.FromSeconds(maxFrame);
    }

    public async Task SetCaptureBlacklistAsync(IReadOnlyList<string> patterns, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var normalized = patterns
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Select(pattern => pattern.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await UpdateAsync(data => data with { CaptureBlacklist = normalized }, ct);
    }

    public async Task SetVoiceSwitchesAsync(
        bool wakeChimeEnabled,
        bool recordCommandAudio,
        CancellationToken ct = default)
    {
        await UpdateAsync(
            data => data with
            {
                WakeChimeEnabled = wakeChimeEnabled,
                RecordCommandAudio = recordCommandAudio
            },
            ct);

        _voiceOptions.EnableWakeChime = wakeChimeEnabled;
        _voiceOptions.RecordCommandAudio = recordCommandAudio;
    }

    public Task SetVoiceEnabledAsync(bool enabled, CancellationToken ct = default) =>
        UpdateAsync(data => data with { VoiceEnabled = enabled }, ct);

    public async Task SetAsrEngineAsync(
        string asrEngine,
        string? whisperModelPath,
        CancellationToken ct = default)
    {
        var engine = NormalizeEngine(asrEngine);
        var modelPath = string.IsNullOrWhiteSpace(whisperModelPath)
            ? null
            : Path.GetFullPath(whisperModelPath.Trim());

        await UpdateAsync(
            data => data with
            {
                AsrEngine = engine,
                WhisperModelPath = engine == "whisper" ? modelPath : null
            },
            ct);
    }

    public async Task SetMcpPortAsync(int port, CancellationToken ct = default)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "端口必须在 1–65535 之间。");
        }

        await UpdateAsync(data => data with { McpPort = port }, ct);
    }

    public Task SetTrayNoticeSeenAsync(bool seen, CancellationToken ct = default) =>
        UpdateAsync(data => data with { TrayNoticeSeen = seen }, ct);

    public Task SetOnboardingStateAsync(OnboardingState state, CancellationToken ct = default)
    {
        // Local-only funnel metric: counts first-run completion/skip without any content.
        _logger?.LogInformation("Onboarding state set to {OnboardingState}.", state);
        return UpdateAsync(data => data with { OnboardingState = state }, ct);
    }

    public Task MarkOnboardingStartedAsync(CancellationToken ct = default) =>
        UpdateAsync(
            data => data with
            {
                OnboardingStartedAtUtc = data.OnboardingStartedAtUtc ?? _clock.UtcNow
            },
            ct);

    public Task MarkOnboardingCompletedAsync(CancellationToken ct = default) =>
        UpdateAsync(data => data with { OnboardingCompletedAtUtc = _clock.UtcNow }, ct);

    public Task SetPublicCloudConsentHistoryAsync(
        IReadOnlyList<PublicCloudConsentAuditEntry> entries,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var normalized = entries
            .OrderByDescending(entry => entry.OccurredAtUtc)
            .Take(20)
            .ToArray();
        return UpdateAsync(data => data with { PublicCloudConsentHistory = normalized }, ct);
    }

    public Task SetReportPresentationAsync(
        ReportTemplateKind template,
        bool includeSummary,
        bool includeTimeline,
        bool includeStats,
        bool includeStandup,
        CancellationToken ct = default) =>
        UpdateAsync(
            data => data with
            {
                ReportTemplate = template,
                ReportIncludeSummary = includeSummary,
                ReportIncludeTimeline = includeTimeline,
                ReportIncludeStats = includeStats,
                ReportIncludeStandup = includeStandup
            },
            ct);

    public Task SetReportAudienceAsync(ReportAudience audience, CancellationToken ct = default) =>
        UpdateAsync(data => data with { ReportAudience = audience }, ct);

    public Task SetSensitiveScreenshotMaskingAsync(bool enabled, CancellationToken ct = default) =>
        UpdateAsync(data => data with { SensitiveScreenshotMasking = enabled }, ct);

    public Task SetCalendarSettingsAsync(
        CalendarSourceKind? source,
        string? icsPath,
        string? calDavUrl,
        string? calDavUserName,
        CancellationToken ct = default) =>
        UpdateAsync(
            data => data with
            {
                CalendarSource = source,
                CalendarIcsPath = source == CalendarSourceKind.IcsFile
                    ? NormalizeOptionalPath(icsPath)
                    : null,
                CalendarCalDavUrl = source == CalendarSourceKind.CalDav ? NormalizeOptionalText(calDavUrl) : null,
                CalendarCalDavUserName = source == CalendarSourceKind.CalDav
                    ? NormalizeOptionalText(calDavUserName)
                    : null
            },
            ct);

    public Task SetAppCategoryOverridesAsync(
        IReadOnlyDictionary<string, string> overrides,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (appName, value) in overrides)
        {
            if (string.IsNullOrWhiteSpace(appName) ||
                !ActivityCategoryText.TryParse(value, out var category))
            {
                continue;
            }

            normalized[appName.Trim()] = ActivityCategoryText.ToStorageValue(category);
        }

        return UpdateAsync(
            data => data with
            {
                AppCategoryOverrides = normalized.Count == 0 ? null : normalized
            },
            ct);
    }

    /// <summary>
    /// Serializes the whole read-modify-write. Several UI actions save independently (and some
    /// fire-and-forget); building the next record inside the gate keeps one save from reverting
    /// another choice with a stale snapshot.
    /// </summary>
    private async Task UpdateAsync(
        Func<UserPreferencesData, UserPreferencesData> mutate,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        await _gate.WaitAsync(ct);
        try
        {
            var next = mutate(_data);
            await _store.SaveAsync(next, ct);
            _data = next;
            _current = BuildSnapshot();
        }
        finally
        {
            _gate.Release();
        }
    }

    private UserPreferencesSnapshot BuildSnapshot() =>
        new(
            Theme: _data.Theme ?? _defaults.Theme,
            CaptureDirectories: _data.CaptureDirectories ?? _defaults.CaptureDirectories,
            CaptureBlacklist: _data.CaptureBlacklist ?? [],
            CaptureIdleSeconds: _data.CaptureIdleSeconds ?? _defaults.CaptureIdleSeconds,
            CaptureMaxFrameSeconds: _data.CaptureMaxFrameSeconds ?? _defaults.CaptureMaxFrameSeconds,
            WakeChimeEnabled: _data.WakeChimeEnabled ?? _defaults.WakeChimeEnabled,
            RecordCommandAudio: _data.RecordCommandAudio ?? _defaults.RecordCommandAudio,
            AsrEngine: _data.AsrEngine ?? _defaults.AsrEngine,
            WhisperModelPath: _data.WhisperModelPath ?? _defaults.WhisperModelPath,
            McpPort: _data.McpPort ?? _defaults.McpPort,
            VoiceEnabled: _data.VoiceEnabled ?? false,
            TrayNoticeSeen: _data.TrayNoticeSeen ?? false,
            // Existing installations predate onboarding: a dismissed tray notice means the user
            // already ran the app, so do not interrupt them with a first-run wizard after upgrade.
            OnboardingState: _data.OnboardingState
                             ?? (_data.TrayNoticeSeen == true ? OnboardingState.Done : OnboardingState.NotStarted),
            PublicCloudConsentHistory: _data.PublicCloudConsentHistory ?? [],
            ReportTemplate: _data.ReportTemplate ?? ReportTemplateKind.Daily,
            ReportIncludeSummary: _data.ReportIncludeSummary ?? true,
            ReportIncludeTimeline: _data.ReportIncludeTimeline ?? true,
            ReportIncludeStats: _data.ReportIncludeStats ?? true,
            ReportIncludeStandup: _data.ReportIncludeStandup ?? true,
            AppCategoryOverrides: _data.AppCategoryOverrides,
            ReportAudience: _data.ReportAudience ?? ReportAudience.PersonalReview,
            OnboardingStartedAtUtc: _data.OnboardingStartedAtUtc,
            OnboardingCompletedAtUtc: _data.OnboardingCompletedAtUtc,
            SensitiveScreenshotMasking: _data.SensitiveScreenshotMasking ?? true,
            CalendarSource: _data.CalendarSource,
            CalendarIcsPath: _data.CalendarIcsPath,
            CalendarCalDavUrl: _data.CalendarCalDavUrl,
            CalendarCalDavUserName: _data.CalendarCalDavUserName);

    private static string[] NormalizeDirectories(IReadOnlyList<string> directories)
    {
        var normalized = new List<string>();
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                normalized.Add(Path.GetFullPath(directory.Trim()));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException($"目录无效：{directory}", ex);
            }
        }

        var distinct = normalized.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        foreach (var directory in distinct)
        {
            if (!Directory.Exists(directory))
            {
                throw new ArgumentException($"目录不存在：{directory}");
            }
        }

        return distinct;
    }

    public void Dispose() => _gate.Dispose();

    private static string NormalizeEngine(string asrEngine) =>
        string.Equals(asrEngine, "whisper", StringComparison.OrdinalIgnoreCase) ? "whisper" : "sherpa";

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeOptionalPath(string? value)
    {
        var text = NormalizeOptionalText(value);
        if (text is null)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(text);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return text;
        }
    }
}
