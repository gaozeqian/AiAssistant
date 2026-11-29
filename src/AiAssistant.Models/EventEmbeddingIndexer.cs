using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Models;

/// <summary>
/// Embeds captured events through the model gateway and writes versioned vectors through IVectorIndex.
/// No model call is made at startup; indexing is explicit and replaceable.
/// </summary>
public sealed class EventEmbeddingIndexer(
    IEventRepository events,
    IVectorIndex vectorIndex,
    IModelGateway model,
    ModelEndpointTier tier = ModelEndpointTier.LocalOffline,
    string documentStyle = "default")
{
    private const string ModelVersion = "1.0";
    private const int MaxIndexTextLength = 800;
    private const int BatchSize = 24;
    private const int PageSize = 10_000;

    public async Task<int> IndexDateAsync(DateOnly localDate, CancellationToken ct)
    {
        // 分页读取，避免单日超过一万条时被静默截断，也不把整天事件堆在内存里。
        var indexed = 0;
        await foreach (var page in ReadPagesAsync(localDate, localDate, ct))
        {
            indexed += await IndexAsync(page, ct);
        }

        return indexed;
    }

    public async Task<int> RebuildAllAsync(CancellationToken ct)
    {
        var dates = await events.ListActiveDatesAsync(ct);
        if (dates.Count == 0)
        {
            return 0;
        }

        var (fromDate, toDate) = (dates.Min(), dates.Max());
        ActivityEvent? sample = null;
        await foreach (var item in events.QueryAsync(
                           new EventQuery(FromLocalDate: fromDate, ToLocalDate: toDate, Limit: 1), ct))
        {
            sample = item;
            break;
        }

        if (sample is null)
        {
            return 0;
        }

        var first = await model.EmbedAsync(
            new ModelEmbeddingRequest([BuildText(sample)], tier, Purpose: "event-index"),
            ct);
        if (first.Vectors.Count == 0 || first.Dimensions == 0)
        {
            return 0;
        }

        var descriptor = new VectorModelDescriptor(model.EmbeddingModelId, IndexVersion, first.Dimensions);
        var rebuilt = 0;
        await vectorIndex.RebuildAsync(
            descriptor,
            token => GenerateBatchesAsync(fromDate, toDate, descriptor, () => rebuilt++, token),
            ct);
        return rebuilt;
    }

    /// <summary>
    /// Keyset 分页读取，顺序无关紧要（索引按批处理），因此统一按时间倒序翻页。
    /// </summary>
    private async IAsyncEnumerable<IReadOnlyList<ActivityEvent>> ReadPagesAsync(
        DateOnly fromDate,
        DateOnly toDate,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var query = new EventQuery(
            FromLocalDate: fromDate, ToLocalDate: toDate, Limit: PageSize, Descending: true);
        while (true)
        {
            var page = new List<ActivityEvent>(PageSize);
            await foreach (var item in events.QueryAsync(query, ct))
            {
                page.Add(item);
            }

            if (page.Count == 0)
            {
                yield break;
            }

            yield return page;
            if (page.Count < PageSize)
            {
                yield break;
            }

            var last = page[^1];
            query = query with { Before = new EventCursor(last.Timestamp.OccurredAtUtc, last.Id) };
        }
    }

    private async Task<int> IndexAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return 0;
        }

        var indexed = 0;
        foreach (var batch in items.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var result = await model.EmbedAsync(
                new ModelEmbeddingRequest(batch.Select(BuildText).ToArray(), tier, Purpose: "event-index"),
                ct);
            if (result.Vectors.Count != batch.Length || result.Dimensions == 0)
            {
                throw new InvalidOperationException("Embedding response did not match the requested batch.");
            }

            var descriptor = new VectorModelDescriptor(model.EmbeddingModelId, IndexVersion, result.Dimensions);
            for (var i = 0; i < batch.Length; i++)
            {
                await vectorIndex.UpsertAsync(batch[i].Id, result.Vectors[i], descriptor, ct);
                indexed++;
            }
        }

        return indexed;
    }

    private async IAsyncEnumerable<(string EventId, ReadOnlyMemory<float> Embedding)> GenerateBatchesAsync(
        DateOnly fromDate,
        DateOnly toDate,
        VectorModelDescriptor descriptor,
        Action onItem,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var page in ReadPagesAsync(fromDate, toDate, ct))
        {
            foreach (var batch in page.Chunk(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                var result = await model.EmbedAsync(
                    new ModelEmbeddingRequest(batch.Select(BuildText).ToArray(), tier, Purpose: "event-index-rebuild"),
                    ct);
                if (result.Dimensions != descriptor.Dimensions)
                {
                    throw new InvalidOperationException("Embedding dimensions changed during rebuild.");
                }

                for (var i = 0; i < batch.Length; i++)
                {
                    onItem();
                    yield return (batch[i].Id, result.Vectors[i]);
                }
            }
        }
    }

    private string IndexVersion =>
        documentStyle.Equals("title-text", StringComparison.OrdinalIgnoreCase)
            ? "1.1-title-text"
            : ModelVersion;

    private string BuildText(ActivityEvent item)
    {
        if (documentStyle.Equals("title-text", StringComparison.OrdinalIgnoreCase))
        {
            var structured = $"title: {item.WindowTitle} | text: {item.Summary ?? item.ExtractedText}";
            return structured.Length <= MaxIndexTextLength ? structured : structured[..MaxIndexTextLength];
        }

        var text = $"{item.AppName} | {item.WindowTitle} | {item.Summary ?? item.ExtractedText}";
        return text.Length <= MaxIndexTextLength ? text : text[..MaxIndexTextLength];
    }
}
