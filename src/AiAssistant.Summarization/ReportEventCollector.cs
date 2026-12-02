using System.Runtime.CompilerServices;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Summarization;

/// <summary>
/// Streams every event matching a base query by walking the keyset cursor page by page, so report
/// statistics are computed over the complete set instead of the single-query LIMIT ceiling (10,000).
/// Pages are fetched newest-first (<see cref="EventQuery.Descending"/>); aggregation is
/// order-independent, so the caller never needs to reverse the stream.
/// </summary>
public sealed class ReportEventCollector(IEventRepository events, int pageSize = 2000)
{
    private readonly int _pageSize = Math.Clamp(pageSize, 1, 10_000);

    public async IAsyncEnumerable<ActivityEvent> QueryAllAsync(
        EventQuery baseQuery,
        [EnumeratorCancellation] CancellationToken ct)
    {
        EventCursor? before = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // Preserve every filter on the base query; only the paging controls are owned here.
            var page = baseQuery with
            {
                Descending = true,
                Before = before,
                Limit = _pageSize
            };

            ActivityEvent? last = null;
            var count = 0;
            await foreach (var item in events.QueryAsync(page, ct))
            {
                last = item;
                count++;
                yield return item;
            }

            // A short page means the cursor has reached the end of the range.
            if (count < _pageSize || last is null)
            {
                yield break;
            }

            before = new EventCursor(last.Timestamp.OccurredAtUtc, last.Id);
        }
    }
}
