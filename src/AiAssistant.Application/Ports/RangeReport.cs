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

    public int TotalEvents => DailyStats.Sum(item => item.EventCount);

    public int TotalActiveMinutes => DailyStats.Sum(item => item.ActiveMinutes);

    public int MaxDailyEvents => DailyStats.Count == 0 ? 0 : DailyStats.Max(item => item.EventCount);
}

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
