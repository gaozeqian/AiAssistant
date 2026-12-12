using System.Security.Cryptography;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class StorageSchemaTests : IDisposable
{
    private readonly string _tempRoot = TempArtifactDirectory.CreatePath("storage-schema");

    public StorageSchemaTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort test cleanup
        }
    }

    [Fact]
    public async Task Initialize_CreatesSingleBaseline_WithExpectedTablesIndexesAndTriggers()
    {
        var factory = CreateFactory("baseline");
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);

        await using var conn = await factory.OpenConnectionAsync(CancellationToken.None);
        var version = await StorageSchema.GetVersionAsync(conn, CancellationToken.None);
        Assert.Equal(SchemaVersion.Current.Number, version.Number);
        Assert.Equal("S20_Baseline", version.Name);

        string[] tables =
        [
            "schema_info", "media_blobs", "events", "reports", "report_jobs", "voice_commands",
            "embedding_index_meta", "event_embeddings", "event_embeddings_staging",
            "embedding_rebuild_state", "projects", "project_rules", "event_project_links",
            "calendar_occurrences", "event_fts"
        ];
        foreach (var table in tables)
        {
            Assert.True(
                await ExistsAsync(conn, "table", table, CancellationToken.None),
                $"missing table {table}");
        }

        foreach (var index in new[]
                 {
                     "ix_events_visible_occurred", "ix_events_visible_local_date", "ix_events_visible_app",
                     "ux_reports_period_version", "ux_report_jobs_active", "ix_voice_commands_occurred"
                 })
        {
            Assert.True(
                await ExistsAsync(conn, "index", index, CancellationToken.None),
                $"missing index {index}");
        }

        foreach (var trigger in new[] { "event_fts_ai", "event_fts_ad", "event_fts_au" })
        {
            Assert.True(
                await ExistsAsync(conn, "trigger", trigger, CancellationToken.None),
                $"missing trigger {trigger}");
        }

        await using var fk = conn.CreateCommand();
        fk.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await fk.ExecuteReaderAsync(CancellationToken.None);
        Assert.False(await reader.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Initialize_IsIdempotent_ForTheCurrentBaseline()
    {
        var factory = CreateFactory("idempotent");
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        await maintenance.InitializeAsync(CancellationToken.None);
        await maintenance.InitializeAsync(CancellationToken.None);

        await using var conn = await factory.OpenConnectionAsync(CancellationToken.None);
        Assert.Equal(SchemaVersion.Current, await StorageSchema.GetVersionAsync(conn, CancellationToken.None));
    }

    [Fact]
    public async Task Initialize_RejectsNewerAndOlderMarkerVersions()
    {
        var factory = CreateFactory("versions");
        var maintenance = new SqliteDatabaseMaintenanceService(factory);
        await maintenance.InitializeAsync(CancellationToken.None);

        await using (var conn = await factory.OpenConnectionAsync(CancellationToken.None))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE schema_info SET version = 999, name = 'Future' WHERE id = 1;";
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await Assert.ThrowsAsync<SchemaMigrationException>(() => maintenance.InitializeAsync(CancellationToken.None));

        await using (var conn = await factory.OpenConnectionAsync(CancellationToken.None))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE schema_info SET version = 19, name = 'Old' WHERE id = 1;";
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await Assert.ThrowsAsync<SchemaMigrationException>(() => maintenance.InitializeAsync(CancellationToken.None));
    }

    private EncryptedSqliteConnectionFactory CreateFactory(string name) =>
        new(
            new StorageOptions { DataDirectory = Path.Combine(_tempRoot, name) },
            new StaticKeyStore(RandomNumberGenerator.GetBytes(32)));

    private static async Task<bool> ExistsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string type,
        string name,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = $type AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$name", name);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }
}
