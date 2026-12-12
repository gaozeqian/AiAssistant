using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>Versioned encrypted weekly report repository backed by the unified reports table.</summary>
public sealed class SqliteWeeklyReportRepository(EncryptedSqliteConnectionFactory connectionFactory)
    : IWeeklyReportRepository
{
    public async Task<WeeklyReport?> GetLatestAsync(DateOnly weekStart, CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SqliteReportStore.Columns}
            FROM reports
            WHERE kind = {SqliteReportStore.WeeklyKind} AND period_start = $week
            ORDER BY version DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$week", SqliteReportStore.Format(weekStart));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? SqliteReportStore.ReadWeekly(reader) : null;
    }

    public async Task<IReadOnlyList<WeeklyReport>> ListVersionsAsync(DateOnly weekStart, CancellationToken ct)
    {
        var reports = new List<WeeklyReport>();
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {SqliteReportStore.Columns}
            FROM reports
            WHERE kind = {SqliteReportStore.WeeklyKind} AND period_start = $week
            ORDER BY version DESC
            LIMIT 100;
            """;
        cmd.Parameters.AddWithValue("$week", SqliteReportStore.Format(weekStart));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            reports.Add(SqliteReportStore.ReadWeekly(reader));
        }

        return reports;
    }

    public async Task<WeeklyReport> AppendAsync(
        DateOnly weekStart,
        DateOnly weekEnd,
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
            SqliteReportStore.WeeklyKind,
            weekStart,
            weekEnd,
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

        return new WeeklyReport(
            id,
            weekStart,
            weekEnd,
            version,
            markdown,
            payloadJson,
            modelId,
            triggerSource,
            generatedAtUtc.ToUniversalTime());
    }
}
