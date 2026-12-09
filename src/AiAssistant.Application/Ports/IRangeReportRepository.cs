using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Versioned store for arbitrary-range reports, keyed by the exact from/to pair. Kept separate
/// from daily and weekly repositories so each view lists only its own versions.
/// </summary>
public interface IRangeReportRepository
{
    Task<RangeReportRecord?> GetLatestAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct);

    Task<IReadOnlyList<RangeReportRecord>> ListVersionsAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct);

    Task<RangeReportRecord> AppendAsync(
        DateOnly fromDate,
        DateOnly toDate,
        string markdown,
        string payloadJson,
        string modelId,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        CancellationToken ct);
}
