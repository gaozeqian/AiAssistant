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

    /// <summary>
    /// One day's aggregate for the transparency panel. The default streams the day; the SQLite
    /// adapter overrides it with GROUP BY so refreshing the panel never materialises every event.
    /// </summary>
    async Task<CaptureDaySummary> GetCaptureDaySummaryAsync(DateOnly localDate, CancellationToken ct)
    {
        var apps = new Dictionary<string, (int Count, int Media, DateTimeOffset? Last)>(StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<SourceKind, (int Count, int Media)>();
        var total = 0;
        var mediaTotal = 0;
        DateTimeOffset? last = null;

        await foreach (var item in QueryAsync(
                           new EventQuery(LocalDate: localDate, Limit: int.MaxValue),
                           ct))
        {
            total++;
            var hasMedia = item.MediaRef is not null;
            if (hasMedia)
            {
                mediaTotal++;
            }

            last = last is null || item.Timestamp.OccurredAtUtc > last
                ? item.Timestamp.OccurredAtUtc
                : last;

            var app = apps.GetValueOrDefault(item.AppName);
            apps[item.AppName] = (
                app.Count + 1,
                app.Media + (hasMedia ? 1 : 0),
                app.Last is null || item.Timestamp.OccurredAtUtc > app.Last
                    ? item.Timestamp.OccurredAtUtc
                    : app.Last);

            var source = sources.GetValueOrDefault(item.Source);
            sources[item.Source] = (source.Count + 1, source.Media + (hasMedia ? 1 : 0));
        }

        return new CaptureDaySummary(
            localDate,
            total,
            mediaTotal,
            last,
            apps.OrderByDescending(pair => pair.Value.Count)
                .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .Select(pair => new CaptureAppSummary(pair.Key, pair.Value.Count, pair.Value.Media, pair.Value.Last))
                .ToArray(),
            sources.OrderBy(pair => pair.Key)
                .Select(pair => new CaptureSourceSummary(pair.Key, pair.Value.Count, pair.Value.Media))
                .ToArray());
    }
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
