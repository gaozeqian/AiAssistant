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
    private readonly List<string> _roundDisplays = [];
    private string? _roundId;
    private TimeSpan _roundSpent;
    private int _previousRoundDisplayCount = 1;
    private int _roundRotation;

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

        var (extractedText, textMetadata) = await ExtractTextAsync(sample, DisplayIdOf(sample), capturePeriod, ct);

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
    private static string BuildDedupeKey(CapturedSample sample) =>
        $"{DisplayIdOf(sample)}\u001F{sample.AppName}\u001F{sample.WindowTitle}";

    /// <summary>Stable per-display identity; samples without one share the "-" bucket.</summary>
    private static string DisplayIdOf(CapturedSample sample) =>
        sample.Metadata is not null &&
        sample.Metadata.TryGetValue(ScreenCaptureMetadata.DisplayId, out var id) &&
        !string.IsNullOrWhiteSpace(id)
            ? id
            : "-";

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
        string displayId,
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

        var slot = ResolveExtractionSlot(sample.CaptureRoundId, displayId);
        if (slot.RotationSkipped)
        {
            // 轮转让出的这一屏本轮不提取。这是设计内的取舍（下一轮就轮到它），
            // 不能计入提取失败缺口，否则多屏用户会长期看到一个假的失败数字。
            return (null, null);
        }

        if (slot.Timeout <= TimeSpan.Zero)
        {
            recordTextFailure(sample.Timestamp);
            return (null, null);
        }

        var timeout = slot.Timeout;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var extractionCts = CancellationTokenSource.CreateLinkedTokenSource(ct, capturePeriod);
        var extractionToken = extractionCts.Token;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct, capturePeriod);
        budgetCts.CancelAfter(timeout);
        // 不做采集侧单飞：OCR 适配器自己用信号量串行进入原生模型（RapidOcrTextRecognizer._gate），
        // 这里再拦一次只会让"上一帧超时但仍在跑"变成"后续帧连尝试都没有"，正文白白丢掉。
        var extraction = Task.Run(async () =>
        {
            extractionToken.ThrowIfCancellationRequested();
            return await textExtractor.ExtractAsync(
                new TextExtractionRequest(sample.NativeWindowHandle, sample.AppName, sample.WindowTitle, sample.RawMediaBytes),
                extractionToken);
        });

        try
        {
            var result = await extraction.WaitAsync(budgetCts.Token);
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
            _ = FinishExtractionAsync(extraction, extractionCts);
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
    /// Caps the attempt at the per-sample timeout and at what is left of the round budget, and rotates
    /// the starting display each round.
    /// </summary>
    /// <remarks>
    /// Displays arrive in a fixed adapter order, so a plain first-come budget always starved the last
    /// one. When the round can afford fewer attempts than there are displays
    /// (<c>budget / per-sample timeout</c>), the window of served displays slides by one each round,
    /// so every display is served within a few rounds instead of the tail never being served.
    /// The window is sized from the previous round's display count, so plugging or unplugging a monitor
    /// converges on the next round and a single-display setup never skips. A null round id keeps the
    /// per-sample timeout.
    /// </remarks>
    private ExtractionSlot ResolveExtractionSlot(string? roundId, string displayId)
    {
        if (roundId is null)
        {
            return new ExtractionSlot(options.TextExtractionTimeout, RotationSkipped: false);
        }

        if (!string.Equals(roundId, _roundId, StringComparison.Ordinal))
        {
            // 上一轮的显示器数是对本轮最可靠的估计：插拔显示器下一轮就会收敛。
            _previousRoundDisplayCount = Math.Max(1, _roundDisplays.Count);
            _roundId = roundId;
            _roundSpent = TimeSpan.Zero;
            _roundDisplays.Clear();
            _roundRotation++;
        }

        var position = _roundDisplays.IndexOf(displayId);
        if (position < 0)
        {
            _roundDisplays.Add(displayId);
            position = _roundDisplays.Count - 1;
        }

        var expected = Math.Max(1, _previousRoundDisplayCount);
        var capacity = Math.Max(1, (int)(options.CaptureRoundTextBudget.Ticks /
                                         Math.Max(1, options.TextExtractionTimeout.Ticks)));
        // 本轮第一块屏永远服务：显示器被拔掉后 expected 还停留在旧值，若连唯一出现的屏也让位，
        // 这一轮会完全没有正文。轮转只作用于其后的显示器。
        if (capacity < expected && _roundDisplays.Count > 1)
        {
            var rank = ((position - _roundRotation) % expected + expected) % expected;
            if (rank >= capacity)
            {
                logger.LogDebug(
                    "Text extraction rotated past display {DisplayId} in capture round {RoundId}: rank {Rank} outside capacity {Capacity} of {Expected} display(s).",
                    displayId,
                    roundId,
                    rank,
                    capacity,
                    expected);
                return new ExtractionSlot(TimeSpan.Zero, RotationSkipped: true);
            }
        }

        var remaining = options.CaptureRoundTextBudget - _roundSpent;
        if (remaining <= TimeSpan.Zero)
        {
            logger.LogDebug(
                "Text extraction skipped for capture round {RoundId} display {DisplayId}: {SpentMs} ms of {BudgetMs} ms already spent.",
                roundId,
                displayId,
                (int)_roundSpent.TotalMilliseconds,
                (int)options.CaptureRoundTextBudget.TotalMilliseconds);
            return new ExtractionSlot(TimeSpan.Zero, RotationSkipped: false);
        }

        var timeout = remaining < options.TextExtractionTimeout ? remaining : options.TextExtractionTimeout;
        return new ExtractionSlot(timeout, RotationSkipped: false);
    }

    /// <summary>How long this sample may spend on extraction, and whether the skip was the deliberate rotation.</summary>
    private readonly record struct ExtractionSlot(TimeSpan Timeout, bool RotationSkipped);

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
