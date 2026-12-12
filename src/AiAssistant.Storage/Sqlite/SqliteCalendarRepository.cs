using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Encrypted local calendar occurrences. Exactly one source is active at a time, so each sync
/// replaces the whole table: switching from .ics to CalDAV (or removing a moved event) never leaves
/// stale rows behind.
/// </summary>
public sealed class SqliteCalendarRepository(EncryptedSqliteConnectionFactory connectionFactory)
    : ICalendarRepository
{
    public async Task ReplaceSourceAsync(
        CalendarSourceKind source,
        IReadOnlyList<CalendarEvent> events,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(events);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await using (var delete = conn.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM calendar_occurrences;";
            await delete.ExecuteNonQueryAsync(ct);
        }

        foreach (var item in events)
        {
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT OR REPLACE INTO calendar_occurrences (
                    id, uid, source, starts_at_utc, ends_at_utc, local_date, time_zone_id,
                    summary, location, all_day, recurrence_id, synced_at_utc)
                VALUES (
                    $key, $uid, $source, $start, $end, $date, $zone,
                    $summary, $location, $allDay, $recurrence, $synced);
                """;
            insert.Parameters.AddWithValue("$key", item.Key);
            insert.Parameters.AddWithValue("$uid", item.Uid);
            insert.Parameters.AddWithValue("$source", (int)item.Source);
            insert.Parameters.AddWithValue("$start", item.StartUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$end", item.EndUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$date", item.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$zone", (object?)item.TimeZoneId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$summary", item.Summary);
            insert.Parameters.AddWithValue("$location", (object?)item.Location ?? DBNull.Value);
            insert.Parameters.AddWithValue("$allDay", item.AllDay ? 1 : 0);
            insert.Parameters.AddWithValue("$recurrence", (object?)item.RecurrenceId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$synced", item.LastSyncedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<CalendarEvent>> ListAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        if (toDate < fromDate)
        {
            (fromDate, toDate) = (toDate, fromDate);
        }

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT uid, source, starts_at_utc, ends_at_utc, local_date, time_zone_id,
                   summary, location, all_day, recurrence_id, synced_at_utc
            FROM calendar_occurrences
            WHERE local_date >= $from AND local_date <= $to
            ORDER BY starts_at_utc, summary COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var events = new List<CalendarEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            events.Add(ReadEvent(reader));
        }

        return events;
    }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM calendar_occurrences;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task<DateTimeOffset?> GetLastSyncedAtUtcAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(synced_at_utc) FROM calendar_occurrences;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is string text &&
               DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    public async Task ClearAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM calendar_occurrences;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static CalendarEvent ReadEvent(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            (CalendarSourceKind)reader.GetInt32(1),
            DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            DateOnly.ParseExact(reader.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetInt32(8) != 0,
            reader.IsDBNull(9) ? null : reader.GetString(9),
            DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
}
