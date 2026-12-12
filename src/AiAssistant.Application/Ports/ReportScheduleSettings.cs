namespace AiAssistant.Application.Ports;

/// <summary>
/// Automatic report policy. Times are local wall-clock times. The daily schedule targets the current
/// local date; startup catch-up also completes the previous local date. The weekly schedule targets
/// the week (Monday–Sunday) containing the trigger day.
/// </summary>
public sealed record ReportScheduleSettings(
    TimeOnly DailyLocalTime,
    bool Enabled,
    bool WeeklyEnabled = false,
    DayOfWeek WeeklyDay = DayOfWeek.Sunday,
    TimeOnly WeeklyLocalTime = default)
{
    /// <summary>Default: daily report at 18:30; weekly report Friday 18:30, both enabled.</summary>
    public static readonly ReportScheduleSettings Default =
        new(new TimeOnly(18, 30), Enabled: true, WeeklyEnabled: true, DayOfWeek.Friday, new TimeOnly(18, 30));
}

/// <summary>
/// Persists the user-editable daily-report schedule. The UI saves through this port; the scheduler
/// reads the latest value on every tick so a change takes effect without restarting the app.
/// </summary>
public interface IReportScheduleSettingsStore
{
    ReportScheduleSettings Load();

    Task SaveAsync(ReportScheduleSettings settings, CancellationToken ct);
}
