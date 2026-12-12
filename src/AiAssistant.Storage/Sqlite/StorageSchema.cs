using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Owns the single 0.2.0 storage baseline. There is no incremental history: a database with user
/// tables but no <c>schema_info</c> predates the baseline and is refused instead of migrated.
/// Future schema changes append versions starting at 21.
/// </summary>
internal static class StorageSchema
{
    private const string BaselineSql = """
        CREATE TABLE IF NOT EXISTS media_blobs (
            id TEXT PRIMARY KEY,
            kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 5),
            sha256_hex TEXT NOT NULL CHECK (length(sha256_hex) = 64),
            byte_length INTEGER NOT NULL CHECK (byte_length >= 0),
            relative_path TEXT NOT NULL UNIQUE,
            ref_count INTEGER NOT NULL DEFAULT 1 CHECK (ref_count >= 0),
            perceptual_hash TEXT NULL,
            created_at_utc TEXT NOT NULL,
            expires_at_utc TEXT NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_media_blobs_expires_at ON media_blobs(expires_at_utc);
        CREATE INDEX IF NOT EXISTS ix_media_blobs_created_at ON media_blobs(created_at_utc);

        CREATE TABLE IF NOT EXISTS events (
            id TEXT PRIMARY KEY,
            occurred_at_utc TEXT NOT NULL,
            ended_at_utc TEXT NULL,
            local_date TEXT NOT NULL CHECK (length(local_date) = 10),
            time_zone_id TEXT NOT NULL,
            utc_offset_minutes INTEGER NOT NULL,
            source INTEGER NOT NULL CHECK (source BETWEEN 0 AND 5),
            app_name TEXT NOT NULL COLLATE NOCASE,
            window_title TEXT NOT NULL,
            extracted_text TEXT NULL,
            summary TEXT NULL,
            media_id TEXT NULL REFERENCES media_blobs(id) ON DELETE SET NULL,
            privacy INTEGER NOT NULL CHECK (privacy BETWEEN 0 AND 3),
            metadata_json TEXT NOT NULL DEFAULT '{}',
            deleted_at_utc TEXT NULL,
            merged_into_event_id TEXT NULL REFERENCES events(id) ON DELETE SET NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_events_visible_occurred
            ON events(occurred_at_utc, id)
            WHERE deleted_at_utc IS NULL AND merged_into_event_id IS NULL;
        CREATE INDEX IF NOT EXISTS ix_events_visible_local_date
            ON events(local_date, occurred_at_utc, id)
            WHERE deleted_at_utc IS NULL AND merged_into_event_id IS NULL;
        CREATE INDEX IF NOT EXISTS ix_events_visible_app
            ON events(app_name COLLATE NOCASE, local_date)
            WHERE deleted_at_utc IS NULL AND merged_into_event_id IS NULL;
        CREATE INDEX IF NOT EXISTS ix_events_merged
            ON events(merged_into_event_id)
            WHERE merged_into_event_id IS NOT NULL;

        CREATE TABLE IF NOT EXISTS reports (
            id TEXT PRIMARY KEY,
            kind INTEGER NOT NULL CHECK (kind IN (0, 1, 2)),
            period_start TEXT NOT NULL,
            period_end TEXT NOT NULL,
            version INTEGER NOT NULL CHECK (version >= 1),
            markdown TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            model_id TEXT NOT NULL,
            endpoint_tier INTEGER NULL CHECK (endpoint_tier IS NULL OR endpoint_tier IN (0, 1, 2)),
            redaction_applied INTEGER NULL CHECK (redaction_applied IS NULL OR redaction_applied IN (0, 1)),
            trigger_source INTEGER NOT NULL CHECK (trigger_source BETWEEN 0 AND 4),
            generated_at_utc TEXT NOT NULL,
            review_state INTEGER NULL CHECK (review_state IS NULL OR review_state IN (0, 1)),
            confirmed_at_utc TEXT NULL,
            review_note TEXT NULL,
            CHECK (period_start <= period_end),
            CHECK (kind <> 0 OR period_start = period_end),
            CHECK (
                (kind = 0 AND endpoint_tier IS NOT NULL AND redaction_applied IS NOT NULL)
                OR (kind <> 0 AND endpoint_tier IS NULL AND redaction_applied IS NULL)
            ),
            CHECK (kind = 0 OR (review_state IS NULL AND confirmed_at_utc IS NULL AND review_note IS NULL))
        ) STRICT;

        CREATE UNIQUE INDEX IF NOT EXISTS ux_reports_period_version
            ON reports(kind, period_start, period_end, version);
        CREATE INDEX IF NOT EXISTS ix_reports_latest
            ON reports(kind, period_start, period_end, version DESC);
        CREATE INDEX IF NOT EXISTS ix_reports_generated_at
            ON reports(kind, generated_at_utc);

        CREATE TABLE IF NOT EXISTS report_jobs (
            id TEXT PRIMARY KEY,
            kind INTEGER NOT NULL CHECK (kind IN (0, 1)),
            target_date TEXT NOT NULL,
            trigger_source INTEGER NOT NULL CHECK (trigger_source BETWEEN 0 AND 4),
            force_overwrite INTEGER NOT NULL DEFAULT 0 CHECK (force_overwrite IN (0, 1)),
            status INTEGER NOT NULL CHECK (status BETWEEN 0 AND 4),
            attempts INTEGER NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            last_error TEXT NULL,
            created_at_utc TEXT NOT NULL,
            next_attempt_at_utc TEXT NULL,
            finished_at_utc TEXT NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_report_jobs_claim
            ON report_jobs(status, next_attempt_at_utc, created_at_utc);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_report_jobs_active
            ON report_jobs(kind, target_date)
            WHERE status IN (0, 1) AND force_overwrite = 0;

        CREATE TABLE IF NOT EXISTS voice_commands (
            id TEXT PRIMARY KEY,
            occurred_at_utc TEXT NOT NULL,
            wake_word TEXT NOT NULL,
            transcript TEXT NOT NULL,
            intent TEXT NOT NULL,
            params_json TEXT NOT NULL,
            endpoint_tier INTEGER NOT NULL CHECK (endpoint_tier IN (0, 1, 2)),
            audio_media_id TEXT NULL REFERENCES media_blobs(id) ON DELETE SET NULL,
            audio_cleared_at_utc TEXT NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_voice_commands_occurred
            ON voice_commands(occurred_at_utc DESC);

        CREATE TABLE IF NOT EXISTS embedding_index_meta (
            index_name TEXT PRIMARY KEY,
            model_id TEXT NOT NULL,
            model_version TEXT NOT NULL,
            dimensions INTEGER NOT NULL CHECK (dimensions > 0),
            backend TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        ) STRICT;

        CREATE TABLE IF NOT EXISTS event_embeddings (
            event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
            embedding_blob BLOB NOT NULL,
            norm REAL NOT NULL
        ) STRICT;

        CREATE TABLE IF NOT EXISTS event_embeddings_staging (
            event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
            embedding_blob BLOB NOT NULL,
            norm REAL NOT NULL
        ) STRICT;

        CREATE TABLE IF NOT EXISTS embedding_rebuild_state (
            index_name TEXT PRIMARY KEY,
            model_id TEXT NOT NULL,
            model_version TEXT NOT NULL,
            dimensions INTEGER NOT NULL CHECK (dimensions > 0),
            last_occurred_at_utc TEXT NULL,
            last_event_id TEXT NULL,
            updated_at_utc TEXT NOT NULL
        ) STRICT;

        CREATE TABLE IF NOT EXISTS projects (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL COLLATE NOCASE UNIQUE,
            description TEXT NULL,
            archived INTEGER NOT NULL DEFAULT 0 CHECK (archived IN (0, 1)),
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        ) STRICT;

        CREATE TABLE IF NOT EXISTS project_rules (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            field INTEGER NOT NULL CHECK (field BETWEEN 0 AND 5),
            match INTEGER NOT NULL CHECK (match BETWEEN 0 AND 2),
            pattern TEXT NOT NULL,
            priority INTEGER NOT NULL DEFAULT 100 CHECK (priority BETWEEN 0 AND 10000),
            enabled INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1)),
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_project_rules_project
            ON project_rules(project_id, priority, enabled);

        CREATE TABLE IF NOT EXISTS event_project_links (
            event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
            project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
            method INTEGER NOT NULL CHECK (method IN (0, 1, 2)),
            rule_id TEXT NULL REFERENCES project_rules(id) ON DELETE SET NULL,
            confidence REAL NOT NULL DEFAULT 1.0 CHECK (confidence BETWEEN 0 AND 1),
            updated_at_utc TEXT NOT NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_event_project_links_project
            ON event_project_links(project_id);

        CREATE TABLE IF NOT EXISTS calendar_occurrences (
            id TEXT PRIMARY KEY,
            uid TEXT NOT NULL,
            source INTEGER NOT NULL CHECK (source IN (0, 1)),
            starts_at_utc TEXT NOT NULL,
            ends_at_utc TEXT NOT NULL,
            local_date TEXT NOT NULL CHECK (length(local_date) = 10),
            time_zone_id TEXT NULL,
            summary TEXT NOT NULL,
            location TEXT NULL,
            all_day INTEGER NOT NULL CHECK (all_day IN (0, 1)),
            recurrence_id TEXT NULL,
            synced_at_utc TEXT NOT NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_calendar_occurrences_date
            ON calendar_occurrences(local_date, starts_at_utc);
        CREATE INDEX IF NOT EXISTS ix_calendar_occurrences_source
            ON calendar_occurrences(source);
        CREATE INDEX IF NOT EXISTS ix_calendar_occurrences_uid
            ON calendar_occurrences(uid);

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

        CREATE TABLE IF NOT EXISTS schema_info (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            version INTEGER NOT NULL,
            name TEXT NOT NULL,
            created_at_utc TEXT NOT NULL
        ) STRICT;
        """;

