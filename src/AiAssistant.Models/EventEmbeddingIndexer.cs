using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;

namespace AiAssistant.Models;

/// <summary>
/// Embeds captured events through the model gateway and writes versioned vectors through IVectorIndex.
/// No model call is made during construction; the background worker, explicit date command, or rebuild
/// command drives indexing.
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
    private const int PageSize = 1000;

    public async Task<int> IndexDateAsync(DateOnly localDate, CancellationToken ct)
    {
        var items = await LoadAllAsync(new EventQuery(LocalDate: localDate), ct);
        return await IndexAsync(items, ct);
    }

    /// <summary>Indexes a caller-supplied batch; used by the background backlog worker.</summary>
    public Task<int> IndexEventsAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) =>
        IndexAsync(items, ct);

    public async Task<int> RebuildAllAsync(CancellationToken ct)
    {
        var all = await LoadAllAsync(new EventQuery(), ct);

        if (all.Count == 0)
        {
            return 0;
        }

        var first = await model.EmbedAsync(
            new ModelEmbeddingRequest([BuildText(all[0])], tier, Purpose: "event-index"),
            ct);
        if (first.Vectors.Count == 0 || first.Dimensions == 0)
        {
            return 0;
        }

        var descriptor = new VectorModelDescriptor(model.EmbeddingModelId, IndexVersion, first.Dimensions);
        await vectorIndex.RebuildAsync(
            descriptor,
            token => GenerateBatchesAsync(all, descriptor, token),
            ct);
        return all.Count;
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

    private async Task<List<ActivityEvent>> LoadAllAsync(EventQuery baseQuery, CancellationToken ct)
    {
        var all = new List<ActivityEvent>();
        EventCursor? cursor = null;
        while (true)
        {
            var page = new List<ActivityEvent>(PageSize);
            var query = baseQuery with
            {
                Limit = PageSize,
                Descending = true,
                Before = cursor
            };
            await foreach (var item in events.QueryAsync(query, ct))
            {
                page.Add(item);
            }

            if (page.Count == 0)
            {
                break;
            }

            all.AddRange(page);
            if (page.Count < PageSize)
            {
                break;
            }

            var last = page[^1];
            cursor = new EventCursor(last.Timestamp.OccurredAtUtc, last.Id);
        }

        return all;
    }

    private async IAsyncEnumerable<(string EventId, ReadOnlyMemory<float> Embedding)> GenerateBatchesAsync(
        List<ActivityEvent> items,
        VectorModelDescriptor descriptor,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var batch in items.Chunk(BatchSize))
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
                yield return (batch[i].Id, result.Vectors[i]);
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
