namespace AiAssistant.Core.Domain;

/// <summary>Where a calendar event came from. Both sources are read-only and local-first.</summary>
public enum CalendarSourceKind
{
    IcsFile = 0,
    CalDav = 1
}

/// <summary>
/// One calendar occurrence stored locally for report context. Recurring events are expanded into
/// individual occurrences with <see cref="RecurrenceId"/> set; the original UID is preserved.
/// </summary>
public sealed record CalendarEvent(
    string Uid,
    CalendarSourceKind Source,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    DateOnly LocalDate,
    string? TimeZoneId,
    string Summary,
    string? Location,
    bool AllDay,
    string? RecurrenceId,
    DateTimeOffset LastSyncedAtUtc)
{
    /// <summary>Stable row key: one occurrence per UID + RECURRENCE-ID.</summary>
    public string Key => string.IsNullOrEmpty(RecurrenceId)
        ? Uid
        : $"{Uid}\u001F{RecurrenceId}";
}