    /// <summary>Initializes a fresh database with the single 0.2.0 baseline, or validates the existing one.</summary>
    public static async Task<SchemaVersion> InitializeAsync(
        SqliteConnection connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var hasUserTables = await HasUserTablesAsync(connection, ct);
        var existing = await TryGetVersionAsync(connection, ct);

        if (!hasUserTables)
        {
            await ApplyBaselineAsync(connection, ct);
            return SchemaVersion.Current;
        }

        if (existing is null)
        {
            throw new LegacyStorageException(
                "检测到 0.1.x 数据库。0.2.0 使用全新的存储 schema，请先用 0.1.13 备份/导出，再将数据目录移走或重命名后启动 0.2.0。");
        }

        if (existing.Value == SchemaVersion.Current)
        {
            foreach (var table in new[] { "events", "media_blobs", "reports" })
            {
                if (!await TableExistsAsync(connection, table, ct))
                {
                    throw new StorageIntegrityException(
                        $"Database reports schema v{SchemaVersion.Current.Number} but required table '{table}' is missing.");
                }
            }

            return existing.Value;
        }

        if (existing.Value > SchemaVersion.Current)
        {
            throw new SchemaMigrationException(
                $"Database schema version ({existing.Value.Number}: {existing.Value.Name}) is newer than application supported version ({SchemaVersion.Current.Number}). Refusing to write with older application version.");
        }

        if (existing.Value < SchemaVersion.Current)
        {
            throw new SchemaMigrationException(
                $"Database schema version ({existing.Value.Number}: {existing.Value.Name}) predates the 0.2.0 baseline ({SchemaVersion.Current.Number}). 0.2.0 does not migrate pre-baseline databases.");
        }

        return existing.Value;
    }

