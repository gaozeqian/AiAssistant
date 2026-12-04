using System.Globalization;
using AiAssistant.Application.Ports;

namespace AiAssistant.Desktop.ViewModels;

/// <summary>One bar of the weekly range report: date, count label and a pixel width scaled to the busiest day.</summary>
public sealed class DailyBarItem(DailyActivityStat stat, int maxEvents)
{
    public string DateText { get; } = stat.Date.ToString("MM-dd", CultureInfo.InvariantCulture);

    public string CountText { get; } = string.Create(CultureInfo.InvariantCulture, $"{stat.EventCount} 条");

    /// <summary>
    /// Share of the busiest day, 0–100. Rendered by a proportional bar so the chart fills whatever
    /// width the pane has; a pixel width computed here froze the chart at ~240px on any window size.
    /// </summary>
    public double Percent { get; } = stat.BarWidthPercent(maxEvents);
}
