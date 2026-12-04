namespace AiAssistant.Core.Configuration;

/// <summary>
/// Shared model-endpoint facts. There is deliberately no default base address or default model name:
/// a fresh installation ships unconfigured and the user picks a runtime (Ollama, LM Studio, vLLM or a
/// cloud API) in the diagnostics page. The loopback constant below is only a placeholder for the
/// internal settings shape of an unconfigured endpoint; it is never written to a file or shown as a
/// value in the UI.
/// </summary>
public static class ModelDefaults
{
    /// <summary>Internal placeholder for an unconfigured endpoint; the UI renders an empty field instead.</summary>
    public const string UnconfiguredPlaceholderBaseUrl = "http://127.0.0.1:11434";

    /// <summary>Model-family marker used for capability detection by explicit comparison.</summary>
    public const string EmbeddingGemmaFamily = "embeddinggemma";

    /// <summary>
    /// Resolve an embedding profile by exact family prefix instead of arbitrary substring sniffing.
    /// </summary>
    public static bool IsEmbeddingGemma(string? model) =>
        model is not null &&
        model.StartsWith(EmbeddingGemmaFamily, StringComparison.OrdinalIgnoreCase);
}
