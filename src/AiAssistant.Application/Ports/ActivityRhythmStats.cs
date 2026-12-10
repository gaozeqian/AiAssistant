namespace AiAssistant.Application.Ports;

/// <summary>
/// One weekday/hour bucket for the weekly heatmap. <see cref="EvidenceDate"/> is the most recent
/// date with activity in that bucket so a cell can jump to a concrete timeline day.
/// </summary>
public sealed record HourlyActivityStat(
    DayOfWeek Weekday,
    int Hour,
    int EventCount,
    DateOnly? EvidenceDate = null);

/// <summary>
/// One directed application switch (A → B) over the report range, with the most recent date it was
/// observed. Only aggregate counts cross the report payload; no event text is duplicated.
/// </summary>
public sealed record AppTransitionStat(
    string FromApp,
    string ToApp,
    int Count,
    DateOnly? EvidenceDate = null);
