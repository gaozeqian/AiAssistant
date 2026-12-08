namespace AiAssistant.Application.Ports;

/// <summary>
/// Result of testing draft endpoint values before they are saved. <see cref="Message"/> is already
/// user-facing Chinese; callers can show it verbatim.
/// </summary>
public sealed record ModelConnectionTestResult(
    bool ChatAvailable,
    bool EmbeddingsAvailable,
    IReadOnlyList<string> InstalledModels,
    string Message,
    bool BlockedByPublicCloudConsent = false,
    long ElapsedMilliseconds = 0);

/// <summary>
/// Tests the endpoint values currently in the settings form, without persisting them. It performs a
/// tiny chat completion (and an optional embedding request) so a 404 on <c>/v1/models</c> alone does
/// not reject a working OpenAI-compatible runtime.
/// </summary>
public interface IModelConnectionTester
{
    Task<ModelConnectionTestResult> TestAsync(ModelConfigurationView candidate, CancellationToken ct = default);
}
