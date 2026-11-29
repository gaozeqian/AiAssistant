using System.Globalization;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Persistent idempotent report job queue supporting crash recovery (ADR-0010).
/// </summary>
public sealed class SqliteReportJobQueue(EncryptedSqliteConnectionFactory connectionFactory, IClock clock)
    : IReportJobQueue, IReportJobQueueWakeup
{
    private readonly Lock _signalSync = new();

    // TaskCompletionSource 而不是 SemaphoreSlim：本类没有 Dispose 生命周期，引入 IDisposable 字段
    // 会触发 CA1001，而信号本身不需要释放。
    private TaskCompletionSource _workSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void SignalWork()
    {
        TaskCompletionSource signal;
        lock (_signalSync)
        {
            signal = _workSignal;
            _workSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        signal.TrySetResult();
    }

    public async Task WaitForWorkAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task wait;
        lock (_signalSync)
        {
            wait = _workSignal.Task;
        }

        try
        {
            await wait.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 超时是正常路径：worker 借此复查定时调度。
        }
    }

    public async Task<EnqueueResult> EnqueueAsync(ReportJobRequest request, CancellationToken ct)
    {
        var dateStr = request.TargetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        // IMMEDIATE：先去重再插入是读改写，DEFERRED 会先拿共享锁再升级写锁，
        // 两个并发入队者会互相持锁升级失败（SQLITE_BUSY），也无法保证去重。
        await using var tx = conn.BeginTransaction(deferred: false);

        if (!request.ForceOverwrite)
        {
            await using var existingCmd = conn.CreateCommand();
            existingCmd.Transaction = tx;
            existingCmd.CommandText = """
                SELECT id FROM report_jobs
                WHERE target_date = $date AND kind = $kind AND status IN (0, 1)
                LIMIT 1;
                """;
            existingCmd.Parameters.AddWithValue("$date", dateStr);
            existingCmd.Parameters.AddWithValue("$kind", (int)request.Kind);
            if (await existingCmd.ExecuteScalarAsync(ct) is string existingId)
            {
                await tx.CommitAsync(ct);
                return new EnqueueResult(existingId, DeduplicatedExistingPendingJob: true);
            }
        }

        var now = clock.UtcNow;
        var jobId = StableId.NewJobId(now);
        await using (var insCmd = conn.CreateCommand())
        {
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO report_jobs (
                    id, target_date, trigger_source, force_overwrite, status, attempts, last_error, created_at_utc, next_attempt_at_utc, finished_at_utc, kind
                ) VALUES (
                    $id, $date, $source, $force, 0, 0, NULL, $now, $now, NULL, $kind
                );
                """;
            insCmd.Parameters.AddWithValue("$id", jobId);
            insCmd.Parameters.AddWithValue("$date", dateStr);
            insCmd.Parameters.AddWithValue("$source", (int)request.TriggerSource);
            insCmd.Parameters.AddWithValue("$force", request.ForceOverwrite ? 1 : 0);
            insCmd.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O"));
            insCmd.Parameters.AddWithValue("$kind", (int)request.Kind);
            await insCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        SignalWork();
        return new EnqueueResult(jobId, DeduplicatedExistingPendingJob: false);
    }

    public async Task<int> RecoverInterruptedJobsAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        // 崩溃恢复同样是先 SELECT 再 UPDATE；启动补查与工作线程可能并发进入，DEFERRED 会锁升级。
        await using var tx = conn.BeginTransaction(deferred: false);

        var runningJobs = new List<ReportJob>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT id, target_date, trigger_source, force_overwrite, status, attempts, last_error, created_at_utc, next_attempt_at_utc, finished_at_utc, kind
                FROM report_jobs
                WHERE status = 1;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                runningJobs.Add(ReadJob(reader));
            }
        }

        var now = clock.UtcNow;
        foreach (var job in runningJobs)
        {
            job.RecoverInterrupted(now);
            await UpdateInTransactionAsync(conn, tx, job, ct);
        }

        await tx.CommitAsync(ct);
        return runningJobs.Count;
    }

    public async Task<ReportJob?> ClaimNextPendingAsync(CancellationToken ct)
    {
        var now = clock.UtcNow.ToUniversalTime();
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        // 认领任务是 SELECT 后立即 UPDATE：DEFERRED 事务会先拿共享读锁再升级为写锁，
        // 并发认领时两个连接互相持读锁等待升级，SQLite 直接判定死锁。
        await using var tx = conn.BeginTransaction(deferred: false);

        ReportJob? next = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT id, target_date, trigger_source, force_overwrite, status, attempts, last_error, created_at_utc, next_attempt_at_utc, finished_at_utc, kind
                FROM report_jobs
                WHERE status = 0 AND (next_attempt_at_utc IS NULL OR next_attempt_at_utc <= $now)
                ORDER BY created_at_utc ASC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                next = ReadJob(reader);
            }
        }

        if (next is null)
        {
            await tx.CommitAsync(ct);
            return null;
        }

        next.MarkRunning(now);
        await UpdateInTransactionAsync(conn, tx, next, ct);
        await tx.CommitAsync(ct);
        return next;
    }

    public async Task UpdateAsync(ReportJob job, CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await UpdateInTransactionAsync(conn, tx, job, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ReportJob>> ListRecentJobsAsync(int limit, CancellationToken ct)
    {
        var list = new List<ReportJob>();
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, target_date, trigger_source, force_overwrite, status, attempts, last_error, created_at_utc, next_attempt_at_utc, finished_at_utc, kind
            FROM report_jobs
            ORDER BY created_at_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(ReadJob(reader));
        }

        return list;
    }

    private static async Task UpdateInTransactionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ReportJob job,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE report_jobs
            SET status = $status,
                attempts = $attempts,
                last_error = $error,
                next_attempt_at_utc = $nextAt,
                finished_at_utc = $finishedAt
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", job.Id);
        cmd.Parameters.AddWithValue("$status", (int)job.Status);
        cmd.Parameters.AddWithValue("$attempts", job.Attempts);
        cmd.Parameters.AddWithValue("$error", (object?)job.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$nextAt", job.NextAttemptAtUtc.HasValue ? job.NextAttemptAtUtc.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$finishedAt", job.FinishedAtUtc.HasValue ? job.FinishedAtUtc.Value.ToString("O") : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static ReportJob ReadJob(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            (ReportTriggerSource)reader.GetInt32(2),
            reader.GetInt32(3) != 0,
            DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            (ReportJobStatus)reader.GetInt32(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            (ReportJobKind)reader.GetInt32(10));
}
