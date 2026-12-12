using System.Globalization;
using AiAssistant.Application.Ports;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>Encrypted persistence for the embedding rebuild cursor.</summary>
public sealed class SqliteRebuildCheckpointStore(EncryptedSqliteConnectionFactory connectionFactory) : IRebuildCheckpointStore
{
    public async Task<RebuildCheckpoint?> GetAsync(string indexName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT model_id, model_version, dimensions, last_occurred_at_utc, last_event_id
            FROM embedding_rebuild_state
            WHERE index_name = $name;
            """;
        cmd.Parameters.AddWithValue("$name", indexName);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var lastOccurred = reader.IsDBNull(3)
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new RebuildCheckpoint(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            lastOccurred,
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public async Task SaveAsync(string indexName, RebuildCheckpoint checkpoint, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        ArgumentNullException.ThrowIfNull(checkpoint);

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO embedding_rebuild_state(
                index_name, model_id, model_version, dimensions,
                last_occurred_at_utc, last_event_id, updated_at_utc)
            VALUES ($name, $model, $version, $dims, $occurred, $eventId, strftime('%Y-%m-%dT%H:%M:%fZ','now'))
            ON CONFLICT(index_name) DO UPDATE SET
                model_id = excluded.model_id,
                model_version = excluded.model_version,
                dimensions = excluded.dimensions,
                last_occurred_at_utc = excluded.last_occurred_at_utc,
                last_event_id = excluded.last_event_id,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$name", indexName);
        cmd.Parameters.AddWithValue("$model", checkpoint.ModelId);
        cmd.Parameters.AddWithValue("$version", checkpoint.ModelVersion);
        cmd.Parameters.AddWithValue("$dims", checkpoint.Dimensions);
        cmd.Parameters.AddWithValue(
            "$occurred",
            checkpoint.LastOccurredAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$eventId",
            checkpoint.LastEventId ?? (object)DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearAsync(string indexName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM embedding_rebuild_state WHERE index_name = $name;";
        cmd.Parameters.AddWithValue("$name", indexName);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
