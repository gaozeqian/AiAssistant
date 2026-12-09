using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Models;

public sealed class EventIndexOptions
{
    public int BatchSize { get; init; } = 100;
    public TimeSpan IdleDelay { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan BusyDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ErrorDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Tier the embeddings are sent to; a public-cloud tier additionally needs consent.</summary>
    public ModelEndpointTier EmbeddingTier { get; init; } = ModelEndpointTier.LocalOffline;
}

/// <summary>
/// Single-consumer backlog worker: indexes events that have no vector row yet, newest first.
/// It is a reconciler rather than a write-path hook, so events captured while the app was closed
/// or while the model was unavailable are picked up on the next pass. It never starts a model call
/// when the gateway reports itself non-operational, and it backs off instead of spinning on errors.
/// </summary>
public sealed class EventIndexWorker : IAsyncDisposable
{
    private readonly IEmbeddingBacklog _backlog;
    private readonly EventEmbeddingIndexer _indexer;
    private readonly IModelGateway _model;
    private readonly EventIndexOptions _options;
    private readonly IPublicCloudConsentAdmin? _publicCloudConsent;
    private readonly IRebuildCheckpointStore? _checkpointStore;
    private readonly ILogger<EventIndexWorker> _logger;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _workerTask;
    private bool _started;

    public EventIndexWorker(
        IEmbeddingBacklog backlog,
        EventEmbeddingIndexer indexer,
        IModelGateway model,
        EventIndexOptions options,
        ILogger<EventIndexWorker> logger,
        IPublicCloudConsentAdmin? publicCloudConsent = null,
        IRebuildCheckpointStore? checkpointStore = null)
    {
        ArgumentNullException.ThrowIfNull(backlog);
        ArgumentNullException.ThrowIfNull(indexer);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _backlog = backlog;
        _indexer = indexer;
        _model = model;
        _options = options;
        _logger = logger;
        _publicCloudConsent = publicCloudConsent;
        _checkpointStore = checkpointStore;
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (_started)
        {
            return Task.CompletedTask;
        }

        _started = true;
        _workerTask = Task.Run(() => RunAsync(_shutdown.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        if (_workerTask is not null)
        {
            try
            {
                await _workerTask;
            }
            catch (OperationCanceledException ex)
            {
                SuppressedExceptionLog.Trace("Models.EventIndexWorker.Dispose", ex);
            }
        }

        _shutdown.Dispose();
    }

    /// <summary>
    /// The embedding payload contains window titles and captured text. A public-cloud tier may only
    /// receive it while the user has granted runtime consent; revoking consent stops the next batch.
    /// </summary>
    private bool IsEmbeddingTierAuthorized() =>
        _options.EmbeddingTier != ModelEndpointTier.PublicCloud ||
        _publicCloudConsent?.IsGranted == true;

    private async Task<bool> HasPendingRebuildAsync(CancellationToken ct)
    {
        if (_checkpointStore is null)
        {
            return false;
        }

        return await _checkpointStore.GetAsync(VectorIndexNames.Primary, ct) is not null ||
               await _checkpointStore.GetAsync(VectorIndexNames.Staging, ct) is not null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_model.Capability.IsOperational || !IsEmbeddingTierAuthorized())
                {
                    await Task.Delay(_options.IdleDelay, ct);
                    continue;
                }

                // A previous run may have been interrupted mid-rebuild. Resume before consuming
                // the backlog, otherwise the unfinished checkpoint would keep re-embedding only
                // the newest slice while older pending events wait behind it.
                var resumed = await _indexer.ResumePendingRebuildAsync(ct);
                if (resumed > 0 || await HasPendingRebuildAsync(ct))
                {
                    await Task.Delay(_options.BusyDelay, ct);
                    continue;
                }

                var batch = new List<ActivityEvent>(_options.BatchSize);
                await foreach (var item in _backlog.QueryUnindexedAsync(_options.BatchSize, ct))
                {
                    batch.Add(item);
                }

                if (batch.Count == 0)
                {
                    await Task.Delay(_options.IdleDelay, ct);
                    continue;
                }

                var indexed = await _indexer.IndexEventsAsync(batch, ct);
                _logger.LogDebug(
                    "Background indexer processed {Indexed}/{Batch} events.",
                    indexed,
                    batch.Count);
                await Task.Delay(indexed == 0 ? _options.IdleDelay : _options.BusyDelay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Background indexer failed with {ExceptionType}; retrying after delay.",
                    ex.GetType().Name);
                try
                {
                    await Task.Delay(_options.ErrorDelay, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
