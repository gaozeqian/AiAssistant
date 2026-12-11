using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public interface IReportRepository
{
    Task<DailyReport?> GetLatestAsync(DateOnly localDate, CancellationToken ct);
    Task<IReadOnlyList<DailyReport>> ListVersionsAsync(DateOnly localDate, CancellationToken ct);

    Task<DailyReport> AppendAsync(
        DateOnly localDate,
        string markdown,
        string statsJson,
        string modelId,
        ModelEndpointTier endpointTier,
        bool redactionApplied,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        CancellationToken ct);

    /// <summary>
    /// Marks one version as draft/confirmed. Default keeps older test doubles source-compatible;
    /// the SQLite repository and the review UI override it.
    /// </summary>
    Task<bool> SetReviewStateAsync(
        string reportId,
        ReportReviewState state,
        DateTimeOffset? confirmedAtUtc,
        string? note,
        CancellationToken ct) => Task.FromResult(false);

    /// <summary>Updates only the human note, leaving the review state unchanged.</summary>
    Task<bool> SetReviewNoteAsync(string reportId, string? note, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>First report timestamp, used for the local first-report funnel; null when none exists.</summary>
    Task<DateTimeOffset?> GetFirstGeneratedAtUtcAsync(CancellationToken ct) =>
        Task.FromResult<DateTimeOffset?>(null);
}
