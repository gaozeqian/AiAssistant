using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>Per-category event count used by weekly/range report summaries.</summary>
public sealed record CategoryStat(ActivityCategory Category, int EventCount)
{
    public int Percent(int totalEvents) =>
        totalEvents <= 0 ? 0 : (int)Math.Round(EventCount * 100.0 / totalEvents);
}

/// <summary>
/// One computed weekly insight. <see cref="EvidenceDate"/> and the optional app/source filter
/// let the desktop jump to the timeline rows that produced the number.
/// </summary>
public sealed record WeeklyInsight(
    string Kind,
    string Title,
    string Detail,
    DateOnly EvidenceDate,
    string? AppName = null,
    SourceKind? Source = null,
    int EvidenceCount = 0);
