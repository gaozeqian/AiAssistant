namespace AiAssistant.Application.Ports;

/// <summary>One loopback OpenAI-compatible runtime discovered on the standard local ports.</summary>
public sealed record LocalRuntimeInfo(
    string Name,
    string BaseUrl,
    IReadOnlyList<string> Models);

/// <summary>
/// Local-only setup advice. It deliberately does not download models or write configuration; the
/// wizard fills the form and the user still has to test/save it.
/// </summary>
public sealed record LocalModelAdvice(
    long AvailableMemoryBytes,
    int LogicalCores,
    long DataDiskFreeBytes,
    IReadOnlyList<LocalRuntimeInfo> Runtimes,
    string RecommendedModelHint,
    string Rationale);

public interface ILocalModelAdvisor
{
    Task<LocalModelAdvice> AdviseAsync(CancellationToken ct = default);
}
