namespace AiAssistant.Application.Ports;

/// <summary>
/// Persistent cursor for a resumable vector rebuild. The cursor is the last event already written;
/// a resumed rebuild asks for events older than it (newest-first paging).
/// </summary>
public sealed record RebuildCheckpoint(
    string ModelId,
    string ModelVersion,
    int Dimensions,
    DateTimeOffset? LastOccurredAtUtc,
    string? LastEventId);

public interface IRebuildCheckpointStore
{
    Task<RebuildCheckpoint?> GetAsync(string indexName, CancellationToken ct);
    Task SaveAsync(string indexName, RebuildCheckpoint checkpoint, CancellationToken ct);
    Task ClearAsync(string indexName, CancellationToken ct);
}
