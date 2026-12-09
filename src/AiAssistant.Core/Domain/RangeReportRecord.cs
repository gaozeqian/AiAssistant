namespace AiAssistant.Core.Domain;

/// <summary>
/// Versioned persisted arbitrary-range report. <see cref="PayloadJson"/> is the serialized
/// <c>RangeReport</c> so the exact chart/stat payload used for the Markdown can be re-rendered.
/// </summary>
public sealed record RangeReportRecord(
    string Id,
    DateOnly FromDate,
    DateOnly ToDate,
    int Version,
    string Markdown,
    string PayloadJson,
    string ModelId,
    ReportTriggerSource TriggerSource,
    DateTimeOffset GeneratedAtUtc);
