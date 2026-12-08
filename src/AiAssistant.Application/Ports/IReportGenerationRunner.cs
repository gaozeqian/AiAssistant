using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;

namespace AiAssistant.Application.Ports;

public enum ReportGenerationStage
{
    Collecting,
    Summarizing,
    Persisting
}

/// <summary>Best-effort stage observation from the report generator; no report content is included.</summary>
public sealed record ReportGenerationProgress(ReportGenerationStage Stage, int Percent, string Message);

/// <summary>Generates and persists a versioned report; implemented by Summarization, invoked by Scheduler.</summary>
public interface IReportGenerationRunner
{
    Task<ReportGenerationOutcome> GenerateAsync(
        ReportJobRequest request,
        CancellationToken ct,
        IProgress<ReportGenerationProgress>? progress = null);
}
