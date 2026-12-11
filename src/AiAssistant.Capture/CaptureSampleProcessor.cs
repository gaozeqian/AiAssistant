using AiAssistant.Application.Policies;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Capture;

internal enum CaptureSampleOutcome
{
    Persisted,
    SkippedBackfill,
    SkippedBlacklist,
    SkippedSessionPause,
    CoalescedDuplicate,
    Failed
}

/// <summary>
/// Single-sample processing: resume cutoff, privacy blacklist, pHash/window deduplication,
/// best-effort text extraction/enrichment, then encrypted persistence.
/// </summary>
internal sealed class CaptureSampleProcessor(
    ITextExtractor textExtractor,
    IEventRepository eventRepository,
    PrivacyBlacklistPolicy blacklistPolicy,
    CapturePipelineOptions options,
    ILogger<BoundedCaptureCoordinator> logger,
    IEventEnrichmentPipeline? enrichmentPipeline)
{
    private ulong? _lastPersistedPhash;
    private string? _lastPersistedWindowKey;
    private DateTimeOffset _lastPersistedAtUtc = DateTimeOffset.MinValue;

    public async Task<CaptureSampleOutcome> ProcessAsync(
        CapturedSample sample,
        DateTimeOffset resumeCutoffUtc,
        CancellationToken ct)
    {
        if (sample.Timestamp.OccurredAtUtc < resumeCutoffUtc)
        {
            // Do not backfill events from before resume.
            return CaptureSampleOutcome.SkippedBackfill;
        }

        // Sample-level check: also rejects frames whose media contains a blacklisted window that the
        // adapter could not bind to a single app name (Wayland portal composite streams).
        if (blacklistPolicy.IsExcluded(sample))
        {
            return CaptureSampleOutcome.SkippedBlacklist;
        }

        if (blacklistPolicy.IsSessionPaused(sample.AppName))
        {
            return CaptureSampleOutcome.SkippedSessionPause;
        }

        var windowKey = $"{sample.AppName}\u001F{sample.WindowTitle}";
        if (sample.PerceptualHash.HasValue &&
            _lastPersistedPhash.HasValue &&
            string.Equals(windowKey, _lastPersistedWindowKey, StringComparison.Ordinal) &&
            (sample.Timestamp.OccurredAtUtc - _lastPersistedAtUtc) < options.DuplicateCoalesceWindow &&
            PerceptualHash.IsNearDuplicate(sample.PerceptualHash.Value, _lastPersistedPhash.Value))
        {
            return CaptureSampleOutcome.CoalescedDuplicate;
        }

        var extractedText = sample.ExtractedText;
        if (string.IsNullOrWhiteSpace(extractedText) && sample.Source is SourceKind.WindowActivity or SourceKind.ScreenFrame)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(options.TextExtractionTimeout);
                var result = await textExtractor.ExtractAsync(
                    new TextExtractionRequest(sample.NativeWindowHandle, sample.AppName, sample.WindowTitle, sample.RawMediaBytes),
                    timeoutCts.Token);
                extractedText = result.Text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Preprocessing/OCR failure must never block raw event persistence.
                logger.LogDebug("Text extraction degraded with {ExceptionType}; saving raw event.", ex.GetType().Name);
            }
        }

        var domainEvent = new ActivityEvent(
            StableId.NewEventId(sample.Timestamp.OccurredAtUtc),
            sample.Timestamp,
            sample.Source,
            sample.AppName,
            sample.WindowTitle,
            extractedText: extractedText,
            perceptualHash: sample.PerceptualHash,
            metadata: sample.Metadata);

        // The pipeline may replace the screenshot with a masked copy or suppress it entirely when
        // sensitive content cannot be localized. The original bytes are never a fallback.
        var mediaBytes = sample.RawMediaBytes;
        if (enrichmentPipeline is not null)
        {
            try
            {
                var result = await enrichmentPipeline.EnrichWithMediaAsync(
                    new EventProcessingRequest(
                        domainEvent,
                        sample.RawMediaBytes,
                        Audio: null,
                        NativeWindowHandle: sample.NativeWindowHandle),
                    ct);
                domainEvent = result.Event;
                mediaBytes = result.MediaSuppressed ? null : result.ScreenshotPng;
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

        // The pipeline replaced the screenshot (masked) or withheld it. Once persistence finishes,
        // clear the original plaintext buffer instead of leaving it for the GC.
        var originalReplaced = !ReferenceEquals(mediaBytes, sample.RawMediaBytes);
        try
        {
            await eventRepository.AppendWithMediaBatchAsync(
            [
                new EventWithMediaWrite(domainEvent, mediaBytes, sample.MediaKind)
            ], ct);

            _lastPersistedPhash = sample.PerceptualHash;
            _lastPersistedWindowKey = windowKey;
            _lastPersistedAtUtc = sample.Timestamp.OccurredAtUtc;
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
        finally
        {
            if (originalReplaced && sample.RawMediaBytes is { Length: > 0 } original)
            {
                Array.Clear(original);
            }
        }
    }
}
