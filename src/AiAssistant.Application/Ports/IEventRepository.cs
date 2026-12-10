using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public interface IEventRepository
{
    Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct);

    /// <summary>
    /// Atomically persists events and their encrypted media blobs so crash/interruption never leaves dangling references.
    /// </summary>
    Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct);

    IAsyncEnumerable<ActivityEvent> QueryAsync(EventQuery query, CancellationToken ct);

    Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct);

    Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct);

    Task<bool> DeleteEventAsync(string eventId, CancellationToken ct);

    /// <summary>Restores a soft-deleted event; returns false when it was not deleted or does not exist.</summary>
    Task<bool> UndoDeleteEventAsync(string eventId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Distinct app names with visible activity on a date, for the timeline filter.</summary>
    Task<IReadOnlyList<string>> ListAppNamesAsync(DateOnly localDate, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Atomically inserts <paramref name="mergedEvent"/> and hides the source rows behind it.
    /// Sources stay recoverable so <see cref="UndoMergeAsync"/> can restore the exact originals.
    /// Returns false when any source is missing or no longer visible.
    /// </summary>
    Task<bool> MergeEventsAsync(
        ActivityEvent mergedEvent,
        IReadOnlyList<string> sourceEventIds,
        CancellationToken ct) => Task.FromResult(false);

    /// <summary>Removes the merged row and restores every source hidden behind it.</summary>
    Task<bool> UndoMergeAsync(string mergedEventId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Sets or clears the manual-meeting anchor on one visible row. Only the encrypted metadata
    /// changes; the event text, media and derived vectors stay untouched.
    /// </summary>
    Task<bool> SetMeetingMarkerAsync(string eventId, bool marked, CancellationToken ct) =>
        Task.FromResult(false);

    Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct);

    /// <summary>
    /// Counts visible events per local date and application over an inclusive range. The default
    /// implementation streams the full range (no 10,000-row cap); storage adapters with SQL access
    /// override it with a GROUP BY so large ranges do not materialise every event.
    /// </summary>
    Task<IReadOnlyList<ActivityDayAppCount>> GetActivityDayAppCountsAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct) =>
        EventRepositoryActivityStats.CollectAsync(this, fromDate, toDate, ct);
}

internal static class EventRepositoryActivityStats
{
    public static async Task<IReadOnlyList<ActivityDayAppCount>> CollectAsync(
        IEventRepository repository,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        var counts = new Dictionary<DateOnly, Dictionary<string, int>>();
        await foreach (var item in repository.QueryAsync(
                           new EventQuery(FromLocalDate: fromDate, ToLocalDate: toDate, Limit: int.MaxValue),
                           ct))
        {
            var day = item.Timestamp.LocalDate;
            if (!counts.TryGetValue(day, out var apps))
            {
                apps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                counts[day] = apps;
            }

            apps[item.AppName] = apps.GetValueOrDefault(item.AppName) + 1;
        }

        return counts
            .OrderBy(pair => pair.Key)
            .SelectMany(pair => pair.Value
                .OrderBy(app => app.Key, StringComparer.OrdinalIgnoreCase)
                .Select(app => new ActivityDayAppCount(pair.Key, app.Key, app.Value)))
            .ToArray();
    }
}
