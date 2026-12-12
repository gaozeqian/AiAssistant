using AiAssistant.Core.Configuration;
using AiAssistant.Core.Domain;

namespace AiAssistant.Models;

/// <summary>
/// Endpoint settings for one model role. Every runtime is reached over the OpenAI-compatible
/// HTTP API, so there is no provider switch: Ollama, LM Studio, vLLM and cloud vendors are
/// distinguished only by base address, model name and key.
/// </summary>
public sealed class ModelGatewayOptions
{
    /// <summary>
    /// Placeholder address for the rare caller that builds options without an endpoint. The
    /// composition root always sets the address explicitly, and the UI shows an empty field for an
    /// unconfigured installation, so this is never presented as a suggested value.
    /// </summary>
    public Uri BaseAddress { get; init; } = new(ModelDefaults.UnconfiguredPlaceholderBaseUrl);

    /// <summary>
    /// Placement of the endpoint. Loopback and intranet runtimes are operator-controlled and get
    /// the thinking switch translated to <c>reasoning_effort</c>; public-cloud endpoints do not.
    /// </summary>
    public ModelEndpointTier Tier { get; init; } = ModelEndpointTier.LocalOffline;

    /// <summary>No built-in default: a model nobody chose must not be reported as configured.</summary>
    public string ChatModel { get; init; } = string.Empty;

    /// <summary>
    /// Whether the chat model may reason before answering. Translated to the OpenAI-compatible
    /// <c>reasoning_effort</c> field; off keeps thinking models from spending the output budget
    /// on reasoning and returning empty content.
    /// </summary>
    public bool Think { get; init; }

    /// <summary>Optional reasoning effort (<c>low</c>/<c>medium</c>/<c>high</c>); ignored when <see cref="Think"/> is false.</summary>
    public string? ThinkingLevel { get; init; }

    /// <summary>No built-in default, matching <see cref="ChatModel"/>.</summary>
    public string EmbeddingModel { get; init; } = string.Empty;
    public string? ApiKey { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public bool AllowRemoteEndpoint { get; init; }

    public bool IsEndpointPermitted =>
        AllowRemoteEndpoint || (BaseAddress.IsLoopback && BaseAddress.Scheme is "http" or "https");

    public static ModelGatewayOptions FromEnvironment()
    {
        var baseUrl = Environment.GetEnvironmentVariable(EnvironmentNames.ModelBaseUrl);
        var chatModel = Environment.GetEnvironmentVariable(EnvironmentNames.ChatModel) ?? string.Empty;
        var embeddingModel = Environment.GetEnvironmentVariable(EnvironmentNames.EmbeddingModel) ?? string.Empty;

        return new ModelGatewayOptions
        {
            BaseAddress = Uri.TryCreate(string.IsNullOrWhiteSpace(baseUrl) ? ModelDefaults.UnconfiguredPlaceholderBaseUrl : baseUrl, UriKind.Absolute, out var uri)
                ? uri
                : new Uri(ModelDefaults.UnconfiguredPlaceholderBaseUrl),
            ChatModel = chatModel,
            EmbeddingModel = embeddingModel,
            Think = string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentNames.ModelThink),
                "true",
                StringComparison.OrdinalIgnoreCase),
            ThinkingLevel = Environment.GetEnvironmentVariable(EnvironmentNames.ModelThinkingLevel),
            ApiKey = Environment.GetEnvironmentVariable(EnvironmentNames.ModelApiKey),
            AllowRemoteEndpoint = string.Equals(
                Environment.GetEnvironmentVariable(EnvironmentNames.ModelAllowRemote),
                "true",
                StringComparison.OrdinalIgnoreCase)
        };
    }
}