    /// <summary>Reads the baseline version without creating or modifying anything; null when absent.</summary>
    public static async Task<SchemaVersion?> TryGetVersionAsync(
        SqliteConnection connection,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        await using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'schema_info' LIMIT 1;";
            if (await check.ExecuteScalarAsync(ct) is null)
            {
                return null;
            }
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT version, name FROM schema_info WHERE id = 1 LIMIT 1;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new SchemaVersion(reader.GetInt32(0), reader.GetString(1))
            : null;
    }

    public static async Task<SchemaVersion> GetVersionAsync(
        SqliteConnection connection,
        CancellationToken ct = default) =>
        await TryGetVersionAsync(connection, ct) ?? SchemaVersion.Empty;

    private static async Task<bool> HasUserTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT 1
            FROM sqlite_schema
            WHERE type = 'table' AND name NOT LIKE 'sqlite_%'
            LIMIT 1;
            """;
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string name,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", name);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task ApplyBaselineAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            await using (var ddl = connection.CreateCommand())
            {
                ddl.Transaction = tx;
                ddl.CommandText = BaselineSql;
                await ddl.ExecuteNonQueryAsync(ct);
            }

            await using (var marker = connection.CreateCommand())
            {
                marker.Transaction = tx;
                marker.CommandText = """
                    INSERT INTO schema_info(id, version, name, created_at_utc)
                    VALUES (1, $version, $name, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                    """;
                marker.Parameters.AddWithValue("$version", SchemaVersion.Current.Number);
                marker.Parameters.AddWithValue("$name", SchemaVersion.Current.Name);
                await marker.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new SchemaMigrationException("Failed to create the 0.2.0 storage baseline.", ex);
        }
    }
}
