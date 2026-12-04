using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public interface IModelCapabilityProber
{
    /// <summary>Endpoints with a model name that can actually be probed; zero before any model is configured.</summary>
    int ConfiguredEndpointCount { get; }

    /// <summary>True while a background probe is running.</summary>
    bool IsProbing { get; }

    /// <summary>
    /// Capabilities already measured for the configured endpoints. Never touches the network, so
    /// callers on the UI path can render a snapshot without waiting on a model.
    /// </summary>
    Task<IReadOnlyList<ModelEndpointCapability>> GetCachedAsync(CancellationToken ct);

    /// <summary>
    /// Starts one background probe when the cache is missing or stale for any configured endpoint.
    /// An unusable result counts as stale after a few minutes, so a probe that lost a cold model's
    /// loading race retries on its own instead of reporting "不可用" until the cache expires.
    /// Returns immediately: a cold local model needs seconds per request.
    /// </summary>
    void RequestProbe();

    /// <summary>Probes now and returns the results; used by the CLI and the doctor report.</summary>
    Task<IReadOnlyList<ModelEndpointCapability>> ProbeAllAsync(bool forceRefresh, CancellationToken ct);
}
