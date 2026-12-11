namespace AiAssistant.Processing;

/// <summary>
/// Decides whether captured text warrants pixel masking. It reuses the redaction rules so detection
/// and text redaction can never drift apart, and only opts into categories whose false-positive
/// rate is low enough to justify blacking out a screenshot region.
/// </summary>
public static class SensitiveContentDetector
{
    public static IReadOnlyList<SensitiveTextMatch> Detect(string? text) =>
        SensitiveDataRedactor.DetectHighRisk(text);

    public static bool IsHighRisk(string? text) => Detect(text).Count > 0;
}
