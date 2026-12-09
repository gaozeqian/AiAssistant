using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

/// <summary>One visible activity row backing a meeting slice; IDs are the same stable event IDs used by the timeline.</summary>
public sealed record MeetingEvidence(
    string EventId,
    DateTimeOffset OccurredAtUtc,
    DateOnly LocalDate,
    SourceKind Source,
    string AppName,
    string WindowTitle,
    string? Text,
    bool HasMedia);

/// <summary>
/// A meeting inferred from existing events on one local date. Slices are derived on demand rather
/// than persisted, so deleting events immediately removes them and no summary can outlive its evidence.
/// </summary>
public sealed record MeetingSlice(
    string Id,
    DateOnly LocalDate,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset EndedAtUtc,
    string Title,
    IReadOnlyList<string> Apps,
    bool IsManual,
    IReadOnlyList<string> DetectionReasons,
    IReadOnlyList<MeetingEvidence> Evidence,
    IReadOnlyList<MeetingEvidence> Transcripts)
{
    public TimeSpan Duration => EndedAtUtc > StartedAtUtc ? EndedAtUtc - StartedAtUtc : TimeSpan.Zero;
}

/// <summary>One cited conclusion. Every point carries the evidence rows its [E#] tokens resolved to.</summary>
public sealed record MeetingSummaryPoint(string Text, IReadOnlyList<MeetingEvidence> Evidence);

/// <summary>
/// Model output with citations already validated. <see cref="Degraded"/> means no trustworthy
/// summary was produced (no model, model failure or an uncited answer); the slice and transcript stay visible.
/// </summary>
public sealed record MeetingSummary(
    string MeetingId,
    string ModelId,
    bool Degraded,
    string? DegradedReason,
    IReadOnlyList<MeetingSummaryPoint> Points);

/// <summary>Lists derived meeting slices and generates an evidence-linked summary on demand.</summary>
public interface IMeetingReviewService
{
    /// <summary>Whether a configured model can be used for summaries right now.</summary>
    bool CanSummarize { get; }

    Task<IReadOnlyList<MeetingSlice>> ListMeetingsAsync(DateOnly localDate, CancellationToken ct = default);

    Task<MeetingSummary> SummarizeAsync(MeetingSlice meeting, CancellationToken ct = default);
}
