using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public interface ICaptureCoordinator : IAsyncDisposable
{
    bool IsPaused { get; }
    IReadOnlyList<string> BlacklistedPatterns { get; }

    /// <summary>Session-only app exclusions; empty after restart.</summary>
    IReadOnlyList<string> SessionPausedApps => [];

    event EventHandler<CapturePipelineMetrics>? MetricsUpdated;

    CapturePipelineMetrics GetMetricsSnapshot();
    Task StartAsync(CancellationToken ct);
    Task PauseAsync(string reason, CancellationToken ct);
    Task ResumeAsync(CancellationToken ct);
    Task SetBlacklistedPatternsAsync(IReadOnlyList<string> patterns, CancellationToken ct);

    /// <summary>Replaces the session-only pause set; does not touch the persisted blacklist.</summary>
    Task SetSessionPausedAppsAsync(IReadOnlyList<string> appNames, CancellationToken ct) =>
        Task.CompletedTask;

    Task SubmitSampleAsync(CapturedSample sample, CancellationToken ct);
    Task CaptureImmediateSnapshotAsync(CancellationToken ct);
}
