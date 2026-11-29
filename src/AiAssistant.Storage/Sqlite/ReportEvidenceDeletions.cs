using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

internal static class ReportEvidenceDeletions
{
    // 空键记录全库清理。所有删除分配单调递增的代际，取范围内最大值即可检测任意一天的删除。
    internal static async Task<long> ReadGenerationAsync(
        SqliteTransaction tx, DateOnly fromDate, DateOnly toDate, CancellationToken ct)
    {
        await using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT MAX(generation) FROM report_evidence_deletions
            WHERE local_date = '' OR local_date BETWEEN $from AND $to;
            """;
        command.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        // MAX(generation) 在无匹配行时返回 NULL：直接强转会抛 NRE，语义上也应视为代际 0。
        var scalar = await command.ExecuteScalarAsync(ct);
        return scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 在写入事务内校验快照未被删除操作作废。快照缺少代际（非一致性仓库）时跳过：
    /// 这是加固而非前置条件，缺少代际不应让所有落库失败。
    /// </summary>
    internal static async Task ValidateAsync(
        SqliteTransaction tx, DateOnly fromDate, DateOnly toDate, ReportEvidenceSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.DeletionStamp is not { } stamp || stamp.FromDate != fromDate || stamp.ToDate != toDate)
        {
            return;
        }

        if (stamp.Generation != await ReadGenerationAsync(tx, fromDate, toDate, ct))
        {
            throw new ReportEvidenceDeletedException();
        }
    }

    internal static async Task<(int Reports, int Jobs)> InvalidateDateAsync(
        SqliteTransaction tx, DateOnly localDate, CancellationToken ct)
    {
        var date = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await RecordAsync(tx, date, ct);
        var monday = localDate.AddDays(-(((int)localDate.DayOfWeek + 6) % 7));
        await using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$date", date);
        command.CommandText = "DELETE FROM daily_reports WHERE local_date = $date;";
        var reports = await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "DELETE FROM weekly_reports WHERE week_start <= $date AND week_end >= $date;";
        reports += await command.ExecuteNonQueryAsync(ct);

        command.CommandText = """
            DELETE FROM report_jobs
            WHERE (kind = $daily AND target_date = $date)
               OR (kind = $weekly AND target_date = $monday);
            """;
        command.Parameters.AddWithValue("$daily", (int)ReportJobKind.Daily);
        command.Parameters.AddWithValue("$weekly", (int)ReportJobKind.Weekly);
        command.Parameters.AddWithValue("$monday", monday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var jobs = await command.ExecuteNonQueryAsync(ct);
        return (reports, jobs);
    }

    internal static Task InvalidateAllAsync(SqliteTransaction tx, CancellationToken ct) => RecordAsync(tx, null, ct);

    private static async Task RecordAsync(SqliteTransaction tx, string? date, CancellationToken ct)
    {
        await using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO report_evidence_deletions (local_date, generation)
            VALUES ($date, (SELECT MAX(generation) + 1 FROM report_evidence_deletions))
            ON CONFLICT(local_date) DO UPDATE SET generation = excluded.generation;
            """;
        command.Parameters.AddWithValue("$date", date ?? string.Empty);
        await command.ExecuteNonQueryAsync(ct);

        if (date is null)
        {
            // 全库代际已覆盖此前的按日删除，不再保留这些日期。
            command.CommandText = "DELETE FROM report_evidence_deletions WHERE local_date <> '';";
            command.Parameters.Clear();
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
