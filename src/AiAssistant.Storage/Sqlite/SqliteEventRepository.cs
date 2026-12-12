using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.Media;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Transactional SQLite3MC event repository ensuring events and AES-GCM media blobs become visible atomically.
/// </summary>
public sealed class SqliteEventRepository : IEventRepository, IEmbeddingBacklog
{
    private readonly EncryptedSqliteConnectionFactory _connectionFactory;
    private readonly AesGcmMediaStore _mediaStore;
    private readonly IClock _clock;

    public SqliteEventRepository(
        EncryptedSqliteConnectionFactory connectionFactory,
        AesGcmMediaStore mediaStore,
        IClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(mediaStore);
        _connectionFactory = connectionFactory;
        _mediaStore = mediaStore;
        _clock = clock ?? new SystemClock();
    }

    public Task AppendBatchAsync(IReadOnlyList<ActivityEvent> events, CancellationToken ct)
    {
        var items = events.Select(e => new EventWithMediaWrite(e)).ToArray();
        return AppendWithMediaBatchAsync(items, ct);
    }

    public async Task AppendWithMediaBatchAsync(IReadOnlyList<EventWithMediaWrite> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return;
        }

        var stagedBlobs = new List<AesGcmMediaStore.StagedEncryptedBlob>();
        var finalEvents = new List<(ActivityEvent Event, AesGcmMediaStore.StagedEncryptedBlob? Blob)>(items.Count);

