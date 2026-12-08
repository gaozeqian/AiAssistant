using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>Coarse stage of a persisted report job, shared by the worker and the reports page.</summary>
public enum ReportProgressStage
{
    Queued,
    Collecting,
    Summarizing,
    Persisting,
    Completed,
    Skipped,
    Failed
}

/// <summary>
/// One progress observation for a report job. <see cref="Percent"/> is best-effort and monotonic
/// within a job; <see cref="Error"/> carries the failure reason for a failed job.
/// </summary>
public sealed record ReportProgress(
    string JobId,
    DateOnly TargetDate,
    ReportJobKind Kind,
    ReportTriggerSource TriggerSource,
    ReportJobStatus Status,
    ReportProgressStage Stage,
    string Message,
    int? Percent = null,
    string? Error = null);

/// <summary>
/// Source of report-job progress events. The scheduler raises them on a worker thread; UI
/// subscribers must marshal to their own dispatcher.
/// </summary>
public interface IReportProgressSource
{
    event EventHandler<ReportProgress>? ProgressChanged;
}
