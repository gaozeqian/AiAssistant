using AiAssistant.Core.Domain;

namespace AiAssistant.Application.Ports;

public sealed record CalendarSyncRange(DateOnly FromDate, DateOnly ToDate);

/// <summary>Local, read-only calendar storage. Sources replace their own rows on each sync.</summary>
public interface ICalendarRepository
{
    Task ReplaceSourceAsync(
        CalendarSourceKind source,
        IReadOnlyList<CalendarEvent> events,
        CancellationToken ct);

    Task<IReadOnlyList<CalendarEvent>> ListAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct);

    Task<int> CountAsync(CancellationToken ct);

    Task<DateTimeOffset?> GetLastSyncedAtUtcAsync(CancellationToken ct);

    Task ClearAsync(CancellationToken ct);
}

public sealed record CalendarSyncStatus(
    CalendarSourceKind? Source,
    int EventCount,
    DateTimeOffset? LastSyncedAtUtc);

public sealed record CalendarSyncResult(
    bool Success,
    string Message,
    int EventCount,
    int UnsupportedRecurrenceCount,
    DateTimeOffset? SyncedAtUtc);

/// <summary>
/// Pulls the configured calendar source into the local table. Sync is manual or scheduled; report
/// generation never performs network access.
/// </summary>
public interface ICalendarSyncService
{
    Task<CalendarSyncResult> SyncAsync(CancellationToken ct = default);

    Task<CalendarSyncStatus> GetStatusAsync(CancellationToken ct = default);

    /// <summary>Drops all locally stored occurrences (source disabled or identity changed).</summary>
    Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>Write-only credential administration for CalDAV Basic auth.</summary>
public interface ICalendarCredentialAdmin
{
    Task<bool> HasPasswordAsync(CancellationToken ct = default);

    /// <summary>Only the sync service reads the stored value; the settings UI only asks whether one exists.</summary>
    Task<string?> GetPasswordAsync(CancellationToken ct = default);

    Task SetPasswordAsync(string password, CancellationToken ct = default);

    Task<bool> DeletePasswordAsync(CancellationToken ct = default);
}

/// <summary>One calendar entry projected into the report's local-time presentation.</summary>
public sealed record CalendarContextEntry(
    DateOnly Date,
    TimeOnly? StartLocal,
    TimeOnly? EndLocal,
    string Summary,
    string? Location,
    bool AllDay);

public interface ICalendarContextProvider
{
    Task<IReadOnlyList<CalendarContextEntry>> GetAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default);
}
