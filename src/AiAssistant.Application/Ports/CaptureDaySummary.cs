using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>Aggregated evidence for the "what was captured today" transparency panel.</summary>
public sealed record CaptureAppSummary(
    string AppName,
    int EventCount,
    int MediaCount,
    DateTimeOffset? LastOccurredAtUtc);

public sealed record CaptureSourceSummary(
    SourceKind Source,
    int EventCount,
    int MediaCount);

public sealed record CaptureDaySummary(
    DateOnly LocalDate,
    int EventCount,
    int MediaCount,
    DateTimeOffset? LastOccurredAtUtc,
    IReadOnlyList<CaptureAppSummary> Apps,
    IReadOnlyList<CaptureSourceSummary> Sources)
{
    public static CaptureDaySummary Empty(DateOnly localDate) =>
        new(localDate, 0, 0, null, [], []);
}
