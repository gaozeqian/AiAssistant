using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Optional vector-index capability: build a new model/dimension into a staging table while the
/// live index keeps serving queries, then swap in one short transaction. Callers must still keep
/// their own resumable checkpoint; staging only isolates the uncommitted rows.
/// </summary>
public interface IStagedVectorIndex
{
    /// <summary>Clears any previous staging rows and records the target model. Does not touch the live index.</summary>
    Task BeginStagedRebuildAsync(VectorModelDescriptor targetModel, CancellationToken ct);

    Task UpsertStagedAsync(
        string eventId,
        ReadOnlyMemory<float> embedding,
        VectorModelDescriptor model,
        CancellationToken ct);

    /// <summary>Atomically replaces the live vectors with the staged set and drops derived vec0 rows.</summary>
    Task CommitStagedRebuildAsync(CancellationToken ct);
}
