using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Capture;

internal sealed class CaptureControlAuditWriter(
    IEventRepository eventRepository,
    IClock clock,
    ILogger<BoundedCaptureCoordinator> logger)
{
    private const int MaxPendingGroups = 64;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, long> _totals = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Reason, DateOnly LocalDate), Gap> _pending = [];
    private ActivityEvent[]? _retryBatch;

    private sealed record Gap(OccurredTimestamp First, OccurredTimestamp Last, long Count);

    public void RecordGap(string reason, OccurredTimestamp timestamp)
    {
        lock (_sync)
        {
            _totals[reason] = _totals.GetValueOrDefault(reason) + 1;
            var key = (reason, timestamp.LocalDate);
            if (_pending.TryGetValue(key, out var gap))
            {
                _pending[key] = new Gap(
                    timestamp.OccurredAtUtc < gap.First.OccurredAtUtc ? timestamp : gap.First,
                    timestamp.OccurredAtUtc > gap.Last.OccurredAtUtc ? timestamp : gap.Last,
                    gap.Count + 1);
            }
            else if (_pending.Count < MaxPendingGroups)
            {
                _pending.Add(key, new Gap(timestamp, timestamp, 1));
            }
        }
    }

    public long GapCount(string reason)
    {
        lock (_sync)
        {
            return _totals.GetValueOrDefault(reason);
        }
    }

    public async Task RunGapWriterAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), clock.TimeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await FlushGapsAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public async Task FlushGapsAsync(CancellationToken ct)
    {
        // 只有一个写入者；已有待重试批次使用原 ID，避免重试生成重复标记。
        if (_retryBatch is not null && !await TryWriteGapBatchAsync(ct))
        {
            return;
        }

        lock (_sync)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            _retryBatch = _pending.Select(pair => CreateGapEvent(pair.Key.Reason, pair.Value)).ToArray();
            _pending.Clear();
        }

        await TryWriteGapBatchAsync(ct);
    }

    private async Task<bool> TryWriteGapBatchAsync(CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            await eventRepository.AppendBatchAsync(_retryBatch!, ct);
            _retryBatch = null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Capture gap markers could not be stored ({ExceptionType}); counters remain available.",
                ex.GetType().Name);
            return false;
        }
    }

    private static ActivityEvent CreateGapEvent(string reason, Gap gap) => new(
        StableId.NewEventId(gap.First.OccurredAtUtc),
        gap.First,
        SourceKind.SystemControl,
        "AiAssistant",
        CaptureGapMetadata.Title,
        privacy: PrivacyLevel.LocalOnly,
        metadata: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CaptureGapMetadata.Reason] = reason,
            [CaptureGapMetadata.Count] = gap.Count.ToString(CultureInfo.InvariantCulture),
            [CaptureGapMetadata.FirstUtc] = gap.First.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture),
            [CaptureGapMetadata.LastUtc] = gap.Last.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture)
        });

    public async Task<bool> PersistAsync(string actionName, OccurredTimestamp timestamp, CancellationToken ct)
    {
        var controlEvent = new ActivityEvent(
            StableId.NewEventId(timestamp.OccurredAtUtc),
            timestamp,
            SourceKind.SystemControl,
            "AiAssistant",
            actionName,
            summary: actionName,
            privacy: PrivacyLevel.LocalOnly);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await eventRepository.AppendBatchAsync([controlEvent], ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Control audit {ControlAction} failed ({ExceptionType}, attempt {Attempt}).",
                    actionName, ex.GetType().Name, attempt);
                if (attempt < 3)
                {
                    await Task.Delay(attempt * 15, ct);
                }
            }
        }

        RecordGap(CaptureGapMetadata.PersistenceFailure, timestamp);
        return false;
    }
}
