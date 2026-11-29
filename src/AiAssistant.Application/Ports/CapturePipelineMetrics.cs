namespace AiAssistant.Application.Ports;

public sealed record CapturePipelineMetrics(
    bool IsPaused,
    int QueuedDataItems,
    long PersistedEvents,
    long CoalescedDuplicateFrames,
    long DroppedByBlacklist,
    long DroppedByOverload,
    long ControlCommandsProcessed,
    long FailedPersistence = 0,
    long DroppedByShutdown = 0,
    long FailedSources = 0,
    long FailedTextExtraction = 0,
    long UnconfirmedAtShutdown = 0,
    long DroppedByPauseTransition = 0);

public static class CaptureGapMetadata
{
    public const string Title = "CaptureGap";
    public const string Reason = "capture.gap.reason";
    public const string Count = "capture.gap.count";
    public const string FirstUtc = "capture.gap.first_utc";
    public const string LastUtc = "capture.gap.last_utc";

    public const string Overload = "overload";
    public const string Shutdown = "shutdown";
    public const string PersistenceFailure = "persistence_failure";
    public const string SourceFailure = "source_failure";
    public const string TextExtractionFailure = "text_extraction_failure";
    public const string ShutdownUnconfirmed = "shutdown_unconfirmed";
}
