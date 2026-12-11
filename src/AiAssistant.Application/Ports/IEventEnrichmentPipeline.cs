using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public interface IEventEnrichmentPipeline
{
    Task<ActivityEvent> EnrichAsync(EventProcessingRequest request, CancellationToken ct);

    /// <summary>
    /// Enrichment plus the screenshot that should actually be persisted. A pipeline may replace the
    /// bytes (sensitive regions masked) or suppress media entirely. The default keeps the original
    /// behavior so existing implementations and fakes remain valid.
    /// </summary>
    async Task<EventEnrichmentResult> EnrichWithMediaAsync(EventProcessingRequest request, CancellationToken ct)
    {
        var enriched = await EnrichAsync(request, ct);
        return new EventEnrichmentResult(enriched, request.ScreenshotPng, MediaSuppressed: false);
    }
}

public sealed record EventEnrichmentResult(
    ActivityEvent Event,
    byte[]? ScreenshotPng,
    bool MediaSuppressed);
