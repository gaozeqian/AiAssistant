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

    /// <summary>读取本地日期闭区间内的全量事件快照；支持一致读的仓库应重写此方法。</summary>
    async Task<ReportEvidenceSnapshot> ReadReportSnapshotAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct)
    {
        const int pageSize = 10_000;
        var query = new EventQuery(
            LocalDate: fromDate == toDate ? fromDate : null,
            Limit: pageSize, FromLocalDate: fromDate, ToLocalDate: toDate, Descending: true);
        var events = new List<ActivityEvent>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pageCount = 0;
            ActivityEvent? last = null;
            await foreach (var item in QueryAsync(query, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (query.Before is { } cursor &&
                    (item.Timestamp.OccurredAtUtc > cursor.OccurredAtUtc ||
                     (item.Timestamp.OccurredAtUtc == cursor.OccurredAtUtc &&
                      string.CompareOrdinal(item.Id, cursor.EventId) >= 0)))
                {
                    throw new InvalidOperationException("事件仓库未按报告快照游标推进。");
                }

                pageCount++;
                last = item;
                if (item.Timestamp.LocalDate >= fromDate && item.Timestamp.LocalDate <= toDate)
                {
                    events.Add(item);
                }
            }

            if (pageCount < pageSize || last is null)
            {
                return ReportEvidenceSnapshot.Create(events, ct);
            }

            query = query with { Before = new EventCursor(last.Timestamp.OccurredAtUtc, last.Id) };
        }
    }

    /// <summary>
    /// 廉价变更探针：返回本地日期闭区间内的事件行数、最大 rowid 与最新发生时间。
    /// 不支持廉价实现时返回 null，调用方退回全量快照比对。
    /// </summary>
    Task<EventChangeToken?> ReadChangeTokenAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct) =>
        Task.FromResult<EventChangeToken?>(null);

    Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct);

    /// <summary>
    /// Batch identity lookup for retrieval: one round trip instead of N. The default implementation
    /// preserves the per-id fallback so non-SQLite repositories keep working unchanged.
    /// </summary>
    async Task<IReadOnlyList<ActivityEvent>> GetByIdsAsync(IReadOnlyList<string> eventIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var found = new List<ActivityEvent>(eventIds.Count);
        foreach (var eventId in eventIds)
        {
            ct.ThrowIfCancellationRequested();
            var item = await GetByIdAsync(eventId, ct);
            if (item is not null)
            {
                found.Add(item);
            }
        }

        return found;
    }

    Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct);

    Task<bool> DeleteEventAsync(string eventId, CancellationToken ct);

    Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct);
}
