using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>Versioned encrypted daily report repository backed by the unified reports table.</summary>
public sealed class SqliteReportRepository(EncryptedSqliteConnectionFactory connectionFactory) : IReportRepository
{
    public async Task<DailyReport?> GetLatestAsync(DateOnly localDate, CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SqliteReportStore.Columns}
            FROM reports
            WHERE kind = {SqliteReportStore.DailyKind}
              AND period_start = $date AND period_end = $date
            ORDER BY version DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$date", SqliteReportStore.Format(localDate));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? SqliteReportStore.ReadDaily(reader) : null;
    }

    public async Task<IReadOnlyList<DailyReport>> ListVersionsAsync(DateOnly localDate, CancellationToken ct)
    {
        var reports = new List<DailyReport>();
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SqliteReportStore.Columns}
            FROM reports
            WHERE kind = {SqliteReportStore.DailyKind}
              AND period_start = $date AND period_end = $date
            ORDER BY version DESC
            LIMIT 100;
            """;
        cmd.Parameters.AddWithValue("$date", SqliteReportStore.Format(localDate));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            reports.Add(SqliteReportStore.ReadDaily(reader));
        }

        return reports;
    }

    public async Task<DailyReport> AppendAsync(
        DateOnly localDate,
        string markdown,
        string statsJson,
        string modelId,
        ModelEndpointTier endpointTier,
        bool redactionApplied,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markdown);
        ArgumentException.ThrowIfNullOrWhiteSpace(statsJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        var (id, version) = await SqliteReportStore.InsertAsync(
            conn,
            tx,
            SqliteReportStore.DailyKind,
            localDate,
            localDate,
            markdown,
            statsJson,
            modelId,
            (int)endpointTier,
            redactionApplied,
            triggerSource,
            generatedAtUtc,
            ReportReviewState.Draft,
            ct);
        await tx.CommitAsync(ct);

        return new DailyReport(
            id,
            localDate,
            version,
            markdown,
            statsJson,
            modelId,
            endpointTier,
            redactionApplied,
            triggerSource,
            generatedAtUtc.ToUniversalTime())
        {
            ReviewState = ReportReviewState.Draft
        };
    }

    public async Task<bool> SetReviewStateAsync(
        string reportId,
        ReportReviewState state,
        DateTimeOffset? confirmedAtUtc,
        string? note,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE reports
            SET review_state = $state,
                confirmed_at_utc = $confirmedAt,
                review_note = $note
            WHERE id = $id AND kind = 0;
            """;
        cmd.Parameters.AddWithValue("$state", (int)state);
        cmd.Parameters.AddWithValue("$confirmedAt", (object?)confirmedAtUtc?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", reportId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> SetReviewNoteAsync(string reportId, string? note, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reportId);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE reports SET review_note = $note WHERE id = $id AND kind = 0;";
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", reportId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<DateTimeOffset?> GetFirstGeneratedAtUtcAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MIN(generated_at_utc) FROM reports WHERE kind = 0;";
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is string text && !string.IsNullOrWhiteSpace(text)
            ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : null;
    }
}