        try
        {
            foreach (var item in items)
            {
                AesGcmMediaStore.StagedEncryptedBlob? staged = null;
                var ev = item.Event;

                if (item.RawMediaBytes is { Length: > 0 } rawBytes)
                {
                    var contentId = ev.MediaRef?.ContentId ?? StableId.NewContentId(ev.Timestamp.OccurredAtUtc);
                    var retention = item.MediaRetention ?? _connectionFactory.Options.DefaultMediaRetention;
                    var writeReq = new ContentWriteRequest(
                        contentId,
                        item.MediaKind ?? ContentKind.ScreenshotPng,
                        rawBytes,
                        ev.Timestamp.OccurredAtUtc,
                        ev.Timestamp.OccurredAtUtc.Add(retention),
                        ev.PerceptualHash);

                    staged = await _mediaStore.StageEncryptedBlobAsync(writeReq, ct);
                    stagedBlobs.Add(staged);
                    ev = ev with { MediaRef = staged.Reference };
                }

                finalEvents.Add((ev, staged));
            }

            var isPureControlBatch = items.All(i =>
                i.Event.Source == SourceKind.SystemControl &&
                (i.RawMediaBytes is null || i.RawMediaBytes.Length == 0));

            if (!isPureControlBatch)
            {
                _connectionFactory.EnsureQuotaAllowsWrite(items.Count * 1024L);
            }

            await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                foreach (var (ev, blob) in finalEvents)
                {
                    if (blob is not null)
                    {
                        await AesGcmMediaStore.UpsertMediaBlobAsync(conn, tx, blob, ct);
                    }

                    await InsertEventRowAsync(conn, tx, ev, mediaUpserted: blob is not null, ct);
                }

                _connectionFactory.Options.FaultBeforeEventTransactionCommit?.Invoke();
                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
        }
        catch (Exception ex)
        {
            foreach (var staged in stagedBlobs)
            {
                AesGcmMediaStore.DeletePhysicalBlobQuietly(staged.FullPath);
            }

            throw EncryptedSqliteConnectionFactory.TranslateSqliteException(ex, _connectionFactory.Options.DatabasePath);
        }
    }

    public async IAsyncEnumerable<ActivityEvent> QueryAsync(
        EventQuery query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string> { "e.deleted_at_utc IS NULL", "e.merged_into_event_id IS NULL" };
        if (query.AppName is { Length: > 0 } appName)
        {
            clauses.Add("e.app_name = $appName COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$appName", appName);
        }

        if (query.LocalDate.HasValue)
        {
            clauses.Add("e.local_date = $localDate");
            cmd.Parameters.AddWithValue("$localDate", query.LocalDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (query.FromLocalDate.HasValue)
        {
            clauses.Add("e.local_date >= $fromLocalDate");
            cmd.Parameters.AddWithValue("$fromLocalDate", query.FromLocalDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (query.ToLocalDate.HasValue)
        {
            clauses.Add("e.local_date <= $toLocalDate");
            cmd.Parameters.AddWithValue("$toLocalDate", query.ToLocalDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (query.FromUtc.HasValue)
        {
            clauses.Add("e.occurred_at_utc >= $fromUtc");
            cmd.Parameters.AddWithValue("$fromUtc", query.FromUtc.Value.ToUniversalTime().ToString("O"));
        }

        if (query.ToUtc.HasValue)
        {
            clauses.Add("e.occurred_at_utc <= $toUtc");
            cmd.Parameters.AddWithValue("$toUtc", query.ToUtc.Value.ToUniversalTime().ToString("O"));
        }

        if (query.Source.HasValue)
        {
            clauses.Add("e.source = $source");
            cmd.Parameters.AddWithValue("$source", (int)query.Source.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.SearchKeyword))
        {
            var keyword = query.SearchKeyword.Trim();
            var usedFts = false;
            if (keyword.Length >= 3)
            {
                try
                {
                    var ftsQuery = ToFtsPhrase(keyword);
                    await using var ftsCheck = conn.CreateCommand();
                    ftsCheck.CommandText = "SELECT EXISTS(SELECT 1 FROM event_fts WHERE event_fts MATCH $fts LIMIT 1);";
                    ftsCheck.Parameters.AddWithValue("$fts", ftsQuery);
                    var hasMatch = Convert.ToInt64(
                        await ftsCheck.ExecuteScalarAsync(ct),
                        CultureInfo.InvariantCulture);
                    if (hasMatch == 1)
                    {
                        clauses.Add("e.rowid IN (SELECT rowid FROM event_fts WHERE event_fts MATCH $fts)");
                        cmd.Parameters.AddWithValue("$fts", ftsQuery);
                        usedFts = true;
                    }
                }
                catch (SqliteException ex)
                {
                    SuppressedExceptionLog.Trace("Storage.Sqlite.SqliteEventRepository.QueryAsync.Fts", ex);
                }
            }

            if (!usedFts)
            {
                clauses.Add("(e.app_name LIKE $kw OR e.window_title LIKE $kw OR e.extracted_text LIKE $kw OR e.summary LIKE $kw)");
                cmd.Parameters.AddWithValue("$kw", $"%{keyword}%");
            }
        }

        // Keyset paging: strictly "older than the cursor row". Newly captured events sort before
        // the cursor, so they cannot shift the page and cause duplicates or gaps.
        if (query.Before is { } cursor)
        {
            clauses.Add("(e.occurred_at_utc < $beforeUtc OR (e.occurred_at_utc = $beforeUtc AND e.id < $beforeId))");
            cmd.Parameters.AddWithValue("$beforeUtc", cursor.OccurredAtUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$beforeId", cursor.EventId);
        }

        var whereSql = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : string.Empty;
        var limit = Math.Clamp(query.Limit, 1, 10_000);
        var direction = query.Descending ? "DESC" : "ASC";
        cmd.Parameters.AddWithValue("$limit", limit);

        // The id tiebreaker keeps paged reads stable when several events share a timestamp;
        // without a total order the cursor boundary can duplicate or skip rows.
        cmd.CommandText = $"""
            SELECT
                e.id, e.occurred_at_utc, e.ended_at_utc, e.local_date, e.time_zone_id, e.utc_offset_minutes,
                e.source, e.app_name, e.window_title, e.extracted_text, e.summary, e.privacy, e.metadata_json,
                c.id, c.kind, c.sha256_hex, c.byte_length, c.created_at_utc, c.expires_at_utc, c.perceptual_hash
            FROM events e
            LEFT JOIN media_blobs c ON e.media_id = c.id
            {whereSql}
            ORDER BY e.occurred_at_utc {direction}, e.id {direction}
            LIMIT $limit;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            yield return ReadEvent(reader);
        }
    }

    public async Task<IReadOnlyList<ActivityDayAppCount>> GetActivityDayAppCountsAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.local_date, MIN(e.app_name), COUNT(*)
            FROM events e
            WHERE e.deleted_at_utc IS NULL AND e.merged_into_event_id IS NULL
              AND e.local_date >= $fromLocalDate AND e.local_date <= $toLocalDate
            GROUP BY e.local_date, e.app_name COLLATE NOCASE
            ORDER BY e.local_date, COUNT(*) DESC, MIN(e.app_name);
            """;
        cmd.Parameters.AddWithValue("$fromLocalDate", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$toLocalDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var results = new List<ActivityDayAppCount>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var date = DateOnly.ParseExact(
                reader.GetString(0),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture);
            var appName = reader.GetString(1);
            var count = (int)Math.Min(int.MaxValue, reader.GetInt64(2));
            results.Add(new ActivityDayAppCount(date, appName, count));
        }

        return results;
    }

    public async Task<CaptureDaySummary> GetCaptureDaySummaryAsync(DateOnly localDate, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        var date = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var apps = new List<CaptureAppSummary>(20);
        await using (var appCmd = conn.CreateCommand())
        {
            appCmd.CommandText = """
                SELECT e.app_name, COUNT(*),
                       SUM(CASE WHEN e.media_id IS NOT NULL THEN 1 ELSE 0 END),
                       MAX(e.occurred_at_utc)
                FROM events e
                WHERE e.deleted_at_utc IS NULL AND e.merged_into_event_id IS NULL
                  AND e.local_date = $date
                GROUP BY e.app_name COLLATE NOCASE
                ORDER BY COUNT(*) DESC, MIN(e.app_name)
                LIMIT 20;
                """;
            appCmd.Parameters.AddWithValue("$date", date);
            await using var reader = await appCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                apps.Add(new CaptureAppSummary(
                    reader.GetString(0),
                    (int)Math.Min(int.MaxValue, reader.GetInt64(1)),
                    reader.IsDBNull(2) ? 0 : (int)Math.Min(int.MaxValue, reader.GetInt64(2)),
                    reader.IsDBNull(3)
                        ? null
                        : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            }
        }

        var sources = new List<CaptureSourceSummary>();
        var total = 0;
        var mediaTotal = 0;
        DateTimeOffset? last = null;
        await using (var sourceCmd = conn.CreateCommand())
        {
            sourceCmd.CommandText = """
                SELECT e.source, COUNT(*),
                       SUM(CASE WHEN e.media_id IS NOT NULL THEN 1 ELSE 0 END),
                       MAX(e.occurred_at_utc)
                FROM events e
                WHERE e.deleted_at_utc IS NULL AND e.merged_into_event_id IS NULL
                  AND e.local_date = $date
                GROUP BY e.source
                ORDER BY e.source;
                """;
            sourceCmd.Parameters.AddWithValue("$date", date);
            await using var reader = await sourceCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var count = (int)Math.Min(int.MaxValue, reader.GetInt64(1));
                var media = reader.IsDBNull(2) ? 0 : (int)Math.Min(int.MaxValue, reader.GetInt64(2));
                total += count;
                mediaTotal += media;
                if (!reader.IsDBNull(3))
                {
                    var occurred = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    last = last is null || occurred > last ? occurred : last;
                }

                sources.Add(new CaptureSourceSummary((SourceKind)reader.GetInt32(0), count, media));
            }
        }

        return new CaptureDaySummary(localDate, total, mediaTotal, last, apps, sources);
    }

    public async IAsyncEnumerable<ActivityEvent> QueryUnindexedAsync(
        int limit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var clamped = Math.Clamp(limit, 1, 1000);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                e.id, e.occurred_at_utc, e.ended_at_utc, e.local_date, e.time_zone_id, e.utc_offset_minutes,
                e.source, e.app_name, e.window_title, e.extracted_text, e.summary, e.privacy, e.metadata_json,
                c.id, c.kind, c.sha256_hex, c.byte_length, c.created_at_utc, c.expires_at_utc, c.perceptual_hash
            FROM events e
            LEFT JOIN event_embeddings v ON v.event_id = e.id
            LEFT JOIN media_blobs c ON e.media_id = c.id
            WHERE v.event_id IS NULL AND e.deleted_at_utc IS NULL AND e.merged_into_event_id IS NULL
            ORDER BY e.occurred_at_utc DESC, e.id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", clamped);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            yield return ReadEvent(reader);
        }
    }

    public async Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                e.id, e.occurred_at_utc, e.ended_at_utc, e.local_date, e.time_zone_id, e.utc_offset_minutes,
                e.source, e.app_name, e.window_title, e.extracted_text, e.summary, e.privacy, e.metadata_json,
                c.id, c.kind, c.sha256_hex, c.byte_length, c.created_at_utc, c.expires_at_utc, c.perceptual_hash
            FROM events e
            LEFT JOIN media_blobs c ON e.media_id = c.id
            WHERE e.id = $id AND e.deleted_at_utc IS NULL AND e.merged_into_event_id IS NULL;
            """;
        cmd.Parameters.AddWithValue("$id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadEvent(reader) : null;
    }

    public async Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct)
    {
        var dates = new List<DateOnly>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT local_date
            FROM events
            WHERE deleted_at_utc IS NULL AND merged_into_event_id IS NULL
            ORDER BY local_date DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            dates.Add(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        return dates;
    }

    /// <summary>
    /// Soft deletes one event. The row, media reference, FTS/vector mirrors and extraction text are
    /// retained so Undo can restore it atomically; all read paths exclude deleted rows.
    /// </summary>
    public async Task<bool> DeleteEventAsync(string eventId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE events
            SET deleted_at_utc = $deletedAt
            WHERE id = $id AND deleted_at_utc IS NULL AND merged_into_event_id IS NULL;
            """;
        cmd.Parameters.AddWithValue("$deletedAt", _clock.UtcNow.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$id", eventId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> UndoDeleteEventAsync(string eventId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE events
            SET deleted_at_utc = NULL
            WHERE id = $id AND deleted_at_utc IS NOT NULL AND merged_into_event_id IS NULL;
            """;
        cmd.Parameters.AddWithValue("$id", eventId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Inserts the derived merged row and hides the source rows behind it in one transaction.
    /// Source vectors are dropped so stale embeddings cannot occupy search TopK slots; the
    /// background indexer re-embeds the merged row and, after Undo, the restored originals.
    /// </summary>
    public async Task<bool> MergeEventsAsync(
        ActivityEvent mergedEvent,
        IReadOnlyList<string> sourceEventIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mergedEvent);
        ArgumentNullException.ThrowIfNull(sourceEventIds);
        var ids = sourceEventIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length < 2 || ids.Contains(mergedEvent.Id, StringComparer.Ordinal))
        {
            return false;
        }

        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var sources = new List<(string AppName, SourceKind Source)>(ids.Length);
            await using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = $"""
                    SELECT app_name, source
                    FROM events
                    WHERE id IN ({BuildIdPlaceholders(ids)})
                      AND deleted_at_utc IS NULL
                      AND merged_into_event_id IS NULL;
                    """;
                AddIdParameters(checkCmd, ids);
                await using var reader = await checkCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    sources.Add((reader.GetString(0), (SourceKind)reader.GetInt32(1)));
                }
            }

            // Every source must still be visible and belong to the same app/source as the merged
            // row; otherwise the page the user acted on is stale and the merge is refused.
            if (sources.Count != ids.Length ||
                sources.Any(source =>
                    !string.Equals(source.AppName, mergedEvent.AppName, StringComparison.OrdinalIgnoreCase) ||
                    source.Source != mergedEvent.Source))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }

            await using (var idCheck = conn.CreateCommand())
            {
                idCheck.Transaction = tx;
                idCheck.CommandText = "SELECT 1 FROM events WHERE id = $id LIMIT 1;";
                idCheck.Parameters.AddWithValue("$id", mergedEvent.Id);
                if (await idCheck.ExecuteScalarAsync(ct) is not null)
                {
                    // InsertEventRow uses INSERT OR REPLACE (capture idempotency); never let a
                    // synthesized merge id replace a real captured event.
                    await tx.RollbackAsync(CancellationToken.None);
                    return false;
                }
            }

            await InsertEventRowAsync(conn, tx, mergedEvent, mediaUpserted: false, ct);

            int hidden;
            await using (var hideCmd = conn.CreateCommand())
            {
                hideCmd.Transaction = tx;
                hideCmd.CommandText = $"""
                    UPDATE events
                    SET merged_into_event_id = $mergedId
                    WHERE id IN ({BuildIdPlaceholders(ids)})
                      AND deleted_at_utc IS NULL
                      AND merged_into_event_id IS NULL;
                    """;
                hideCmd.Parameters.AddWithValue("$mergedId", mergedEvent.Id);
                AddIdParameters(hideCmd, ids);
                hidden = await hideCmd.ExecuteNonQueryAsync(ct);
            }

            if (hidden != ids.Length)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }

            await DeleteDerivedVectorRowsAsync(conn, tx, ids, ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> UndoMergeAsync(string mergedEventId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedEventId);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            string? metadataJson = null;
            await using (var readCmd = conn.CreateCommand())
            {
                readCmd.Transaction = tx;
                readCmd.CommandText = """
                    SELECT metadata_json
                    FROM events
                    WHERE id = $id
                      AND deleted_at_utc IS NULL
                      AND merged_into_event_id IS NULL;
                    """;
                readCmd.Parameters.AddWithValue("$id", mergedEventId);
                metadataJson = await readCmd.ExecuteScalarAsync(ct) as string;
            }

            if (metadataJson is null || !IsMergeEvent(metadataJson))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }

            int restored;
            await using (var restoreCmd = conn.CreateCommand())
            {
                restoreCmd.Transaction = tx;
                restoreCmd.CommandText = """
                    UPDATE events
                    SET merged_into_event_id = NULL
                    WHERE merged_into_event_id = $id;
                    """;
                restoreCmd.Parameters.AddWithValue("$id", mergedEventId);
                restored = await restoreCmd.ExecuteNonQueryAsync(ct);
            }

            if (restored == 0)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }

            await using (var deleteCmd = conn.CreateCommand())
            {
                deleteCmd.Transaction = tx;
                deleteCmd.CommandText = "DELETE FROM events WHERE id = $id;";
                deleteCmd.Parameters.AddWithValue("$id", mergedEventId);
                await deleteCmd.ExecuteNonQueryAsync(ct);
            }

            await DeleteDerivedVectorRowsAsync(conn, tx, [mergedEventId], ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> SetMeetingMarkerAsync(string eventId, bool marked, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            string? metadataJson;
            await using (var readCmd = conn.CreateCommand())
            {
                readCmd.Transaction = tx;
                readCmd.CommandText = """
                    SELECT metadata_json
                    FROM events
                    WHERE id = $id
                      AND deleted_at_utc IS NULL
                      AND merged_into_event_id IS NULL;
                    """;
                readCmd.Parameters.AddWithValue("$id", eventId);
                metadataJson = await readCmd.ExecuteScalarAsync(ct) as string;
            }

            if (metadataJson is null)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }

            var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson)
                           ?? new Dictionary<string, string>(StringComparer.Ordinal);
            if (marked)
            {
                metadata[MeetingMetadata.ManualKey] = MeetingMetadata.ManualValue;
            }
            else
            {
                metadata.Remove(MeetingMetadata.ManualKey);
            }

            int updated;
            await using (var updateCmd = conn.CreateCommand())
            {
                updateCmd.Transaction = tx;
                updateCmd.CommandText = """
                    UPDATE events
                    SET metadata_json = $meta
                    WHERE id = $id
                      AND deleted_at_utc IS NULL
                      AND merged_into_event_id IS NULL;
                    """;
                updateCmd.Parameters.AddWithValue("$meta", JsonSerializer.Serialize(metadata));
                updateCmd.Parameters.AddWithValue("$id", eventId);
                updated = await updateCmd.ExecuteNonQueryAsync(ct);
            }

            if (updated == 0)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return false;
            }

            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<string>> ListAppNamesAsync(DateOnly localDate, CancellationToken ct)
    {
        var apps = new List<string>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT app_name
            FROM events
            WHERE local_date = $date AND deleted_at_utc IS NULL AND merged_into_event_id IS NULL
            ORDER BY app_name COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$date", localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            apps.Add(reader.GetString(0));
        }

        return apps;
    }

    public async Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct)
    {
        var dateStr = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        var contentIds = new List<string>();
        await using (var findCmd = conn.CreateCommand())
        {
            findCmd.Transaction = tx;
            findCmd.CommandText = "SELECT media_id FROM events WHERE local_date = $date AND media_id IS NOT NULL;";
            findCmd.Parameters.AddWithValue("$date", dateStr);
            await using var reader = await findCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                contentIds.Add(reader.GetString(0));
            }
        }

        int deleted;
        await using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM events WHERE local_date = $date;";
            delCmd.Parameters.AddWithValue("$date", dateStr);
            deleted = await delCmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var contentId in contentIds)
        {
            await _mediaStore.DecrementRefInTransactionAsync(conn, tx, contentId, ct);
        }

        await tx.CommitAsync(ct);
        return deleted;
    }

    private static string BuildIdPlaceholders(string[] ids) =>
        string.Join(", ", ids.Select((_, index) => $"$id{index}"));

    private static void AddIdParameters(SqliteCommand command, string[] ids)
    {
        for (var index = 0; index < ids.Length; index++)
        {
            command.Parameters.AddWithValue($"$id{index}", ids[index]);
        }
    }

    private static bool IsMergeEvent(string metadataJson)
    {
        try
        {
            var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson);
            return metadata is not null &&
                   metadata.TryGetValue(EventMergeMetadata.VersionKey, out var version) &&
                   !string.IsNullOrWhiteSpace(version);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes derived vector rows inside the caller's transaction. The vec0 table is virtual
    /// and may not exist (SQLite without the extension), so it is checked and
    /// any failure falls back to the encrypted SIMD index.
    /// </summary>
    private static async Task DeleteDerivedVectorRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string[] eventIds,
        CancellationToken ct)
    {
        if (eventIds.Length == 0)
        {
            return;
        }

        var placeholders = BuildIdPlaceholders(eventIds);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM event_embeddings WHERE event_id IN ({placeholders});";
            AddIdParameters(cmd, eventIds);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var tableCheck = conn.CreateCommand())
        {
            tableCheck.Transaction = tx;
            tableCheck.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'vec_events' LIMIT 1;";
            if (await tableCheck.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM vec_events WHERE event_id IN ({placeholders});";
            AddIdParameters(cmd, eventIds);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqliteException ex)
        {
            // The derived vec0 index is rebuilt lazily; the encrypted fallback stays correct.
            SuppressedExceptionLog.Trace("Storage.Sqlite.SqliteEventRepository.DeleteDerivedVectorRows.vec0", ex);
        }
    }

    private async Task InsertEventRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ActivityEvent ev,
        bool mediaUpserted,
        CancellationToken ct)
    {
        string? existingMediaId = null;
        string? existingApp = null;
        string? existingTitle = null;
        string? existingText = null;
        string? existingSummary = null;

        await using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT media_id, app_name, window_title, extracted_text, summary
                FROM events
                WHERE id = $id;
                """;
            read.Parameters.AddWithValue("$id", ev.Id);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                existingMediaId = reader.IsDBNull(0) ? null : reader.GetString(0);
                existingApp = reader.GetString(1);
                existingTitle = reader.GetString(2);
                existingText = reader.IsDBNull(3) ? null : reader.GetString(3);
                existingSummary = reader.IsDBNull(4) ? null : reader.GetString(4);
            }
        }

        // The media upsert above incremented the new blob. An idempotent re-insert of the same
        // event must not inflate the count, and replacing or clearing media must release the old blob.
        // A caller that reuses an existing MediaRef without raw bytes did not increment anything,
        // so that reference is left untouched.
        if (existingMediaId is not null && (mediaUpserted || ev.MediaRef is null))
        {
            _ = await _mediaStore.DecrementRefInTransactionAsync(conn, tx, existingMediaId, ct);
        }

        var contentChanged = existingApp is not null &&
                             (!string.Equals(existingApp, ev.AppName, StringComparison.Ordinal) ||
                              !string.Equals(existingTitle, ev.WindowTitle, StringComparison.Ordinal) ||
                              !string.Equals(existingText, ev.ExtractedText, StringComparison.Ordinal) ||
                              !string.Equals(existingSummary, ev.Summary, StringComparison.Ordinal));
        if (contentChanged)
        {
            // The encrypted fallback and the derived vec0 index must be rebuilt from the new text.
            await DeleteDerivedVectorRowsAsync(conn, tx, [ev.Id], ct);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO events (
                id, occurred_at_utc, ended_at_utc, local_date, time_zone_id, utc_offset_minutes,
                source, app_name, window_title, extracted_text, summary, media_id, privacy, metadata_json
            ) VALUES (
                $id, $utc, $endedUtc, $localDate, $tzId, $offsetMin,
                $source, $app, $title, $text, $summary, $mediaId, $privacy, $meta
            )
            ON CONFLICT(id) DO UPDATE SET
                occurred_at_utc = excluded.occurred_at_utc,
                ended_at_utc = excluded.ended_at_utc,
                local_date = excluded.local_date,
                time_zone_id = excluded.time_zone_id,
                utc_offset_minutes = excluded.utc_offset_minutes,
                source = excluded.source,
                app_name = excluded.app_name,
                window_title = excluded.window_title,
                extracted_text = excluded.extracted_text,
                summary = excluded.summary,
                media_id = excluded.media_id,
                privacy = excluded.privacy,
                metadata_json = excluded.metadata_json;
            """;
        cmd.Parameters.AddWithValue("$id", ev.Id);
        cmd.Parameters.AddWithValue("$utc", ev.Timestamp.OccurredAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$endedUtc", ev.EndedAtUtc.HasValue ? ev.EndedAtUtc.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$localDate", ev.Timestamp.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$tzId", ev.Timestamp.TimeZoneId);
        cmd.Parameters.AddWithValue("$offsetMin", ev.Timestamp.UtcOffsetMinutes);
        cmd.Parameters.AddWithValue("$source", (int)ev.Source);
        cmd.Parameters.AddWithValue("$app", ev.AppName);
        cmd.Parameters.AddWithValue("$title", ev.WindowTitle);
        cmd.Parameters.AddWithValue("$text", (object?)ev.ExtractedText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$summary", (object?)ev.Summary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mediaId", (object?)ev.MediaRef?.ContentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$privacy", (int)ev.Privacy);
        cmd.Parameters.AddWithValue("$meta", JsonSerializer.Serialize(ev.Metadata));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ToFtsPhrase(string keyword) =>
        "\"" + keyword.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static ActivityEvent ReadEvent(SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var occurredUtc = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var endedUtc = reader.IsDBNull(2)
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var localDate = DateOnly.ParseExact(reader.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var tzId = reader.GetString(4);
        var offsetMin = reader.GetInt32(5);
        var source = (SourceKind)reader.GetInt32(6);
        var appName = reader.GetString(7);
        var windowTitle = reader.GetString(8);
        var extractedText = reader.IsDBNull(9) ? null : reader.GetString(9);
        var summary = reader.IsDBNull(10) ? null : reader.GetString(10);
        var privacy = (PrivacyLevel)reader.GetInt32(11);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(12))
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        ContentRef? contentRef = null;
        ulong? phash = null;
        if (!reader.IsDBNull(13))
        {
            var cId = reader.GetString(13);
            var cKind = (ContentKind)reader.GetInt32(14);
            var cSha = reader.GetString(15);
            var cLen = reader.GetInt64(16);
            var cCreated = DateTimeOffset.Parse(reader.GetString(17), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var cExpires = reader.IsDBNull(18)
                ? (DateTimeOffset?)null
                : DateTimeOffset.Parse(reader.GetString(18), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var cPhash = reader.IsDBNull(19)
                ? (ulong?)null
                : ulong.Parse(reader.GetString(19), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

            contentRef = new ContentRef(cId, cKind, cSha, cLen, cCreated, cExpires, cPhash);
            phash = cPhash;
        }

        return new ActivityEvent(
            id,
            OccurredTimestamp.FromStored(occurredUtc, localDate, tzId, offsetMin),
            source,
            appName,
            windowTitle,
            extractedText,
            summary,
            contentRef,
            phash,
            privacy,
            endedUtc,
            metadata);
    }
}
