namespace AiAssistant.Application.Ports;

/// <summary>
/// Optional maintenance capability of an event store that keeps a full-text search index. The index
/// is filled on write; this rebuilds it for rows that predate the index (a database upgraded from an
/// older schema). Callers should run it in the background: it is bounded per batch but proportional to
/// the number of stored events.
/// </summary>
public interface ISearchIndexMaintenance
{
    /// <summary>Rebuilds the index when it lags behind the event table. Returns the number of indexed rows.</summary>
    Task<int> RebuildSearchIndexAsync(CancellationToken ct);
}
