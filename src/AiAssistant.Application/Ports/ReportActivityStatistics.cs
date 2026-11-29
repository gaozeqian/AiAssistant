using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>Shared, model-independent statistics over a report evidence snapshot.</summary>
public static class ReportActivityStatistics
{
    public static IReadOnlyList<DailyActivityStat> Build(
        IReadOnlyList<ActivityEvent> events, DateOnly from, DateOnly to)
    {
        var byDay = events.ToLookup(item => item.Timestamp.LocalDate);
        var result = new List<DailyActivityStat>();
        for (var day = from.DayNumber; day <= to.DayNumber; day++)
        {
            var date = DateOnly.FromDayNumber(day);
            var dayEvents = byDay[date].ToArray();
            var items = dayEvents.Where(item => item.Source != SourceKind.SystemControl).ToArray();
            var counts = items.GroupBy(item => item.AppName, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            result.Add(new DailyActivityStat(date, items.Length, EstimateActiveMinutes(items), counts,
                dayEvents.Length - items.Length));
        }

        return result;
    }

    // This is an estimate from sampled events, not a measurement of work time. Join observations
    // no more than 12 minutes apart, once per interval, independent of model segmentation or budget.
    private static int EstimateActiveMinutes(IEnumerable<ActivityEvent> events)
    {
        var maxGap = TimeSpan.FromMinutes(12);
        var minimumInterval = TimeSpan.FromMinutes(1);
        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        double total = 0;
        foreach (var item in events.OrderBy(item => item.Timestamp.OccurredAtUtc))
        {
            var at = item.Timestamp.OccurredAtUtc;
            var until = item.EndedAtUtc is { } ended && ended > at ? ended : at;
            // An event with an explicit end must not contribute its next day's time to this day.
            var local = item.Timestamp.ToCapturedLocalTime();
            if (item.Timestamp.LocalDate < DateOnly.MaxValue)
            {
                var midnight = new DateTimeOffset(item.Timestamp.LocalDate.AddDays(1).ToDateTime(TimeOnly.MinValue), local.Offset);
                if (midnight >= at && until > midnight)
                {
                    until = midnight;
                }
            }

            if (end is { } previousEnd && at - previousEnd > maxGap)
            {
                total += Math.Max(minimumInterval.TotalMinutes, (previousEnd - start!.Value).TotalMinutes);
                start = null;
            }

            if (start is null)
            {
                start = at;
                end = until;
            }
            else if (until > end)
            {
                end = until;
            }
        }

        if (start is { } lastStart && end is { } lastEnd)
        {
            total += Math.Max(minimumInterval.TotalMinutes, (lastEnd - lastStart).TotalMinutes);
        }

        return (int)Math.Min(1440, total);
    }
}
