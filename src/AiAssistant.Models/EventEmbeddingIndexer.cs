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
    string documentStyle = "default",
    IRebuildCheckpointStore? checkpointStore = null) : IVectorRebuildProgressSource
{
    private const string ModelVersion = "1.0";
    private const int MaxIndexTextLength = 800;
    private const int BatchSize = 24;
    private const int PageSize = 1000;

    public event EventHandler<VectorRebuildProgress>? ProgressChanged;

    public async Task<int> IndexDateAsync(DateOnly localDate, CancellationToken ct)
    {
        var items = await LoadAllAsync(new EventQuery(LocalDate: localDate), ct);
        return await IndexAsync(items, ct);
    }

    /// <summary>Indexes a caller-supplied batch; used by the background backlog worker.</summary>
    public Task<int> IndexEventsAsync(IReadOnlyList<ActivityEvent> items, CancellationToken ct) =>
        IndexAsync(items, ct);

    /// <summary>
    /// Explicit full rebuild (CLI or lazy first index). Uses the live index for the same model,
    /// or a staging table when the model/dimension changed.
    /// </summary>
    public Task<int> RebuildAllAsync(CancellationToken ct) => RebuildCoreAsync(resumeOnly: false, ct);

    /// <summary>
    /// Startup path: resumes an interrupted checkpoint, or rebuilds when the saved vectors still
    /// belong to a different model/document version. Unlike <see cref="RebuildAllAsync"/> it never
    /// re-embeds a matching, complete index just because the app restarted.
    /// </summary>
    public async Task<int> ResumePendingRebuildAsync(CancellationToken ct)
    {
        if (checkpointStore is not null)
        {
            var primary = await checkpointStore.GetAsync(VectorIndexNames.Primary, ct);
            var staging = await checkpointStore.GetAsync(VectorIndexNames.Staging, ct);
            if (primary is not null || staging is not null)
            {
                return await RebuildCoreAsync(resumeOnly: true, ct);
            }
        }

        var metadata = await vectorIndex.GetMetadataAsync(ct);
        if (metadata.ActiveModel is not { } active || metadata.IndexedCount == 0)
        {
            return 0;
        }

        var matchesCurrentModel =
            string.Equals(active.ModelId, model.EmbeddingModelId, StringComparison.Ordinal) &&
            string.Equals(active.ModelVersion, IndexVersion, StringComparison.Ordinal);
        return matchesCurrentModel ? 0 : await RebuildAllAsync(ct);
    }

    private async Task<int> RebuildCoreAsync(bool resumeOnly, CancellationToken ct)
    {
        if (checkpointStore is null)
        {
            return resumeOnly ? 0 : await RebuildAtomicAsync(ct);
        }

        var primaryCheckpoint = await checkpointStore.GetAsync(VectorIndexNames.Primary, ct);
        var stagingCheckpoint = await checkpointStore.GetAsync(VectorIndexNames.Staging, ct);
        if (resumeOnly && primaryCheckpoint is null && stagingCheckpoint is null)
        {
            return 0;
        }

        var newest = await LoadNewestAsync(ct);
        if (newest is null)
        {
            await checkpointStore.ClearAsync(VectorIndexNames.Primary, ct);
            await checkpointStore.ClearAsync(VectorIndexNames.Staging, ct);
            return 0;
        }

        var descriptor = await ResolveDescriptorAsync(newest, ct);
        if (descriptor is null)
        {
            return 0;
        }

        var metadata = await vectorIndex.GetMetadataAsync(ct);
        if (metadata.ActiveModel is { } active && !Matches(active, descriptor))
        {
            if (vectorIndex is IStagedVectorIndex staged)
            {
                // Keep the old complete index queryable while the new model/dimension is built.
                return await RebuildResumableAsync(descriptor, staged, metadata.IndexedCount, ct);
            }

            await checkpointStore.ClearAsync(VectorIndexNames.Primary, ct);
            await checkpointStore.ClearAsync(VectorIndexNames.Staging, ct);
            return await RebuildAtomicAsync(ct);
        }

        // The live index already targets this descriptor; a leftover staging checkpoint (for
        // example after a crash between commit and cleanup) must not trigger rebuild loops.
        await checkpointStore.ClearAsync(VectorIndexNames.Staging, ct);
        if (resumeOnly && primaryCheckpoint is null)
        {
            // Only a stale staging checkpoint was pending; the live index is already complete.
            return 0;
        }

        return await RebuildResumableAsync(descriptor, staged: null, metadata.IndexedCount, ct);
    }

    private async Task<int> RebuildAtomicAsync(CancellationToken ct)
    {
        var all = await LoadAllAsync(new EventQuery(), ct);
        if (all.Count == 0)
        {
            return 0;
        }

        var descriptor = await ResolveDescriptorAsync(all[0], ct);
        if (descriptor is null)
        {
            return 0;
        }

        await vectorIndex.RebuildAsync(
            descriptor,
            token => GenerateBatchesAsync(all, descriptor, token),
            ct);
        return all.Count;
    }

    private async Task<int> RebuildResumableAsync(
        VectorModelDescriptor descriptor,
        IStagedVectorIndex? staged,
        long total,
        CancellationToken ct)
    {
        ProgressChanged?.Invoke(
            this,
            new VectorRebuildProgress(VectorRebuildStage.Preparing, 0, "正在准备向量索引重建…"));
        try
        {
            return await RebuildResumableCoreAsync(descriptor, staged, total, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ProgressChanged?.Invoke(
                this,
                new VectorRebuildProgress(
                    VectorRebuildStage.Failed,
                    0,
                    "向量索引重建失败",
                    Error: ex.Message));
            throw;
        }
    }

    private async Task<int> RebuildResumableCoreAsync(
        VectorModelDescriptor descriptor,
        IStagedVectorIndex? staged,
        long total,
        CancellationToken ct)
    {
        var checkpointName = staged is null ? VectorIndexNames.Primary : VectorIndexNames.Staging;
        var checkpoint = await checkpointStore!.GetAsync(checkpointName, ct);
        if (checkpoint is null || !Matches(checkpoint, descriptor))
        {
            if (staged is not null)
            {
                await staged.BeginStagedRebuildAsync(descriptor, ct);
            }

            checkpoint = new RebuildCheckpoint(
                descriptor.ModelId,
                descriptor.ModelVersion,
                descriptor.Dimensions,
                LastOccurredAtUtc: null,
                LastEventId: null);
            await checkpointStore.SaveAsync(checkpointName, checkpoint, ct);
        }

        var cursor = checkpoint.LastOccurredAtUtc is { } occurred &&
                     !string.IsNullOrEmpty(checkpoint.LastEventId)
            ? new EventCursor(occurred, checkpoint.LastEventId)
            : null;

        var indexed = 0;
        while (true)
        {
            var page = new List<ActivityEvent>(BatchSize);
            await foreach (var item in events.QueryAsync(
                               new EventQuery(Limit: BatchSize, Descending: true, Before: cursor),
                               ct))
            {
                page.Add(item);
            }

            if (page.Count == 0)
            {
                break;
            }

            var result = await model.EmbedAsync(
                new ModelEmbeddingRequest(page.Select(BuildText).ToArray(), tier, Purpose: "event-index-rebuild"),
                ct);
            if (result.Vectors.Count != page.Count || result.Dimensions != descriptor.Dimensions)
            {
                throw new InvalidOperationException("向量响应与重建批次不一致，请检查向量端点。");
            }

            for (var i = 0; i < page.Count; i++)
            {
                if (staged is null)
                {
                    await vectorIndex.UpsertAsync(page[i].Id, result.Vectors[i], descriptor, ct);
                }
                else
                {
                    await staged.UpsertStagedAsync(page[i].Id, result.Vectors[i], descriptor, ct);
                }
            }

            var last = page[^1];
            checkpoint = checkpoint with
            {
                LastOccurredAtUtc = last.Timestamp.OccurredAtUtc,
                LastEventId = last.Id
            };
            await checkpointStore.SaveAsync(checkpointName, checkpoint, ct);
            cursor = new EventCursor(last.Timestamp.OccurredAtUtc, last.Id);
            indexed += page.Count;
            Report(VectorRebuildStage.Embedding, indexed, $"已处理 {indexed} 条", total);
        }

        Report(VectorRebuildStage.Committing, indexed, "正在切换向量索引…", total);
        if (staged is not null)
        {
            await staged.CommitStagedRebuildAsync(ct);
        }

        await checkpointStore.ClearAsync(checkpointName, ct);
        ProgressChanged?.Invoke(
            this,
            new VectorRebuildProgress(
                VectorRebuildStage.Completed,
                indexed,
                $"向量索引已重建（{indexed} 条）",
                Percent: 100));
        return indexed;
    }

    private void Report(VectorRebuildStage stage, int processed, string message, long total)
    {
        var percent = total > 0
            ? (int?)Math.Clamp(processed * 100L / total, 0, 99)
            : null;
        ProgressChanged?.Invoke(this, new VectorRebuildProgress(stage, processed, message, percent));
    }

    private async Task<VectorModelDescriptor?> ResolveDescriptorAsync(ActivityEvent item, CancellationToken ct)
    {
        var first = await model.EmbedAsync(
            new ModelEmbeddingRequest([BuildText(item)], tier, Purpose: "event-index"),
            ct);
        return first.Vectors.Count == 0 || first.Dimensions == 0
            ? null
            : new VectorModelDescriptor(model.EmbeddingModelId, IndexVersion, first.Dimensions);
    }

    private async Task<ActivityEvent?> LoadNewestAsync(CancellationToken ct)
    {
        await foreach (var item in events.QueryAsync(
                           new EventQuery(Limit: 1, Descending: true),
                           ct))
        {
            return item;
        }

        return null;
    }

    private static bool Matches(VectorModelDescriptor active, VectorModelDescriptor target) =>
        active.Dimensions == target.Dimensions &&
        string.Equals(active.ModelId, target.ModelId, StringComparison.Ordinal) &&
        string.Equals(active.ModelVersion, target.ModelVersion, StringComparison.Ordinal);

    private static bool Matches(RebuildCheckpoint checkpoint, VectorModelDescriptor target) =>
        checkpoint.Dimensions == target.Dimensions &&
        string.Equals(checkpoint.ModelId, target.ModelId, StringComparison.Ordinal) &&
        string.Equals(checkpoint.ModelVersion, target.ModelVersion, StringComparison.Ordinal);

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
                throw new InvalidOperationException("向量响应与请求批次不一致，请检查向量端点。");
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
                throw new InvalidOperationException("重建过程中向量维度发生变化，请重新选择向量模型。");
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
