using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>Versioned encrypted arbitrary-range report repository; appends allocate the next version atomically.</summary>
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
            SELECT {Columns}
            FROM range_reports
            WHERE from_date = $from AND to_date = $to
            ORDER BY version DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$from", Format(fromDate));
        cmd.Parameters.AddWithValue("$to", Format(toDate));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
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
            SELECT {Columns}
            FROM range_reports
            WHERE from_date = $from AND to_date = $to
            ORDER BY version DESC
            LIMIT 100;
            """;
        cmd.Parameters.AddWithValue("$from", Format(fromDate));
        cmd.Parameters.AddWithValue("$to", Format(toDate));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            reports.Add(Read(reader));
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

        int nextVersion;
        await using (var versionCmd = conn.CreateCommand())
        {
            versionCmd.Transaction = tx;
            versionCmd.CommandText = """
                SELECT COALESCE(MAX(version), 0)
                FROM range_reports
                WHERE from_date = $from AND to_date = $to;
                """;
            versionCmd.Parameters.AddWithValue("$from", Format(fromDate));
            versionCmd.Parameters.AddWithValue("$to", Format(toDate));
            nextVersion = Convert.ToInt32(await versionCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) + 1;
        }

        var id = StableId.NewReportId(generatedAtUtc);
        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO range_reports (
                    id, from_date, to_date, version, markdown, payload_json,
                    model_id, trigger_source, generated_at_utc
                ) VALUES (
                    $id, $from, $to, $version, $markdown, $payload,
                    $model, $trigger, $generatedAt
                );
                """;
            insertCmd.Parameters.AddWithValue("$id", id);
            insertCmd.Parameters.AddWithValue("$from", Format(fromDate));
            insertCmd.Parameters.AddWithValue("$to", Format(toDate));
            insertCmd.Parameters.AddWithValue("$version", nextVersion);
            insertCmd.Parameters.AddWithValue("$markdown", markdown);
            insertCmd.Parameters.AddWithValue("$payload", payloadJson);
            insertCmd.Parameters.AddWithValue("$model", modelId);
            insertCmd.Parameters.AddWithValue("$trigger", (int)triggerSource);
            insertCmd.Parameters.AddWithValue("$generatedAt", generatedAtUtc.ToUniversalTime().ToString("O"));
            await insertCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new RangeReportRecord(
            id,
            fromDate,
            toDate,
            nextVersion,
            markdown,
            payloadJson,
            modelId,
            triggerSource,
            generatedAtUtc.ToUniversalTime());
    }

    private const string Columns = """
        id, from_date, to_date, version, markdown, payload_json,
        model_id, trigger_source, generated_at_utc
        """;

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static RangeReportRecord Read(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.GetInt32(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            (ReportTriggerSource)reader.GetInt32(7),
            DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
}
