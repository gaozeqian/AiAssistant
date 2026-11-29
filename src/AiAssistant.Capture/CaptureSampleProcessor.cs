using System.Globalization;
using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Capture;

internal enum CaptureSampleOutcome
{
    Persisted,
    SkippedBlacklist,
    CoalescedDuplicate,
    Failed
}

/// <summary>
/// 已接受样本的黑名单复查、按屏幕去重、限时文本提取与加密持久化。
/// </summary>
internal sealed class CaptureSampleProcessor(
    ITextExtractor textExtractor,
    IEventRepository eventRepository,
    PrivacyBlacklistPolicy blacklistPolicy,
    CapturePipelineOptions options,
    ILogger<BoundedCaptureCoordinator> logger,
    IEventEnrichmentPipeline? enrichmentPipeline,
    Action<OccurredTimestamp> recordTextFailure)
{
    /// <summary>Displays × window titles in flight; far above any real desktop, so eviction is rare.</summary>
    private const int MaxTrackedDisplayKeys = 128;

    private readonly Dictionary<string, (ulong Hash, DateTimeOffset AtUtc)> _recentByDisplay = new(StringComparer.Ordinal);
    private string? _roundId;
    private TimeSpan _roundSpent;
    private Task<ExtractedTextResult>? _activeExtraction;

    public async Task<CaptureSampleOutcome> ProcessAsync(
        CapturedSample sample,
        CancellationToken capturePeriod,
        CancellationToken ct)
    {
        if (blacklistPolicy.IsExcluded(sample.AppName, sample.WindowTitle))
        {
            return CaptureSampleOutcome.SkippedBlacklist;
        }

        var dedupeKey = BuildDedupeKey(sample);
        if (sample.PerceptualHash.HasValue &&
            _recentByDisplay.TryGetValue(dedupeKey, out var previous) &&
            (sample.Timestamp.OccurredAtUtc - previous.AtUtc) < options.DuplicateCoalesceWindow &&
            PerceptualHash.IsNearDuplicate(sample.PerceptualHash.Value, previous.Hash))
        {
            return CaptureSampleOutcome.CoalescedDuplicate;
        }

        var (extractedText, textMetadata) = await ExtractTextAsync(sample, capturePeriod, ct);

        var domainEvent = new ActivityEvent(
            StableId.NewEventId(sample.Timestamp.OccurredAtUtc),
            sample.Timestamp,
            sample.Source,
            sample.AppName,
            sample.WindowTitle,
            extractedText: extractedText,
            perceptualHash: sample.PerceptualHash,
            metadata: MergeMetadata(sample.Metadata, textMetadata));

        if (enrichmentPipeline is not null)
        {
            try
            {
                domainEvent = await enrichmentPipeline.EnrichAsync(
                    new EventProcessingRequest(
                        domainEvent,
                        sample.RawMediaBytes,
                        Audio: null,
                        NativeWindowHandle: sample.NativeWindowHandle),
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Preprocessing is best-effort; the original raw event must still be persisted.
                logger.LogWarning(
                    "Event enrichment degraded with {ExceptionType}; persisting raw event.",
                    ex.GetType().Name);
            }
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            await eventRepository.AppendWithMediaBatchAsync(
            [
                new EventWithMediaWrite(domainEvent, sample.RawMediaBytes, sample.MediaKind)
            ], ct);

            TrackFingerprint(dedupeKey, sample);
            return CaptureSampleOutcome.Persisted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(
                "Failed persisting event of source {SourceKind} due to {ExceptionType}.",
                sample.Source,
                ex.GetType().Name);
            return CaptureSampleOutcome.Failed;
        }
    }

    /// <summary>
    /// Keyed by display and window so interleaved multi-monitor samples keep separate baselines.
    /// A single shared baseline meant the next display overwrote the previous one, so cross-display
    /// comparison never matched and an unchanged secondary monitor was OCR'd again every round.
    /// </summary>
    private static string BuildDedupeKey(CapturedSample sample)
    {
        var displayId = sample.Metadata is not null &&
                        sample.Metadata.TryGetValue(ScreenCaptureMetadata.DisplayId, out var id) &&
                        !string.IsNullOrWhiteSpace(id)
            ? id
            : "-";
        return $"{displayId}\u001F{sample.AppName}\u001F{sample.WindowTitle}";
    }

    private void TrackFingerprint(string dedupeKey, CapturedSample sample)
    {
        if (!sample.PerceptualHash.HasValue)
        {
            return;
        }

        if (!_recentByDisplay.ContainsKey(dedupeKey) && _recentByDisplay.Count >= MaxTrackedDisplayKeys)
        {
            var oldest = _recentByDisplay.MinBy(pair => pair.Value.AtUtc).Key;
            _recentByDisplay.Remove(oldest);
        }

        _recentByDisplay[dedupeKey] = (sample.PerceptualHash.Value, sample.Timestamp.OccurredAtUtc);
    }

    private async Task<(string? Text, IReadOnlyDictionary<string, string>? Metadata)> ExtractTextAsync(
        CapturedSample sample,
        CancellationToken capturePeriod,
        CancellationToken ct)
    {
        var supplied = sample.ExtractedText;
        if (capturePeriod.IsCancellationRequested || !string.IsNullOrWhiteSpace(supplied) ||
            sample.Source is not (SourceKind.WindowActivity or SourceKind.ScreenFrame))
        {
            // 原样保留，不对旧样本补读当前窗口的实时内容。
            return (supplied, null);
        }

        var timeout = ResolveExtractionTimeout(sample.CaptureRoundId);
        if (timeout <= TimeSpan.Zero || _activeExtraction is { IsCompleted: false })
        {
            recordTextFailure(sample.Timestamp);
            return (null, null);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var extractionCts = CancellationTokenSource.CreateLinkedTokenSource(ct, capturePeriod);
        var extractionToken = extractionCts.Token;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct, capturePeriod);
        budgetCts.CancelAfter(timeout);
        _activeExtraction = Task.Run(async () =>
        {
            extractionToken.ThrowIfCancellationRequested();
            return await textExtractor.ExtractAsync(
                new TextExtractionRequest(sample.NativeWindowHandle, sample.AppName, sample.WindowTitle, sample.RawMediaBytes),
                extractionToken);
        });

        try
        {
            var result = await _activeExtraction.WaitAsync(budgetCts.Token);
            if (capturePeriod.IsCancellationRequested)
            {
                return (null, null);
            }

            var method = result.Method switch
            {
                TextExtractionMethod.AccessibilityTree => "accessibility",
                TextExtractionMethod.SystemOcr => "ocr",
                _ => null
            };
            if (method is null)
            {
                return (result.Text, null);
            }

            return (result.Text, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["processing.text_method"] = method,
                ["processing.text_confidence"] = result.Confidence.ToString("F2", CultureInfo.InvariantCulture)
            });
        }
        catch (Exception) when (capturePeriod.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return (null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budgetCts.IsCancellationRequested)
        {
            recordTextFailure(sample.Timestamp);
            logger.LogWarning("Text extraction timed out after {TimeoutMs} ms; saving raw event.", (int)timeout.TotalMilliseconds);
            return (null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            recordTextFailure(sample.Timestamp);
            logger.LogDebug("Text extraction degraded with {ExceptionType}; saving raw event.", ex.GetType().Name);
            return (null, null);
        }
        finally
        {
            ChargeRoundBudget(sample.CaptureRoundId, budgetCts.IsCancellationRequested && !capturePeriod.IsCancellationRequested
                ? timeout > stopwatch.Elapsed ? timeout : stopwatch.Elapsed
                : stopwatch.Elapsed);
            _ = FinishExtractionAsync(_activeExtraction, extractionCts);
        }
    }

    private static async Task FinishExtractionAsync(Task<ExtractedTextResult> extraction, CancellationTokenSource cts)
    {
        try
        {
            await cts.CancelAsync();
        }
        catch (Exception)
        {
            // 主处理路径已结束；适配器的取消回调不能阻塞后续样本。
        }

        try
        {
            await extraction;
        }
        catch (Exception)
        {
            // 观察超时后才结束的任务，不记录原始异常内容。
        }
        finally
        {
            cts.Dispose();
        }
    }

    /// <summary>
    /// Caps the attempt at both the per-sample timeout and whatever is left of the current round's
    /// total budget. A new round resets the spend; a null round id keeps the per-sample timeout only.
    /// </summary>
    private TimeSpan ResolveExtractionTimeout(string? roundId)
    {
        if (roundId is null)
        {
            return options.TextExtractionTimeout;
        }

        if (!string.Equals(roundId, _roundId, StringComparison.Ordinal))
        {
            _roundId = roundId;
            _roundSpent = TimeSpan.Zero;
        }

        var remaining = options.CaptureRoundTextBudget - _roundSpent;
        if (remaining <= TimeSpan.Zero)
        {
            logger.LogDebug(
                "Text extraction skipped for capture round {RoundId}: {SpentMs} ms of {BudgetMs} ms already spent.",
                roundId,
                (int)_roundSpent.TotalMilliseconds,
                (int)options.CaptureRoundTextBudget.TotalMilliseconds);
            return TimeSpan.Zero;
        }

        return remaining < options.TextExtractionTimeout ? remaining : options.TextExtractionTimeout;
    }

    private void ChargeRoundBudget(string? roundId, TimeSpan elapsed)
    {
        if (roundId is not null && string.Equals(roundId, _roundId, StringComparison.Ordinal))
        {
            _roundSpent += elapsed;
        }
    }

    private static IReadOnlyDictionary<string, string>? MergeMetadata(
        IReadOnlyDictionary<string, string>? source,
        IReadOnlyDictionary<string, string>? extra)
    {
        if (extra is null)
        {
            return source;
        }

        var merged = source is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(source, StringComparer.Ordinal);
        foreach (var pair in extra)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }
}
