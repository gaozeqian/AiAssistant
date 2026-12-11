namespace AiAssistant.Core.Domain;

public enum ModelEndpointTier
{
    LocalOffline = 0,
    CorporateIntranet = 1,
    PublicCloud = 2
}

/// <summary>
/// Review lifecycle for a generated report version. <c>null</c> on a report means the row predates
/// the review feature and must render as "未标记", not as a draft or a confirmed report.
/// </summary>
public enum ReportReviewState
{
    Draft = 0,
    Confirmed = 1
}

/// <summary>
/// Versioned daily report recording model tier and redaction metadata for auditability (design.md §4.1, §8.4).
/// Review fields are init-only so the positional constructor and existing call sites stay source-compatible.
/// </summary>
public sealed record DailyReport(
    string Id,
    DateOnly LocalDate,
    int Version,
    string Markdown,
    string StatsJson,
    string ModelId,
    ModelEndpointTier EndpointTier,
    bool RedactionApplied,
    ReportTriggerSource TriggerSource,
    DateTimeOffset GeneratedAtUtc)
{
    public ReportReviewState? ReviewState { get; init; }

    public DateTimeOffset? ConfirmedAtUtc { get; init; }

    public string? ReviewNote { get; init; }
}
