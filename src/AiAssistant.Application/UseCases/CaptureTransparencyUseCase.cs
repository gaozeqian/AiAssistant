using AiAssistant.Application.Ports;

namespace AiAssistant.Application.UseCases;

public sealed record CaptureTransparencySnapshot(
    CaptureDaySummary Day,
    CapturePipelineMetrics Metrics,
    IReadOnlyList<string> SessionPausedApps,
    IReadOnlyList<string> BlacklistedPatterns,
    DateTimeOffset? LastCaptureAtUtc);

/// <summary>
/// Read model for the privacy page: what was captured today, which apps are paused for this
/// session, and which apps are permanently excluded. It never exposes captured titles or text.
/// </summary>
public sealed class CaptureTransparencyUseCase(
    IEventRepository events,
    ICaptureCoordinator coordinator,
    IClock clock,
    IUserPreferencesAdmin? preferences = null)
{
    public async Task<CaptureTransparencySnapshot> GetTodayAsync(CancellationToken ct = default)
    {
        var today = clock.Now().LocalDate;
        var day = await events.GetCaptureDaySummaryAsync(today, ct);
        return new CaptureTransparencySnapshot(
            day,
            coordinator.GetMetricsSnapshot(),
            coordinator.SessionPausedApps,
            coordinator.BlacklistedPatterns,
            day.LastOccurredAtUtc);
    }

    public Task PauseAppAsync(string appName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        return coordinator.SetSessionPausedAppsAsync(
            AddDistinct(coordinator.SessionPausedApps, appName),
            ct);
    }

    public Task ResumeAppAsync(string appName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        return coordinator.SetSessionPausedAppsAsync(
            coordinator.SessionPausedApps
                .Where(name => !string.Equals(name, appName.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToArray(),
            ct);
    }

    public async Task ExcludeAppAsync(string appName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        var current = preferences?.Current.CaptureBlacklist ?? coordinator.BlacklistedPatterns;
        var next = AddDistinct(current, appName);
        if (preferences is not null)
        {
            await preferences.SetCaptureBlacklistAsync(next, ct);
        }

        await coordinator.SetBlacklistedPatternsAsync(next, ct);
    }

    private static string[] AddDistinct(IReadOnlyList<string> values, string value) =>
        values.Append(value.Trim())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
