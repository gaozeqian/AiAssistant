using AiAssistant.Core.Domain;

namespace AiAssistant.Models;

/// <summary>
/// Single mapping from the user-facing thinking switch onto the OpenAI-compatible
/// <c>reasoning_effort</c> field, shared by the backend and the capability prober so both agree.
/// Thinking models otherwise spend the output budget on reasoning and return empty content.
/// The value is sent to loopback and intranet runtimes (operator-controlled, self-hosted, e.g.
/// Ollama/vLLM). Public-cloud endpoints are left untouched: cloud providers reject unknown
/// parameters with HTTP 400 and may reason by default.
/// </summary>
internal static class ReasoningEffortPolicy
{
    public static string? Resolve(
        bool think,
        string? thinkingLevel,
        Uri baseAddress,
        ModelEndpointTier tier)
    {
        if (think)
        {
            return string.IsNullOrWhiteSpace(thinkingLevel) ? "high" : thinkingLevel;
        }

        var selfHosted = baseAddress.IsLoopback || tier == ModelEndpointTier.CorporateIntranet;
        return selfHosted ? "none" : null;
    }
}
