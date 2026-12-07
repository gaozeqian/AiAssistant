using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>
/// Supplies events that have no row in the encrypted vector table yet, newest first.
/// The background indexer uses this instead of a write-path hook so restarts and
/// missed batches are reconciled without coupling capture to the model layer.
/// </summary>
public interface IEmbeddingBacklog
{
    IAsyncEnumerable<ActivityEvent> QueryUnindexedAsync(int limit, CancellationToken ct);
}
