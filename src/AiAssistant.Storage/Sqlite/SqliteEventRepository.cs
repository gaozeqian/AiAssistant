using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.Text;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.Media;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Transactional SQLite3MC event repository ensuring events and AES-GCM media blobs become visible atomically.
/// </summary>
public sealed class SqliteEventRepository : IEventRepository, ISearchIndexMaintenance
{
    private readonly EncryptedSqliteConnectionFactory _connectionFactory;
    private readonly AesGcmMediaStore _mediaStore;

    public SqliteEventRepository(EncryptedSqliteConnectionFactory connectionFactory, AesGcmMediaStore mediaStore)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        ArgumentNullException.ThrowIfNull(mediaStore);
        _connectionFactory = connectionFactory;
        _mediaStore = mediaStore;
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

                    try
                    {
                        staged = await _mediaStore.StageEncryptedBlobAsync(writeReq, ct);
                        stagedBlobs.Add(staged);
                        ev = ev with { MediaRef = staged.Reference };
                    }
                    catch (StorageCapacityException)
                    {
                        // 媒体上限只该让这一帧"少存图"，不该连结构化记录一起丢：事件照常落库，
                        // 只失去媒体引用，并留下原因供诊断与报告对账。
                        ev = WithMediaSkipped(ev);
                    }
                }

                finalEvents.Add((ev, staged));
            }

            // 媒体配额已在 StageEncryptedBlobAsync 内逐条把关；这里不能再按整批拦一次，
            // 否则媒体满额时连"无媒体的普通事件"也会被拒，等于用配额换数据丢失。

            await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                foreach (var (ev, blob) in finalEvents)
                {
                    if (blob is not null)
                    {
                        await AesGcmMediaStore.UpsertContentRefAsync(conn, tx, blob, ct);
                    }

                    await InsertEventRowAsync(conn, tx, ev, ct);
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
        await foreach (var item in QueryEventsAsync(conn, null, query, ct))
        {
            yield return item;
        }
    }

    public async Task<ReportEvidenceSnapshot> ReadReportSnapshotAsync(
        DateOnly fromDate, DateOnly toDate, CancellationToken ct)
    {
        const int pageSize = 10_000;
        var query = new EventQuery(
            Limit: pageSize, FromLocalDate: fromDate, ToLocalDate: toDate, Descending: true);
        var events = new List<ActivityEvent>();
        long generation;

        await using (var conn = await _connectionFactory.OpenConnectionAsync(ct))
        {
            // 代际与事件一起读取，首次查询固定 WAL 快照，不占用写锁。
            await using var transaction = conn.BeginTransaction(deferred: true);
            generation = await ReportEvidenceDeletions.ReadGenerationAsync(transaction, fromDate, toDate, ct);
            while (true)
            {
                var start = events.Count;
                await foreach (var item in QueryEventsAsync(conn, transaction, query, ct))
                {
                    events.Add(item);
                }

                if (events.Count - start < pageSize)
                {
                    break;
                }

                var last = events[^1];
                query = query with { Before = new EventCursor(last.Timestamp.OccurredAtUtc, last.Id) };
            }

            await transaction.CommitAsync(ct);
        }

        return ReportEvidenceSnapshot.Create(events, ct) with { DeletionStamp = (fromDate, toDate, generation) };
    }

    public async Task<EventChangeToken?> ReadChangeTokenAsync(
        DateOnly fromDate, DateOnly toDate, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        // rowid 随每次插入递增；删除会改变行数，替换（INSERT OR REPLACE）会换掉 rowid，
        // 因此三者任一变化都意味着证据集合发生了变化。事件内容列不会被原地更新，
        // 唯一的 UPDATE 只清空 content_id，而它不在报告指纹里。
        cmd.CommandText = """
            SELECT COUNT(*), COALESCE(MAX(rowid), 0), MAX(occurred_at_utc)
            FROM events
            WHERE local_date >= $from AND local_date <= $to;
            """;
        cmd.Parameters.AddWithValue("$from", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new EventChangeToken(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private async IAsyncEnumerable<ActivityEvent> QueryEventsAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        EventQuery query,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;

        var clauses = new List<string>();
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
            var matchExpression = CjkSegmenter.ToMatchExpression(query.SearchKeyword);
            if (matchExpression.Length > 0 && await IsSearchIndexAvailableAsync(conn, transaction, ct))
            {
                clauses.Add("e.rowid IN (SELECT rowid FROM events_fts WHERE events_fts MATCH $fts)");
                cmd.Parameters.AddWithValue("$fts", matchExpression);
            }
            else
            {
                clauses.Add("(e.app_name LIKE $kw OR e.window_title LIKE $kw OR e.extracted_text LIKE $kw OR e.summary LIKE $kw)");
                cmd.Parameters.AddWithValue("$kw", $"%{query.SearchKeyword.Trim()}%");
            }
        }

        // 只读取严格早于游标的行；跨页数据一致性由调用方持有的读事务保证。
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
                e.source, e.app_name, e.window_title, e.extracted_text, e.summary, e.phash, e.privacy, e.metadata_json,
                c.content_id, c.kind, c.sha256_hex, c.plaintext_length, c.created_at_utc, c.expires_at_utc, c.phash
            FROM events e
            LEFT JOIN content_refs c ON e.content_id = c.content_id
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

    public async Task<ActivityEvent?> GetByIdAsync(string eventId, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                e.id, e.occurred_at_utc, e.ended_at_utc, e.local_date, e.time_zone_id, e.utc_offset_minutes,
                e.source, e.app_name, e.window_title, e.extracted_text, e.summary, e.phash, e.privacy, e.metadata_json,
                c.content_id, c.kind, c.sha256_hex, c.plaintext_length, c.created_at_utc, c.expires_at_utc, c.phash
            FROM events e
            LEFT JOIN content_refs c ON e.content_id = c.content_id
            WHERE e.id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadEvent(reader) : null;
    }

    /// <summary>
    /// One connection and one IN query per chunk. Retrieval asks for a whole candidate set at once;
    /// resolving it row by row re-opened (and re-decrypted) the encrypted database per hit.
    /// </summary>
    public async Task<IReadOnlyList<ActivityEvent>> GetByIdsAsync(
        IReadOnlyList<string> eventIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var ids = eventIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        var found = new Dictionary<string, ActivityEvent>(ids.Length, StringComparer.Ordinal);
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        foreach (var chunk in ids.Chunk(400))
        {
            await using var cmd = conn.CreateCommand();
            var placeholders = string.Join(", ", chunk.Select((_, index) => $"$id{index}"));
            cmd.CommandText = $"""
                SELECT
                    e.id, e.occurred_at_utc, e.ended_at_utc, e.local_date, e.time_zone_id, e.utc_offset_minutes,
                    e.source, e.app_name, e.window_title, e.extracted_text, e.summary, e.phash, e.privacy, e.metadata_json,
                    c.content_id, c.kind, c.sha256_hex, c.plaintext_length, c.created_at_utc, c.expires_at_utc, c.phash
                FROM events e
                LEFT JOIN content_refs c ON e.content_id = c.content_id
                WHERE e.id IN ({placeholders});
                """;
            for (var index = 0; index < chunk.Length; index++)
            {
                cmd.Parameters.AddWithValue($"$id{index}", chunk[index]);
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var item = ReadEvent(reader);
                found[item.Id] = item;
            }
        }

        // Keep the caller's ranking order; ids that no longer exist are simply absent.
        return ids.Where(found.ContainsKey).Select(id => found[id]).ToArray();
    }

    public async Task<IReadOnlyList<DateOnly>> ListActiveDatesAsync(CancellationToken ct)
    {
        var dates = new List<DateOnly>();
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT local_date FROM events ORDER BY local_date DESC;";

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            dates.Add(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        return dates;
    }

    public async Task<bool> DeleteEventAsync(string eventId, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        long rowid;
        string? contentId;
        DateOnly localDate;
        await using (var findCmd = conn.CreateCommand())
        {
            findCmd.Transaction = tx;
            findCmd.CommandText = "SELECT rowid, content_id, local_date FROM events WHERE id = $id;";
            findCmd.Parameters.AddWithValue("$id", eventId);
            await using var reader = await findCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return false;
            }

            rowid = reader.GetInt64(0);
            contentId = reader.IsDBNull(1) ? null : reader.GetString(1);
            localDate = DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        await using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM events WHERE id = $id;";
            delCmd.Parameters.AddWithValue("$id", eventId);
            await delCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var ftsCmd = conn.CreateCommand())
        {
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = "DELETE FROM events_fts WHERE rowid = $rowid;";
            ftsCmd.Parameters.AddWithValue("$rowid", rowid);
            await ftsCmd.ExecuteNonQueryAsync(ct);
        }

        string? releasedFile = null;
        if (contentId is not null)
        {
            (_, releasedFile) = await _mediaStore.DecrementRefInTransactionAsync(conn, tx, contentId, ct);
        }

        await ReportEvidenceDeletions.InvalidateDateAsync(tx, localDate, ct);
        await tx.CommitAsync(ct);
        if (releasedFile is not null)
        {
            AesGcmMediaStore.DeletePhysicalBlobQuietly(releasedFile);
        }

        return true;
    }

    public async Task<int> PurgeDateAsync(DateOnly localDate, CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        var (deleted, releasedFiles) = await PurgeDateInTransactionAsync(tx, localDate, ct);
        await ReportEvidenceDeletions.InvalidateDateAsync(tx, localDate, ct);
        await tx.CommitAsync(ct);
        foreach (var fullPath in releasedFiles)
        {
            AesGcmMediaStore.DeletePhysicalBlobQuietly(fullPath);
        }

        return deleted;
    }

    internal async Task<(int Deleted, IReadOnlyList<string> ReleasedFiles)> PurgeDateInTransactionAsync(
        SqliteTransaction tx, DateOnly localDate, CancellationToken ct)
    {
        var dateStr = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var conn = tx.Connection!;

        // 一次集合更新代替「逐条 content_id 查引用计数再改」：删除一整天的数据原本是 N 次
        // SELECT + N 次 UPDATE，全部压在一个写事务里，采集线程的落库会被一起阻塞。
        // 必须在删除 events 之前执行，否则子查询统计不到即将消失的引用。
        await using (var decrementCmd = conn.CreateCommand())
        {
            decrementCmd.Transaction = tx;
            decrementCmd.CommandText = """
                UPDATE content_refs
                SET ref_count = ref_count - (
                    SELECT COUNT(*)
                    FROM events
                    WHERE events.local_date = $date AND events.content_id = content_refs.content_id)
                WHERE content_id IN (
                    SELECT content_id FROM events
                    WHERE local_date = $date AND content_id IS NOT NULL);
                """;
            decrementCmd.Parameters.AddWithValue("$date", dateStr);
            await decrementCmd.ExecuteNonQueryAsync(ct);
        }

        // 归零的行在删除前先把物理路径收集出来，提交后再擦除文件。
        var releasedFiles = new List<string>();
        await using (var zeroCmd = conn.CreateCommand())
        {
            zeroCmd.Transaction = tx;
            zeroCmd.CommandText = "SELECT relative_path FROM content_refs WHERE ref_count <= 0;";
            await using var reader = await zeroCmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                releasedFiles.Add(Path.Combine(
                    _connectionFactory.Options.MediaDirectory, reader.GetString(0)));
            }
        }

        // FTS 行按 events 的 rowid 定位，必须早于 events 的删除。
        await using (var ftsCmd = conn.CreateCommand())
        {
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = "DELETE FROM events_fts WHERE rowid IN (SELECT rowid FROM events WHERE local_date = $date);";
            ftsCmd.Parameters.AddWithValue("$date", dateStr);
            await ftsCmd.ExecuteNonQueryAsync(ct);
        }

        int deleted;
        await using (var deleteCmd = conn.CreateCommand())
        {
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM events WHERE local_date = $date;";
            deleteCmd.Parameters.AddWithValue("$date", dateStr);
            deleted = await deleteCmd.ExecuteNonQueryAsync(ct);
        }

        // content_refs 必须在 events 之后删：events.content_id 有外键指向它，
        // 先删引用行会触发 FOREIGN KEY constraint failed。
        await using (var dropRefsCmd = conn.CreateCommand())
        {
            dropRefsCmd.Transaction = tx;
            dropRefsCmd.CommandText = "DELETE FROM content_refs WHERE ref_count <= 0;";
            await dropRefsCmd.ExecuteNonQueryAsync(ct);
        }

        return (deleted, releasedFiles);
    }

    /// <summary>Marks an event whose media was skipped because the media cap was reached.</summary>
    private static ActivityEvent WithMediaSkipped(ActivityEvent ev)
    {
        var metadata = new Dictionary<string, string>(ev.Metadata, StringComparer.Ordinal)
        {
            [MediaWriteMetadata.SkippedReason] = MediaWriteMetadata.SkippedStorageQuota
        };
        return ev with { Metadata = metadata };
    }

    private static async Task InsertEventRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ActivityEvent ev,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO events (
                id, occurred_at_utc, ended_at_utc, local_date, time_zone_id, utc_offset_minutes,
                source, app_name, window_title, extracted_text, summary, content_id, phash, privacy, metadata_json
            ) VALUES (
                $id, $utc, $endedUtc, $localDate, $tzId, $offsetMin,
                $source, $app, $title, $text, $summary, $contentId, $phash, $privacy, $meta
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
                content_id = excluded.content_id,
                phash = excluded.phash,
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
        cmd.Parameters.AddWithValue("$contentId", (object?)ev.MediaRef?.ContentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$phash", ev.PerceptualHash.HasValue
            ? ev.PerceptualHash.Value.ToString("x16", CultureInfo.InvariantCulture)
            : DBNull.Value);
        cmd.Parameters.AddWithValue("$privacy", (int)ev.Privacy);
        cmd.Parameters.AddWithValue("$meta", JsonSerializer.Serialize(ev.Metadata));
        // 原语句以分号结尾，必须先去掉再拼 RETURNING，否则是 "...; RETURNING rowid" 语法错误。
        cmd.CommandText = cmd.CommandText.TrimEnd().TrimEnd(';') + " RETURNING rowid;";

        var rowid = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await SyncSearchIndexAsync(conn, tx, rowid, ev, ct);
    }

    /// <summary>
    /// Mirrors one event into the FTS index. A contentless FTS5 table cannot UPDATE, so the row is
    /// removed and re-inserted; the indexed body is capped so a long OCR transcript cannot bloat the
    /// index. CJK runs are segmented per character — see <see cref="CjkSegmenter"/>.
    /// </summary>
    private static async Task SyncSearchIndexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long rowid,
        ActivityEvent ev,
        CancellationToken ct)
    {
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM events_fts WHERE rowid = $rowid;";
            del.Parameters.AddWithValue("$rowid", rowid);
            await del.ExecuteNonQueryAsync(ct);
        }

        var body = CjkSegmenter.Segment(BuildIndexBody(ev));
        if (body.Length == 0)
        {
            return;
        }

        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO events_fts(rowid, body) VALUES ($rowid, $body);";
        ins.Parameters.AddWithValue("$rowid", rowid);
        ins.Parameters.AddWithValue("$body", body);
        await ins.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Indexed body cap: keeps the per-character CJK index bounded on long transcripts.</summary>
    private const int MaxIndexedBodyChars = 4096;

    private static string BuildIndexBody(ActivityEvent ev)
    {
        var builder = new StringBuilder(ev.AppName.Length + ev.WindowTitle.Length + 64);
        builder.Append(ev.AppName).Append(' ').Append(ev.WindowTitle);
        if (!string.IsNullOrEmpty(ev.ExtractedText))
        {
            builder.Append(' ').Append(ev.ExtractedText);
        }

        if (!string.IsNullOrEmpty(ev.Summary))
        {
            builder.Append(' ').Append(ev.Summary);
        }

        return builder.Length <= MaxIndexedBodyChars
            ? builder.ToString()
            : builder.ToString(0, MaxIndexedBodyChars);
    }

    /// <summary>
    /// Fills the search index for events that predate it. Batched (500 rows per transaction) so a large
    /// history does not hold a write lock for the whole rebuild; a no-op when the index is already
    /// complete.
    /// </summary>
    public async Task<int> RebuildSearchIndexAsync(CancellationToken ct)
    {
        await using var conn = await _connectionFactory.OpenConnectionAsync(ct);

        long events;
        long indexed;
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT (SELECT COUNT(*) FROM events), (SELECT COUNT(*) FROM events_fts);";
            await using var reader = await countCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return 0;
            }

            events = reader.GetInt64(0);
            indexed = reader.GetInt64(1);
        }

        if (indexed >= events)
        {
            return 0;
        }

        await using (var clearCmd = conn.CreateCommand())
        {
            clearCmd.CommandText = "DELETE FROM events_fts;";
            await clearCmd.ExecuteNonQueryAsync(ct);
        }

        var total = 0;
        long lastRowid = 0;
        while (true)
        {
            var batch = new List<(long Rowid, string Body)>(500);
            await using (var readCmd = conn.CreateCommand())
            {
                readCmd.CommandText = """
                    SELECT rowid, app_name, window_title, COALESCE(extracted_text, ''), COALESCE(summary, '')
                    FROM events
                    WHERE rowid > $last
                    ORDER BY rowid
                    LIMIT 500;
                    """;
                readCmd.Parameters.AddWithValue("$last", lastRowid);
                await using var reader = await readCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    lastRowid = reader.GetInt64(0);
                    var body = CjkSegmenter.Segment(
                        $"{reader.GetString(1)} {reader.GetString(2)} {reader.GetString(3)} {reader.GetString(4)}");
                    batch.Add((lastRowid, body));
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            foreach (var (rowid, body) in batch)
            {
                if (body.Length == 0)
                {
                    continue;
                }

                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO events_fts(rowid, body) VALUES ($rowid, $body);";
                ins.Parameters.AddWithValue("$rowid", rowid);
                ins.Parameters.AddWithValue(
                    "$body",
                    body.Length <= MaxIndexedBodyChars ? body : body[..MaxIndexedBodyChars]);
                await ins.ExecuteNonQueryAsync(ct);
                total++;
            }

            await tx.CommitAsync(ct);
        }

        // Force the next query to re-evaluate coverage now that the index is complete.
        _searchIndexProbed = false;
        return total;
    }

    private bool _searchIndexProbed;
    private bool _searchIndexAvailable;

    /// <summary>
    /// The FTS index is used only when it covers every event row. A database upgraded from an older
    /// schema starts with an empty index, and silently returning fewer results is worse than the
    /// slower LIKE scan, so the count parity is checked once per repository instance.
    /// </summary>
    private async Task<bool> IsSearchIndexAvailableAsync(
        SqliteConnection conn,
        SqliteTransaction? transaction,
        CancellationToken ct)
    {
        if (_searchIndexProbed)
        {
            return _searchIndexAvailable;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT CASE
                WHEN EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'events_fts')
                THEN (SELECT COUNT(*) FROM events_fts) >= (SELECT COUNT(*) FROM events)
                ELSE 0
            END;
            """;
        var value = await cmd.ExecuteScalarAsync(ct);
        _searchIndexAvailable = value is not null and not DBNull &&
                                Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
        _searchIndexProbed = true;
        return _searchIndexAvailable;
    }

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
        var phash = reader.IsDBNull(11) ? (ulong?)null : ulong.Parse(reader.GetString(11), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var privacy = (PrivacyLevel)reader.GetInt32(12);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(13))
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        ContentRef? contentRef = null;
        if (!reader.IsDBNull(14))
        {
            var cId = reader.GetString(14);
            var cKind = (ContentKind)reader.GetInt32(15);
            var cSha = reader.GetString(16);
            var cLen = reader.GetInt64(17);
            var cCreated = DateTimeOffset.Parse(reader.GetString(18), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var cExpires = reader.IsDBNull(19)
                ? (DateTimeOffset?)null
                : DateTimeOffset.Parse(reader.GetString(19), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var cPhash = reader.IsDBNull(20)
                ? (ulong?)null
                : ulong.Parse(reader.GetString(20), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

            contentRef = new ContentRef(cId, cKind, cSha, cLen, cCreated, cExpires, cPhash);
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
