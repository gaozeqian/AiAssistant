using System.Text.Json;

namespace AiAssistant.Application.Ports;

public sealed record RangeReport(
    DateOnly FromDate,
    DateOnly ToDate,
    string Markdown,
    string StatsJson,
    IReadOnlyList<DailyActivityStat> DailyStats,
    string ModelId,
    bool Degraded,
    string? DegradedReason)
{
    public ReportEvidenceStamp? Evidence { get; init; }

    public ReportSummaryStatus? SummaryStatus { get; init; }

    public ReportInputCoverage? InputCoverage { get; init; }

    public int TotalEvents => DailyStats.Sum(item => item.EventCount);

    public int TotalActiveMinutes => DailyStats.Sum(item => item.ActiveMinutes);

    public int MaxDailyEvents => DailyStats.Count == 0 ? 0 : DailyStats.Max(item => item.EventCount);
}

/// <summary>Summary health is separate from evidence freshness and period closure.</summary>
public sealed record ReportSummaryStatus(string State, DateTimeOffset? RetryNotBeforeUtc, int FailedAttempts = 0)
{
    public static readonly ReportSummaryStatus Complete = new("generated", null);
    public static readonly ReportSummaryStatus NoEvidence = new("no-evidence", null);

    public ReportSummaryStatus AfterPreviousFailure(ReportSummaryStatus? previous, DateTimeOffset now)
    {
        if (State != "degraded")
        {
            return this;
        }

        var attempts = previous is { State: "degraded" } ? Math.Clamp(previous.FailedAttempts, 0, 3) + 1 : 1;
        return new("degraded", attempts <= 3 ? now.AddMinutes(30 * (1 << (attempts - 1))) : null, attempts);
    }

    public static ReportSummaryStatus Retryable(DateTimeOffset now) => new("degraded", now.AddMinutes(30), 1);

    public bool CanRetry(DateTimeOffset now) => RetryNotBeforeUtc is { } due && now >= due;

    public static ReportSummaryStatus? FromDailyStats(string statsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(statsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(nameof(RangeReport.SummaryStatus), out var status) &&
                   status.ValueKind == JsonValueKind.Object ? status.Deserialize<ReportSummaryStatus>() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Counts delivery to model batches, not whether the model retained every fact in prose.</summary>
public sealed record ReportInputCoverage(int EvidenceEvents, int SubmittedEvents, int SummarizedEvents,
    int WithoutText, int TruncatedText, int FailedBatches, int SkippedBatches = 0);

/// <summary>The exact evidence and period state used to create this version, not its write time.</summary>
public sealed record ReportEvidenceStamp(string Fingerprint, bool IsPreview)
{
    public static ReportEvidenceStamp From(ReportEvidenceSnapshot snapshot, DateOnly toDate, DateOnly localToday) =>
        new(snapshot.Fingerprint, toDate >= localToday);

    public static ReportEvidenceStamp? FromDailyStats(string statsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(statsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(nameof(RangeReport.Evidence), out var evidence) ||
                evidence.ValueKind != JsonValueKind.Object ||
                !evidence.TryGetProperty(nameof(Fingerprint), out var fingerprint) ||
                fingerprint.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(fingerprint.GetString()) ||
                !evidence.TryGetProperty(nameof(IsPreview), out var preview) ||
                preview.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            return new ReportEvidenceStamp(fingerprint.GetString()!, preview.GetBoolean());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
