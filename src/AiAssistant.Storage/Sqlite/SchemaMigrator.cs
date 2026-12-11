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
            """)
        ,
        new(
            new SchemaVersion(6, "S11_EventFullTextIndex"),
            """
            CREATE VIRTUAL TABLE IF NOT EXISTS event_fts USING fts5(
                app_name,
                window_title,
                extracted_text,
                summary,
                content='events',
                content_rowid='rowid',
                tokenize='trigram'
            );

            CREATE TRIGGER IF NOT EXISTS event_fts_ai AFTER INSERT ON events BEGIN
                INSERT INTO event_fts(rowid, app_name, window_title, extracted_text, summary)
                VALUES (new.rowid, new.app_name, new.window_title, new.extracted_text, new.summary);
            END;

            CREATE TRIGGER IF NOT EXISTS event_fts_ad AFTER DELETE ON events BEGIN
                INSERT INTO event_fts(event_fts, rowid, app_name, window_title, extracted_text, summary)
                VALUES ('delete', old.rowid, old.app_name, old.window_title, old.extracted_text, old.summary);
            END;

            CREATE TRIGGER IF NOT EXISTS event_fts_au AFTER UPDATE ON events BEGIN
                INSERT INTO event_fts(event_fts, rowid, app_name, window_title, extracted_text, summary)
                VALUES ('delete', old.rowid, old.app_name, old.window_title, old.extracted_text, old.summary);
                INSERT INTO event_fts(rowid, app_name, window_title, extracted_text, summary)
                VALUES (new.rowid, new.app_name, new.window_title, new.extracted_text, new.summary);
            END;

            INSERT INTO event_fts(event_fts) VALUES('rebuild');
            """)
        ,
        new(
            new SchemaVersion(7, "S12_VectorRebuildCheckpoint"),
            """
            CREATE TABLE IF NOT EXISTS vector_rebuild_state (
                index_name TEXT PRIMARY KEY,
                model_id TEXT NOT NULL,
                model_version TEXT NOT NULL,
                dimensions INTEGER NOT NULL,
                last_occurred_at_utc TEXT NULL,
                last_event_id TEXT NULL,
                updated_at_utc TEXT NOT NULL
            );
            """),
        new(
            new SchemaVersion(8, "S13_EventSoftDelete"),
            """
            ALTER TABLE events ADD COLUMN deleted_at_utc TEXT NULL;
            CREATE INDEX IF NOT EXISTS ix_events_deleted_at_utc ON events(deleted_at_utc);
            """),
        new(
            new SchemaVersion(9, "S14_EventMerge"),
            """
            ALTER TABLE events ADD COLUMN merged_into_event_id TEXT NULL;
            CREATE INDEX IF NOT EXISTS ix_events_merged_into_event_id ON events(merged_into_event_id);
            """),
        new(
            new SchemaVersion(10, "S15_StagedVectorRebuild"),
            """
            CREATE TABLE IF NOT EXISTS event_vectors_staging (
                event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
                embedding_blob BLOB NOT NULL,
                norm REAL NOT NULL
            );
            """),
        new(
            new SchemaVersion(11, "S16_RangeReports"),
            """
            CREATE TABLE IF NOT EXISTS range_reports (
                id TEXT PRIMARY KEY,
                from_date TEXT NOT NULL,
                to_date TEXT NOT NULL,
                version INTEGER NOT NULL,
                markdown TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                model_id TEXT NOT NULL,
                trigger_source INTEGER NOT NULL,
                generated_at_utc TEXT NOT NULL,
                UNIQUE(from_date, to_date, version)
            );

            CREATE INDEX IF NOT EXISTS ix_range_reports_range ON range_reports(from_date, to_date, version);
            """),
        new(
            new SchemaVersion(12, "S17_ReportReviewState"),
            """
            ALTER TABLE daily_reports ADD COLUMN review_state INTEGER NULL;
            ALTER TABLE daily_reports ADD COLUMN confirmed_at_utc TEXT NULL;
            ALTER TABLE daily_reports ADD COLUMN review_note TEXT NULL;
            """),
        new(
            new SchemaVersion(13, "S18_ProjectsAndAttributions"),
            """
            CREATE TABLE IF NOT EXISTS projects (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                description TEXT NULL,
                archived INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS project_rules (
                id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                field INTEGER NOT NULL,
                match INTEGER NOT NULL,
                pattern TEXT NOT NULL,
                priority INTEGER NOT NULL DEFAULT 100,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_project_rules_project
                ON project_rules(project_id, priority, enabled);

            CREATE TABLE IF NOT EXISTS event_project_attributions (
                event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                method INTEGER NOT NULL,
                rule_id TEXT NULL,
                confidence REAL NOT NULL DEFAULT 1.0,
                updated_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_event_project_attributions_project
                ON event_project_attributions(project_id);
            """),
        new(
            new SchemaVersion(14, "S19_CalendarEvents"),
            """
            CREATE TABLE IF NOT EXISTS calendar_events (
                event_key TEXT PRIMARY KEY,
                uid TEXT NOT NULL,
                source INTEGER NOT NULL,
                start_utc TEXT NOT NULL,
                end_utc TEXT NOT NULL,
                local_date TEXT NOT NULL,
                time_zone_id TEXT NULL,
                summary TEXT NOT NULL,
                location TEXT NULL,
                all_day INTEGER NOT NULL,
                recurrence_id TEXT NULL,
                last_synced_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_calendar_events_local_date
                ON calendar_events(local_date, start_utc);
            CREATE INDEX IF NOT EXISTS ix_calendar_events_source
                ON calendar_events(source);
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

        var current = await GetCurrentVersionAsync(connection, ct);
        if (current > SchemaVersion.Current)
        {
            throw new SchemaMigrationException(
                $"Database schema version ({current.Number}: {current.Name}) is newer than application supported version ({SchemaVersion.Current.Number}). Refusing to write with older application version.");
        }

        foreach (var step in Migrations.Where(m => m.Version.Number > current.Number).OrderBy(m => m.Version.Number))
        {
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
            try
            {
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

                await tx.CommitAsync(ct);
                current = step.Version;
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                throw new SchemaMigrationException(
                    $"Failed applying migration {step.Version.Number} ({step.Version.Name}). Database rolled back cleanly.",
                    ex);
            }
        }

        return current;
    }

    public static async Task<SchemaVersion> GetCurrentVersionAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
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
