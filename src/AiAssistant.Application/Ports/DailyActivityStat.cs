using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Per-day statistics. <paramref name="EventCount"/> counts activity events only;
/// <paramref name="SystemEventCount"/> counts control records (pause/resume/capture gaps) so the
/// report can be reconciled with the raw row count shown by the data page.
/// </summary>
public sealed record DailyActivityStat(
    DateOnly Date,
    int EventCount,
    int ActiveMinutes,
    IReadOnlyDictionary<string, int> AppCounts,
    int SystemEventCount = 0)
{
    /// <summary>Relative bar width (2-100) used by the weekly chart; zero-event days render as 0.</summary>
    public int BarWidthPercent(int maxEvents) =>
        maxEvents <= 0 || EventCount <= 0 ? 0 : Math.Clamp((int)Math.Round(EventCount * 100.0 / maxEvents), 2, 100);
}
