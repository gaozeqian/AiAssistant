using System.Globalization;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using AiAssistant.Application.Diagnostics;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Exceptions;
using AiAssistant.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Vectors;

/// <summary>
/// Isolated IVectorIndex implementation supporting SQLite3MC + sqlite-vec (vec0) joint execution
/// with guaranteed encrypted-table SIMD cosine similarity persistence and full index rebuild (ADR-0004).
/// </summary>
public sealed class HybridSqliteVectorIndex(EncryptedSqliteConnectionFactory connectionFactory)
    : IVectorIndex, IStagedVectorIndex, IDisposable
{
    private const string PrimaryIndexName = VectorIndexNames.Primary;

    private readonly SemaphoreSlim _vecSchemaGate = new(1, 1);
    private bool _vecSchemaChecked;

    public void Dispose()
    {
        _vecSchemaGate.Dispose();
        GC.SuppressFinalize(this);
    }

    public async Task<VectorIndexMetadata> GetMetadataAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        var model = await ReadActiveModelAsync(conn, ct);

        long count;
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = "SELECT count(*) FROM event_vectors;";
            count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        return new VectorIndexMetadata(
            connectionFactory.VectorBackendDiagnostic,
            connectionFactory.IsNativeSqliteVecLoaded,
            model,
            count);
    }

    public async Task UpsertAsync(
        string eventId,
        ReadOnlyMemory<float> embedding,
        VectorModelDescriptor model,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentNullException.ThrowIfNull(model);

        if (embedding.Length != model.Dimensions || model.Dimensions <= 0)
        {
            throw new ArgumentException(
                $"Embedding length ({embedding.Length}) does not match declared model dimensions ({model.Dimensions}).",
                nameof(embedding));
        }

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        var existingModel = await ReadActiveModelAsync(conn, ct, tx);
        if (existingModel is not null &&
            (existingModel.Dimensions != model.Dimensions ||
             !string.Equals(existingModel.ModelId, model.ModelId, StringComparison.Ordinal)))
        {
            // An empty index carries no vectors that could be misread, so a model switch is safe
            // (for example after the user purged every event and then changed the embedding model).
            long existingCount;
            await using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT count(*) FROM event_vectors;";
                existingCount = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }

            if (existingCount > 0)
            {
                throw new StorageIntegrityException(
                    $"Vector index is configured for '{existingModel.ModelId}' ({existingModel.Dimensions}d). Call RebuildAsync before writing '{model.ModelId}' ({model.Dimensions}d) vectors.");
            }
        }

        await UpsertModelMetaAsync(conn, tx, model, connectionFactory.VectorBackendDiagnostic, ct);
        var metadata = await ReadEventMetadataAsync(conn, tx, eventId, ct);
        await UpsertVectorRowAsync(
            conn,
            tx,
            eventId,
            metadata.LocalDate,
            metadata.AppName,
            embedding,
            model.Dimensions,
            connectionFactory.IsNativeSqliteVecLoaded,
            ct);

        await tx.CommitAsync(ct);
    }

    public Task<IReadOnlyList<VectorSearchHit>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        int topK,
        CancellationToken ct) =>
        SearchAsync(queryEmbedding, topK, VectorSearchFilter.Empty, ct);

    public async Task<IReadOnlyList<VectorSearchHit>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        int topK,
        VectorSearchFilter filter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        if (topK <= 0 || queryEmbedding.IsEmpty)
        {
            return [];
        }

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        var activeModel = await ReadActiveModelAsync(conn, ct);
        if (activeModel is null)
        {
            return [];
        }

        // A staged rebuild targets a different model. Until its atomic swap, returning live
        // vectors would mix spaces and produce confidently wrong neighbors; degrade to keyword.
        var stagingModel = await ReadModelAsync(conn, VectorIndexNames.Staging, tx: null, ct);
        if (stagingModel is not null && !Matches(activeModel, stagingModel))
        {
            return [];
        }

        if (queryEmbedding.Length != activeModel.Dimensions)
        {
            throw new ArgumentException(
                $"Query embedding dimensions ({queryEmbedding.Length}) do not match index dimensions ({activeModel.Dimensions}).",
                nameof(queryEmbedding));
        }

        if (connectionFactory.IsNativeSqliteVecLoaded)
        {
            try
            {
                var vecHits = await SearchVec0Async(conn, activeModel, queryEmbedding, topK, filter, ct);
                if (vecHits is not null)
                {
                    return vecHits;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SuppressedExceptionLog.Trace("Storage.Vectors.HybridSqliteVectorIndex.SearchVec0", ex);
            }
        }

        // Encrypted SIMD scan over event_vectors guarantees identical cosine scores across all OS/RIDs
        // while keeping every vector page encrypted inside SQLite3MC. This is the correctness fallback
        // when vec0 is unavailable, incomplete, or fails.
        return await SearchEncryptedSimdAsync(conn, queryEmbedding, topK, filter, ct);
    }

    private static readonly SemaphoreSlim VecBackfillGate = new(1, 1);

    private async Task<IReadOnlyList<VectorSearchHit>?> SearchVec0Async(
        SqliteConnection conn,
        VectorModelDescriptor activeModel,
        ReadOnlyMemory<float> queryEmbedding,
        int topK,
        VectorSearchFilter filter,
        CancellationToken ct)
    {
        await EnsureVecEventsSchemaAsync(conn, null, ct);
        if (!await VecTableExistsAsync(conn, ct))
        {
            if (await CountEventVectorsAsync(conn, ct) == 0)
            {
                return null;
            }

            await BackfillVec0Async(conn, activeModel, ct);
        }

        var (vecCount, totalCount) = await ReadIndexCountsAsync(conn, ct);
        if (vecCount < totalCount)
        {
            await VecBackfillGate.WaitAsync(ct);
            try
            {
                await BackfillVec0Async(conn, activeModel, ct);
            }
            finally
            {
                VecBackfillGate.Release();
            }

            (vecCount, totalCount) = await ReadIndexCountsAsync(conn, ct);
        }

        if (vecCount == 0 || vecCount < totalCount)
        {
            return null;
        }

        var clauses = new List<string> { "embedding MATCH $query", "k = $k" };
        await using var cmd = conn.CreateCommand();
        cmd.Parameters.AddWithValue("$query", MemoryMarshal.AsBytes(queryEmbedding.Span).ToArray());
        cmd.Parameters.AddWithValue("$k", topK);
        AddFilterClauses(cmd, clauses, filter, string.Empty);
        cmd.CommandText = $"SELECT event_id, distance FROM vec_events WHERE {string.Join(" AND ", clauses)};";

        var hits = new List<VectorSearchHit>(topK);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var eventId = reader.GetString(0);
            var distance = reader.GetDouble(1);
            var score = (float)Math.Clamp(1.0 - distance, -1.0, 1.0);
            hits.Add(new VectorSearchHit(eventId, score));
        }

        return hits;
    }

    private static async Task<(long VecCount, long TotalCount)> ReadIndexCountsAsync(
        SqliteConnection conn,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT count(*) FROM vec_events), (SELECT count(*) FROM event_vectors);";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? (reader.GetInt64(0), reader.GetInt64(1))
            : (0, 0);
    }

    private static async Task<bool> VecTableExistsAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'vec_events' LIMIT 1;";
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<long> CountEventVectorsAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM event_vectors;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private async Task EnsureVecEventsSchemaAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CancellationToken ct)
    {
        if (_vecSchemaChecked)
        {
            return;
        }

        await _vecSchemaGate.WaitAsync(ct);
        try
        {
            if (_vecSchemaChecked)
            {
                return;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = 'vec_events' LIMIT 1;";
            var sql = (string?)await cmd.ExecuteScalarAsync(ct);
            if (sql is null)
            {
                _vecSchemaChecked = true;
                return;
            }

            if (sql.Contains("local_date", StringComparison.OrdinalIgnoreCase) &&
                sql.Contains("distance_metric=cosine", StringComparison.OrdinalIgnoreCase))
            {
                _vecSchemaChecked = true;
                return;
            }

            await using var drop = conn.CreateCommand();
            drop.Transaction = tx;
            drop.CommandText = "DROP TABLE IF EXISTS vec_events;";
            await drop.ExecuteNonQueryAsync(ct);
            _vecSchemaChecked = true;
        }
        finally
        {
            _vecSchemaGate.Release();
        }
    }

    private static async Task BackfillVec0Async(
        SqliteConnection conn,
        VectorModelDescriptor model,
        CancellationToken ct)
    {
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using (var dropCmd = conn.CreateCommand())
        {
            dropCmd.Transaction = tx;
            dropCmd.CommandText = "DROP TABLE IF EXISTS vec_events;";
            await dropCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var createCmd = conn.CreateCommand())
        {
            createCmd.Transaction = tx;
            createCmd.CommandText = $"CREATE VIRTUAL TABLE vec_events USING vec0(event_id TEXT PRIMARY KEY, local_date TEXT, app_name TEXT, embedding float[{model.Dimensions}] distance_metric=cosine);";
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        var lastId = string.Empty;
        while (true)
        {
            var batch = new List<(string EventId, byte[] Blob, string LocalDate, string AppName)>(512);
            await using (var readCmd = conn.CreateCommand())
            {
                readCmd.Transaction = tx;
                readCmd.CommandText = """
                    SELECT v.event_id, v.embedding_blob, e.local_date, e.app_name
                    FROM event_vectors v
                    JOIN events e ON e.id = v.event_id
                    WHERE v.event_id > $lastId
                    ORDER BY v.event_id
                    LIMIT 512;
                    """;
                readCmd.Parameters.AddWithValue("$lastId", lastId);
                await using var reader = await readCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    batch.Add((
                        reader.GetString(0),
                        (byte[])reader.GetValue(1),
                        reader.GetString(2),
                        reader.GetString(3)));
                }
            }

            if (batch.Count == 0)
            {
                break;
            }

            await using (var insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = "INSERT INTO vec_events(event_id, local_date, app_name, embedding) VALUES ($id, $date, $app, $vec);";
                foreach (var row in batch)
                {
                    insertCmd.Parameters.Clear();
                    insertCmd.Parameters.AddWithValue("$id", row.EventId);
                    insertCmd.Parameters.AddWithValue("$date", row.LocalDate);
                    insertCmd.Parameters.AddWithValue("$app", row.AppName);
                    insertCmd.Parameters.AddWithValue("$vec", row.Blob);
                    await insertCmd.ExecuteNonQueryAsync(ct);
                }
            }

            lastId = batch[^1].EventId;
        }

        await tx.CommitAsync(ct);
    }

    private static void AddFilterClauses(
        SqliteCommand cmd,
        List<string> clauses,
        VectorSearchFilter filter,
        string columnPrefix)
    {
        if (filter.FromLocalDate.HasValue)
        {
            clauses.Add($"{columnPrefix}local_date >= $fromLocalDate");
            cmd.Parameters.AddWithValue(
                "$fromLocalDate",
                filter.FromLocalDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (filter.ToLocalDate.HasValue)
        {
            clauses.Add($"{columnPrefix}local_date <= $toLocalDate");
            cmd.Parameters.AddWithValue(
                "$toLocalDate",
                filter.ToLocalDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (filter.AppNames is { Count: > 0 })
        {
            var appNames = filter.AppNames.OrderBy(name => name, StringComparer.Ordinal).ToArray();
            var placeholders = new string[appNames.Length];
            for (var i = 0; i < appNames.Length; i++)
            {
                placeholders[i] = "$app" + i.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.AddWithValue(placeholders[i], appNames[i]);
            }

            clauses.Add($"{columnPrefix}app_name IN ({string.Join(", ", placeholders)})");
        }
    }

    private static async Task<IReadOnlyList<VectorSearchHit>> SearchEncryptedSimdAsync(
        SqliteConnection conn,
        ReadOnlyMemory<float> queryEmbedding,
        int topK,
        VectorSearchFilter filter,
        CancellationToken ct)
    {
        var clauses = new List<string>();
        await using var cmd = conn.CreateCommand();
        AddFilterClauses(cmd, clauses, filter, "e.");
        cmd.CommandText = clauses.Count == 0
            ? "SELECT event_id, embedding_blob FROM event_vectors;"
            : $"""
                SELECT v.event_id, v.embedding_blob
                FROM event_vectors v
                JOIN events e ON e.id = v.event_id
                WHERE {string.Join(" AND ", clauses)};
                """;

        var queryArray = queryEmbedding.ToArray();
        var hits = new List<VectorSearchHit>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var eventId = reader.GetString(0);
            var rawBytes = (byte[])reader.GetValue(1);
            var candidateFloats = MemoryMarshal.Cast<byte, float>(rawBytes.AsSpan());
            if (candidateFloats.Length != queryArray.Length)
            {
                continue;
            }

            var similarity = TensorPrimitives.CosineSimilarity(queryArray, candidateFloats);
            if (!float.IsNaN(similarity))
            {
                hits.Add(new VectorSearchHit(eventId, similarity));
            }
        }

        return hits
            .OrderByDescending(h => h.Score)
            .Take(topK)
            .ToArray();
    }

    public async Task RebuildAsync(
        VectorModelDescriptor targetModel,
        Func<CancellationToken, IAsyncEnumerable<(string EventId, ReadOnlyMemory<float> Embedding)>> generator,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targetModel);
        ArgumentNullException.ThrowIfNull(generator);

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using (var clearCmd = conn.CreateCommand())
        {
            clearCmd.Transaction = tx;
            clearCmd.CommandText = "DELETE FROM event_vectors;";
            await clearCmd.ExecuteNonQueryAsync(ct);
        }

        if (connectionFactory.IsNativeSqliteVecLoaded)
        {
            await using var dropVecCmd = conn.CreateCommand();
            dropVecCmd.Transaction = tx;
            dropVecCmd.CommandText = "DROP TABLE IF EXISTS vec_events;";
            await dropVecCmd.ExecuteNonQueryAsync(ct);
        }

        await UpsertModelMetaAsync(conn, tx, targetModel, connectionFactory.VectorBackendDiagnostic, ct);

        await foreach (var (eventId, embedding) in generator(ct))
        {
            if (embedding.Length != targetModel.Dimensions)
            {
                throw new ArgumentException($"Generated embedding for '{eventId}' has {embedding.Length} dimensions; expected {targetModel.Dimensions}.");
            }

            var metadata = await ReadEventMetadataAsync(conn, tx, eventId, ct);
            await UpsertVectorRowAsync(
                conn,
                tx,
                eventId,
                metadata.LocalDate,
                metadata.AppName,
                embedding,
                targetModel.Dimensions,
                connectionFactory.IsNativeSqliteVecLoaded,
                ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task BeginStagedRebuildAsync(VectorModelDescriptor targetModel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targetModel);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using (var createCmd = conn.CreateCommand())
        {
            createCmd.Transaction = tx;
            createCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS event_vectors_staging (
                    event_id TEXT PRIMARY KEY REFERENCES events(id) ON DELETE CASCADE,
                    embedding_blob BLOB NOT NULL,
                    norm REAL NOT NULL
                );
                DELETE FROM event_vectors_staging;
                """;
            await createCmd.ExecuteNonQueryAsync(ct);
        }

        await UpsertModelMetaAsync(
            conn,
            tx,
            VectorIndexNames.Staging,
            targetModel,
            connectionFactory.VectorBackendDiagnostic,
            ct);
        await tx.CommitAsync(ct);
    }

    public async Task UpsertStagedAsync(
        string eventId,
        ReadOnlyMemory<float> embedding,
        VectorModelDescriptor model,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentNullException.ThrowIfNull(model);
        if (embedding.Length != model.Dimensions)
        {
            throw new ArgumentException(
                $"Embedding for '{eventId}' has {embedding.Length} dimensions; expected {model.Dimensions}.",
                nameof(embedding));
        }

        var bytes = MemoryMarshal.AsBytes(embedding.Span).ToArray();
        var norm = TensorPrimitives.Norm(embedding.Span);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        var stagedModel = await ReadModelAsync(conn, VectorIndexNames.Staging, tx, ct);
        if (stagedModel is null || !Matches(stagedModel, model))
        {
            throw new StorageIntegrityException(
                "Staged vector rebuild target is missing or changed; restart the rebuild.");
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO event_vectors_staging(event_id, embedding_blob, norm)
                VALUES ($id, $blob, $norm)
                ON CONFLICT(event_id) DO UPDATE SET
                    embedding_blob = excluded.embedding_blob,
                    norm = excluded.norm;
                """;
            cmd.Parameters.AddWithValue("$id", eventId);
            cmd.Parameters.AddWithValue("$blob", bytes);
            cmd.Parameters.AddWithValue("$norm", norm);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task CommitStagedRebuildAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        var stagedModel = await ReadModelAsync(conn, VectorIndexNames.Staging, tx, ct)
            ?? throw new StorageIntegrityException("Staged vector rebuild has no target model; nothing to commit.");

        await using (var swapCmd = conn.CreateCommand())
        {
            swapCmd.Transaction = tx;
            // The live table is replaced inside this transaction, so readers see either the old
            // complete index or the new complete index, never a partially rebuilt one.
            swapCmd.CommandText = """
                DELETE FROM event_vectors;
                INSERT INTO event_vectors(event_id, embedding_blob, norm)
                SELECT event_id, embedding_blob, norm FROM event_vectors_staging;
                DELETE FROM event_vectors_staging;
                """;
            await swapCmd.ExecuteNonQueryAsync(ct);
        }

        await UpsertModelMetaAsync(
            conn,
            tx,
            PrimaryIndexName,
            stagedModel,
            connectionFactory.VectorBackendDiagnostic,
            ct);

        await using (var clearMetaCmd = conn.CreateCommand())
        {
            clearMetaCmd.Transaction = tx;
            clearMetaCmd.CommandText = "DELETE FROM vector_index_meta WHERE index_name = $name;";
            clearMetaCmd.Parameters.AddWithValue("$name", VectorIndexNames.Staging);
            await clearMetaCmd.ExecuteNonQueryAsync(ct);
        }

        if (connectionFactory.IsNativeSqliteVecLoaded)
        {
            // vec0 rows still carry the old model's vectors and no FK. Dropping the virtual table
            // forces a lazy backfill from the new event_vectors on the next vector query.
            await using var dropVecCmd = conn.CreateCommand();
            dropVecCmd.Transaction = tx;
            dropVecCmd.CommandText = "DROP TABLE IF EXISTS vec_events;";
            await dropVecCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    private static async Task<EventMetadata> ReadEventMetadataAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string eventId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT local_date, app_name FROM events WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", eventId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new EventMetadata(reader.GetString(0), reader.GetString(1))
            : new EventMetadata(string.Empty, string.Empty);
    }

    private readonly record struct EventMetadata(string LocalDate, string AppName);

    private static Task<VectorModelDescriptor?> ReadActiveModelAsync(
        SqliteConnection conn,
        CancellationToken ct,
        SqliteTransaction? tx = null) =>
        ReadModelAsync(conn, PrimaryIndexName, tx, ct);

    private static async Task<VectorModelDescriptor?> ReadModelAsync(
        SqliteConnection conn,
        string indexName,
        SqliteTransaction? tx,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT model_id, model_version, dimensions
            FROM vector_index_meta
            WHERE index_name = $name;
            """;
        cmd.Parameters.AddWithValue("$name", indexName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new VectorModelDescriptor(reader.GetString(0), reader.GetString(1), reader.GetInt32(2));
    }

    private static bool Matches(VectorModelDescriptor left, VectorModelDescriptor right) =>
        left.Dimensions == right.Dimensions &&
        string.Equals(left.ModelId, right.ModelId, StringComparison.Ordinal) &&
        string.Equals(left.ModelVersion, right.ModelVersion, StringComparison.Ordinal);

    private static Task UpsertModelMetaAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        VectorModelDescriptor model,
        string backend,
        CancellationToken ct) =>
        UpsertModelMetaAsync(conn, tx, PrimaryIndexName, model, backend, ct);

    private static async Task UpsertModelMetaAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string indexName,
        VectorModelDescriptor model,
        string backend,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO vector_index_meta(index_name, model_id, model_version, dimensions, backend, updated_at_utc)
            VALUES ($name, $modelId, $version, $dims, $backend, strftime('%Y-%m-%dT%H:%M:%fZ','now'))
            ON CONFLICT(index_name) DO UPDATE SET
                model_id = excluded.model_id,
                model_version = excluded.model_version,
                dimensions = excluded.dimensions,
                backend = excluded.backend,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$name", indexName);
        cmd.Parameters.AddWithValue("$modelId", model.ModelId);
        cmd.Parameters.AddWithValue("$version", model.ModelVersion);
        cmd.Parameters.AddWithValue("$dims", model.Dimensions);
        cmd.Parameters.AddWithValue("$backend", backend);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task UpsertVectorRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string eventId,
        string localDate,
        string appName,
        ReadOnlyMemory<float> vector,
        int dimensions,
        bool syncNativeVec0,
        CancellationToken ct)
    {
        var bytes = MemoryMarshal.AsBytes(vector.Span).ToArray();
        var norm = TensorPrimitives.Norm(vector.Span);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO event_vectors(event_id, embedding_blob, norm)
                VALUES ($id, $blob, $norm)
                ON CONFLICT(event_id) DO UPDATE SET
                    embedding_blob = excluded.embedding_blob,
                    norm = excluded.norm;
                """;
            cmd.Parameters.AddWithValue("$id", eventId);
            cmd.Parameters.AddWithValue("$blob", bytes);
            cmd.Parameters.AddWithValue("$norm", norm);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        if (syncNativeVec0)
        {
            await EnsureVecEventsSchemaAsync(conn, tx, ct);

            await using var ensureVecCmd = conn.CreateCommand();
            ensureVecCmd.Transaction = tx;
            ensureVecCmd.CommandText = $"CREATE VIRTUAL TABLE IF NOT EXISTS vec_events USING vec0(event_id TEXT PRIMARY KEY, local_date TEXT, app_name TEXT, embedding float[{dimensions}] distance_metric=cosine);";
            await ensureVecCmd.ExecuteNonQueryAsync(ct);

            await using var delVecCmd = conn.CreateCommand();
            delVecCmd.Transaction = tx;
            delVecCmd.CommandText = "DELETE FROM vec_events WHERE event_id = $id;";
            delVecCmd.Parameters.AddWithValue("$id", eventId);
            await delVecCmd.ExecuteNonQueryAsync(ct);

            await using var insVecCmd = conn.CreateCommand();
            insVecCmd.Transaction = tx;
            insVecCmd.CommandText = "INSERT INTO vec_events(event_id, local_date, app_name, embedding) VALUES ($id, $date, $app, $vec);";
            insVecCmd.Parameters.AddWithValue("$id", eventId);
            insVecCmd.Parameters.AddWithValue("$date", localDate);
            insVecCmd.Parameters.AddWithValue("$app", appName);
            insVecCmd.Parameters.AddWithValue("$vec", bytes);
            await insVecCmd.ExecuteNonQueryAsync(ct);
        }
    }
}
