namespace AiAssistant.Core.ValueObjects;

/// <summary>
/// Metadata keys written on a timeline-merged event. They make the derived row auditable and let
/// the repository verify that an undo really targets a merge before deleting anything.
/// </summary>
public static class EventMergeMetadata
{
    public const string VersionKey = "merge.version";
    public const string SourceIdsKey = "merge.source_ids";
    public const string SourceCountKey = "merge.source_count";
    public const string SpanSecondsKey = "merge.span_seconds";
    public const string CurrentVersion = "1";
}
