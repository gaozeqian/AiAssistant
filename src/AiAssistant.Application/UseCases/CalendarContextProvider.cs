using AiAssistant.Application.Ports;

namespace AiAssistant.Application.UseCases;

/// <summary>
/// Maps stored calendar occurrences into local-time report context. Read-only: it never expands
/// recurrence or reaches the network, and it only returns metadata (no attendees or notes).
/// </summary>
public sealed class CalendarContextProvider(
    ICalendarRepository repository,
    IClock clock,
    IUserPreferencesAdmin? preferences = null) : ICalendarContextProvider
{
    public async Task<IReadOnlyList<CalendarContextEntry>> GetAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default)
    {
        // A disabled calendar (or a freshly switched source that has not synced yet) must not leak
        // stale rows into reports.
        var configured = preferences?.Current.CalendarSource;
        if (preferences is not null && configured is null)
        {
            return [];
        }

        if (toDate < fromDate)
        {
            (fromDate, toDate) = (toDate, fromDate);
        }

        var events = await repository.ListAsync(fromDate, toDate, ct);
        var zone = clock.LocalTimeZone;
        return events
            .Where(item => configured is null || item.Source == configured)
            .Select(item =>
            {
                var start = TimeZoneInfo.ConvertTime(item.StartUtc, zone);
                var end = TimeZoneInfo.ConvertTime(item.EndUtc, zone);
                return new CalendarContextEntry(
                    item.LocalDate,
                    item.AllDay ? null : TimeOnly.FromDateTime(start.DateTime),
                    item.AllDay ? null : TimeOnly.FromDateTime(end.DateTime),
                    string.IsNullOrWhiteSpace(item.Summary) ? "（未命名日程）" : item.Summary,
                    item.Location,
                    item.AllDay);
            })
            .ToArray();
    }
}
