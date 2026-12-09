namespace AiAssistant.Application.Ports;

/// <summary>Coarse stage of a vector-index rebuild, mirroring the report progress contract.</summary>
public enum VectorRebuildStage
{
    Preparing,
    Embedding,
    Committing,
    Completed,
    Failed
}

/// <summary>
/// One progress observation for a vector rebuild. <see cref="Percent"/> is best-effort: the total
/// comes from the previous index size, so newly captured events can push it slightly past 100.
/// </summary>
public sealed record VectorRebuildProgress(
    VectorRebuildStage Stage,
    int Processed,
    string Message,
    int? Percent = null,
    string? Error = null);

/// <summary>Source of vector-rebuild progress events, raised from the indexing worker thread.</summary>
public interface IVectorRebuildProgressSource
{
    event EventHandler<VectorRebuildProgress>? ProgressChanged;
}
