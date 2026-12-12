using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>Versioned encrypted arbitrary-range report repository backed by the unified reports table.</summary>
public sealed class SqliteRangeReportRepository(EncryptedSqliteConnectionFactory connectionFactory)
    : IRangeReportRepository
{
    public async Task<RangeReportRecord?> GetLatestAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SqliteReportStore.Columns}
            FROM reports
            WHERE kind = {SqliteReportStore.RangeKind}
              AND period_start = $from AND period_end = $to
            ORDER BY version DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$from", SqliteReportStore.Format(fromDate));
        cmd.Parameters.AddWithValue("$to", SqliteReportStore.Format(toDate));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? SqliteReportStore.ReadRange(reader) : null;
    }

    public async Task<IReadOnlyList<RangeReportRecord>> ListVersionsAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        var reports = new List<RangeReportRecord>();
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SqliteReportStore.Columns}
            FROM reports
            WHERE kind = {SqliteReportStore.RangeKind}
              AND period_start = $from AND period_end = $to
            ORDER BY version DESC
            LIMIT 100;
            """;
        cmd.Parameters.AddWithValue("$from", SqliteReportStore.Format(fromDate));
        cmd.Parameters.AddWithValue("$to", SqliteReportStore.Format(toDate));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            reports.Add(SqliteReportStore.ReadRange(reader));
        }

        return reports;
    }

    public async Task<RangeReportRecord> AppendAsync(
        DateOnly fromDate,
        DateOnly toDate,
        string markdown,
        string payloadJson,
        string modelId,
        ReportTriggerSource triggerSource,
        DateTimeOffset generatedAtUtc,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markdown);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        var (id, version) = await SqliteReportStore.InsertAsync(
            conn,
            tx,
            SqliteReportStore.RangeKind,
            fromDate,
            toDate,
            markdown,
            payloadJson,
            modelId,
            endpointTier: null,
            redactionApplied: null,
            triggerSource,
            generatedAtUtc,
            reviewState: null,
            ct);
        await tx.CommitAsync(ct);

        return new RangeReportRecord(
            id,
            fromDate,
            toDate,
            version,
            markdown,
            payloadJson,
            modelId,
            triggerSource,
            generatedAtUtc.ToUniversalTime());
    }
}
