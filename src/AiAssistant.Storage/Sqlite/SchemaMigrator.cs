using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Sequential forward-only schema migration runner. Refuses to run old application code against a newer schema (implementation.md §3.4).
/// </summary>
internal static class SchemaMigrator
{
    private sealed record MigrationStep(SchemaVersion Version, string Sql);

    private static readonly MigrationStep[] Migrations =
    [
        new(
            new SchemaVersion(1, "S1_InitialEncryptedCoreSchema"),
            """
            CREATE TABLE IF NOT EXISTS content_refs (
                content_id TEXT PRIMARY KEY,
                kind INTEGER NOT NULL,
                sha256_hex TEXT NOT NULL,
                plaintext_length INTEGER NOT NULL,
                relative_path TEXT NOT NULL,
                ref_count INTEGER NOT NULL,
                phash TEXT NULL,
                created_at_utc TEXT NOT NULL,
                expires_at_utc TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS events (
                id TEXT PRIMARY KEY,
                occurred_at_utc TEXT NOT NULL,
                ended_at_utc TEXT NULL,
                local_date TEXT NOT NULL,
                time_zone_id TEXT NOT NULL,
                utc_offset_minutes INTEGER NOT NULL,
                source INTEGER NOT NULL,
                app_name TEXT NOT NULL,
                window_title TEXT NOT NULL,
                extracted_text TEXT NULL,
                summary TEXT NULL,
                content_id TEXT NULL REFERENCES content_refs(content_id),
                phash TEXT NULL,
                privacy INTEGER NOT NULL,
                metadata_json TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_events_occurred_at_utc ON events(occurred_at_utc);
            CREATE INDEX IF NOT EXISTS ix_events_local_date_utc ON events(local_date, occurred_at_utc);

            CREATE TABLE IF NOT EXISTS daily_reports (
                id TEXT PRIMARY KEY,
                local_date TEXT NOT NULL,
                version INTEGER NOT NULL,
                markdown TEXT NOT NULL,
                stats_json TEXT NOT NULL,
                model_id TEXT NOT NULL,
                endpoint_tier INTEGER NOT NULL,
                redaction_applied INTEGER NOT NULL,
                trigger_source INTEGER NOT NULL,
                generated_at_utc TEXT NOT NULL,
                UNIQUE(local_date, version)
            );

            CREATE TABLE IF NOT EXISTS report_jobs (
                id TEXT PRIMARY KEY,
                target_date TEXT NOT NULL,
                trigger_source INTEGER NOT NULL,
                force_overwrite INTEGER NOT NULL,
                status INTEGER NOT NULL,
                attempts INTEGER NOT NULL,
                last_error TEXT NULL,
                created_at_utc TEXT NOT NULL,
                next_attempt_at_utc TEXT NULL,
                finished_at_utc TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_report_jobs_status_next ON report_jobs(status, next_attempt_at_utc);

            CREATE TABLE IF NOT EXISTS voice_commands (
                id TEXT PRIMARY KEY,
                occurred_at_utc TEXT NOT NULL,
                wake_word TEXT NOT NULL,
                transcript TEXT NOT NULL,
                intent TEXT NOT NULL,
                params_json TEXT NOT NULL,
                endpoint_tier INTEGER NOT NULL,
                response_ref TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS vector_index_meta (
                index_name TEXT PRIMARY KEY,
                model_id TEXT NOT NULL,
                model_version TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                backend TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS event_vectors (
                event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
                embedding_blob BLOB NOT NULL,
                norm REAL NOT NULL
            );
            """)
        ,
        new(
            new SchemaVersion(2, "S7_VoiceCommandAudioOptIn"),
            """
            ALTER TABLE voice_commands ADD COLUMN audio_content_id TEXT NULL;
            CREATE INDEX IF NOT EXISTS ix_voice_commands_occurred ON voice_commands(occurred_at_utc);
            """)
        ,
        new(
            new SchemaVersion(3, "S8_VoiceCommandAudioClearedMarker"),
            """
            ALTER TABLE voice_commands ADD COLUMN audio_cleared_at_utc TEXT NULL;
            """)
        ,
        new(
            new SchemaVersion(4, "S9_WeeklyReports"),
            """
            CREATE TABLE IF NOT EXISTS weekly_reports (
                id TEXT PRIMARY KEY,
                week_start TEXT NOT NULL,
                week_end TEXT NOT NULL,
                version INTEGER NOT NULL,
                markdown TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                model_id TEXT NOT NULL,
                trigger_source INTEGER NOT NULL,
                generated_at_utc TEXT NOT NULL,
                UNIQUE(week_start, version)
            );

            CREATE INDEX IF NOT EXISTS ix_weekly_reports_week ON weekly_reports(week_start, version);
            """)
        ,
        new(
            new SchemaVersion(5, "S10_ReportJobKind"),
            """
            ALTER TABLE report_jobs ADD COLUMN kind INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            new SchemaVersion(6, "S11_ReportEvidenceDeletions"),
            """
            CREATE TABLE report_evidence_deletions (
                local_date TEXT PRIMARY KEY NOT NULL,
                generation INTEGER NOT NULL
            );
            CREATE INDEX ix_report_evidence_deletions_generation ON report_evidence_deletions(generation);
            INSERT INTO report_evidence_deletions (local_date, generation) VALUES ('', 0);
            """)
        ,
        new(
            new SchemaVersion(7, "S12_EventSearchIndex"),
            """
            -- contentless：只存倒排索引，不重复保存正文。contentless_delete=1 让 rowid 删除可用，
            -- 更新走 DELETE + INSERT（contentless 表不支持 UPDATE）。
            CREATE VIRTUAL TABLE IF NOT EXISTS events_fts USING fts5(
                body,
                content='',
                contentless_delete=1,
                tokenize='unicode61 remove_diacritics 2'
            );
            """)
    ];

    public static async Task<SchemaVersion> MigrateAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using (var bootCmd = connection.CreateCommand())
        {
            bootCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    applied_at_utc TEXT NOT NULL
                );
                """;
            await bootCmd.ExecuteNonQueryAsync(ct);
        }

        // IMMEDIATE：读版本、应用迁移、记录版本必须在一个写事务里。用 DEFERRED 时两个进程
        // （例如 GUI 与 --doctor 同时启动）会都读到旧版本，后者升级写锁后执行 ALTER TABLE
        // 会因列已存在而失败，把一次正常的排障命令变成启动错误。
        await using var tx = connection.BeginTransaction(deferred: false);
        var current = await ReadVersionAsync(connection, tx, ct);
        if (current > SchemaVersion.Current)
        {
            await tx.RollbackAsync(ct);
            throw new SchemaMigrationException(
                $"Database schema version ({current.Number}: {current.Name}) is newer than application supported version ({SchemaVersion.Current.Number}). Refusing to write with older application version.");
        }

        SchemaVersion? failedStep = null;
        try
        {
            foreach (var step in Migrations.Where(m => m.Version.Number > current.Number).OrderBy(m => m.Version.Number))
            {
                failedStep = step.Version;
                await using (var stepCmd = connection.CreateCommand())
                {
                    stepCmd.Transaction = tx;
                    stepCmd.CommandText = step.Sql;
                    await stepCmd.ExecuteNonQueryAsync(ct);
                }

                await using (var recordCmd = connection.CreateCommand())
                {
                    recordCmd.Transaction = tx;
                    recordCmd.CommandText = """
                        INSERT INTO schema_migrations(version, name, applied_at_utc)
                        VALUES ($version, $name, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                        """;
                    recordCmd.Parameters.AddWithValue("$version", step.Version.Number);
                    recordCmd.Parameters.AddWithValue("$name", step.Version.Name);
                    await recordCmd.ExecuteNonQueryAsync(ct);
                }

                current = step.Version;
                failedStep = null;
            }

            await tx.CommitAsync(ct);
            return current;
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(CancellationToken.None);

            // 另一个进程可能已经把库推进到同一版本（并发迁移撞车）：复查后视为成功，
            // 让"并发启动"收敛而不是让其中一个失败。
            var recheck = await ReadVersionAsync(connection, null, ct);
            if (failedStep is { } failed && recheck.Number >= failed.Number)
            {
                return recheck;
            }

            throw new SchemaMigrationException(
                $"Failed applying migration {failedStep?.Number} ({failedStep?.Name}). Database rolled back cleanly.",
                ex);
        }
    }

    public static Task<SchemaVersion> GetCurrentVersionAsync(SqliteConnection connection, CancellationToken ct = default) =>
        ReadVersionAsync(connection, null, ct);

    private static async Task<SchemaVersion> ReadVersionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT version, name
            FROM schema_migrations
            ORDER BY version DESC
            LIMIT 1;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return SchemaVersion.Empty;
        }

        return new SchemaVersion(reader.GetInt32(0), reader.GetString(1));
    }
}
